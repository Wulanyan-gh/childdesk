using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace CDesk
{
    /// <summary>
    /// 子会话里的助手。
    ///
    /// 为什么需要它：Sunshine 必须运行在"子会话内部"才能捕获那个桌面的画面与声音，
    /// 而主桌面进程没法直接把进程塞进另一个会话（跨用户时尤其不行）。
    /// 所以助手由子会话自己的登录过程拉起，跑在那个会话里，通过命名管道接受命令。
    /// 这就是 Annex 的做法，本程序沿用并简化：助手只做三件事——报告状态、启动/结束 Sunshine、
    /// 以及在子会话里拉起任意程序。
    /// </summary>
    internal static class Agent
    {
        private const int ReadTimeoutMs = 5000;
        private const int WriteTimeoutMs = 5000;

        /// <summary>助手入口。以当前（子会话）账户身份运行，退出码 0 表示正常结束。</summary>
        internal static int Run(Config config)
        {
            int session = Native.CurrentSessionId;
            if (session <= 0)
            {
                Console.Error.WriteLine("助手必须在交互式会话中运行。");
                return 1;
            }

            SecurityIdentifier identity;
            using (WindowsIdentity current = WindowsIdentity.GetCurrent())
                identity = current.User;

            string name = Pipes.AgentName(identity.Value, (uint)session);

            // 同一会话只允许一个助手：启动钩子可能被触发多次（登录 + 手动）。
            bool created;
            using (Mutex singleton = new Mutex(false, "Local\\" + name + ".agent", out created))
            {
                if (!created)
                {
                    Log.Write("助手已在本会话运行，重复实例退出。");
                    return 0;
                }

                Log.Write("助手启动：session=" + session + " user=" + Environment.UserName
                          + " elevated=" + Native.IsElevated);
                PipeSecurity security = Pipes.AgentSecurity(identity);

                while (true)
                {
                    try
                    {
                        using (NamedPipeServerStream pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                                   PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security))
                        {
                            // 助手通常以最高权限运行，主桌面的命令行可能只是普通权限，
                            // 同样需要把管道标签压到中等，否则连不上。
                            PipeLabel.RelaxToMedium(pipe);
                            pipe.WaitForConnection();
                            Message request;
                            try
                            {
                                request = Frame.Read(pipe, ReadTimeoutMs);
                            }
                            catch (Exception ex)
                            {
                                Log.Write("助手读取请求失败：" + ex.Message);
                                continue;
                            }

                            Message reply;
                            try
                            {
                                if (!VerifyCaller(pipe)) reply = Message.Fail(request.Command, "拒绝：调用方不是本程序的主桌面进程。");
                                else reply = Handle(request, config);
                            }
                            catch (Exception ex)
                            {
                                reply = Message.Fail(request.Command, "助手处理请求出错：" + ChildLink.Flatten(ex));
                                Log.Write("助手处理 " + request.Command + " 出错：" + ChildLink.Flatten(ex));
                            }

                            try
                            {
                                Frame.Write(pipe, reply, WriteTimeoutMs);
                            }
                            catch (Exception ex)
                            {
                                Log.Write("助手回写失败：" + ex.Message);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Write("助手循环异常，1 秒后重试：" + ex.Message);
                        Thread.Sleep(1000);
                    }
                }
            }
        }

        /// <summary>
        /// 尽力校验调用方：它必须是同一安装目录里的 cdesk 程序。
        ///
        /// 不能要求"完整路径完全相同"：升级时正在运行的旧 exe 会被改名为
        /// `cdesk-old-XXXX.exe`（Windows 不允许覆盖运行中的映像），于是守护进程的镜像路径
        /// 与助手的不一致——按完整路径比较会把自家进程拒掉（实测踩过）。
        /// 这里改成"同目录 + 文件名以 cdesk 开头"，既能挡住任意程序，
        /// 又容忍改名与升级。跨账户且未提权时查不到路径，则退回管道 ACL 兜底。
        /// </summary>
        private static bool VerifyCaller(NamedPipeServerStream pipe)
        {
            uint processId;
            if (!NativePipe.GetClientProcessId(pipe, out processId)) return true;
            string peer = Native.ProcessPath(processId);
            if (peer == null) return true;

            string self;
            try { self = Process.GetCurrentProcess().MainModule.FileName; }
            catch (Exception) { return true; }

            string peerDirectory = Path.GetDirectoryName(peer);
            string selfDirectory = Path.GetDirectoryName(self);
            if (peerDirectory == null || selfDirectory == null) return true;

            bool sameDirectory = string.Equals(
                Path.GetFullPath(peerDirectory).TrimEnd('\\'),
                Path.GetFullPath(selfDirectory).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
            bool looksLikeUs = Path.GetFileName(peer).StartsWith("cdesk", StringComparison.OrdinalIgnoreCase);
            return sameDirectory && looksLikeUs;
        }

        /// <summary>持有 -0 模式的进程，避免 GC 关掉它们的 stdin 管道。</summary>
        private static readonly List<Process> _pinReaders = new List<Process>();

        private static Message Handle(Message request, Config config)
        {
            switch ((request.Command ?? "").ToUpperInvariant())
            {
                case "PING":
                    return Pong(request);

                case "STATUS":
                    return Status(request);

                case "SUN_START":
                    return SunStart(request);

                case "SUN_STOP":
                    return SunStop(request);

                case "SUN_CREDS":
                    return SunCreds(request);

                case "PIN_STATUS":
                    return PinStatus();
                case "SUN_PIN":
                    return SunPin(request);

                case "RD_STATUS":
                case "RD_START":
                case "RD_STOP":
                    return RustDeskCommand(request);

                case "LAUNCH":
                    return Launch(request);

                default:
                    return Message.Fail(request.Command, "未知命令：" + request.Command);
            }
        }

        private static Message Pong(Message request)
        {
            Message reply = new Message(request.Command);
            reply.Set("session", Native.CurrentSessionId)
                 .Set("user", Environment.UserName)
                 .Set("elevated", Native.IsElevated);
            return reply;
        }

        private static Message Status(Message request)
        {
            Message reply = Pong(request);
            string executable = request.Get("sunshine.exe");
            string configuration = request.Get("sunshine.conf");
            HostStatus status = Sunshine.Inspect(executable, configuration);
            reply.Set("state", status.StateText)
                 .Set("port", status.Port)
                 .Set("message", status.Message)
                 .Set("running", status.State == HostState.Running || status.State == HostState.Starting);
            return reply;
        }

        private static Message SunStart(Message request)
        {
            string executable = request.Get("sunshine.exe");
            string configuration = request.Get("sunshine.conf");
            int port = request.GetInt("port", 0);
            string elevate = request.Get("elevate", "auto");
            string pinMode = request.Get("pinMode", "stdin");

            Message reply = Pong(request);

            // 默认走 -0（PIN 从 stdin 读）：配对不必登录网页端，`cdesk sun pin <PIN>` 把 PIN 送进来即可。
            // 只有把出 `sunshine.pin` 设成别的值（比如 web）才走原来的普通启动。
            if (string.Equals(pinMode, "stdin", StringComparison.OrdinalIgnoreCase))
            {
                if (Sunshine.FindInCurrentSession(executable) == null)
                {
                    int removed = SunshineState.Dedupe(configuration);
                    if (removed > 0) Log.Write("已去掉 " + removed + " 条重复的已配对客户端记录");
                }
                return StartSunshinePinMode(executable, configuration, "", "SUN_START");
            }

            HostStatus status = Sunshine.Launch(executable, configuration, port, elevate);
            reply.Set("state", status.StateText)
                 .Set("port", status.Port)
                 .Set("message", status.Message)
                 .Set("running", status.State == HostState.Running || status.State == HostState.Starting);
            if (status.State == HostState.Error) reply.Ok = false;
            if (status.State == HostState.Error) reply.Error = status.Message;
            return reply;
        }

        /// <summary>
        /// 以 `-0`（PIN 从 stdin 读）启动 Sunshine，或在已待命的进程上送入 PIN。
        /// pin 为空 = 只启动待命；pin 非空 = 写入正在等待的进程。
        /// </summary>
        private static Message StartSunshinePinMode(string executable, string configuration, string pin, string command)
        {
            Message reply = new Message(command);

            foreach (Process reader in _pinReaders.ToArray())
            {
                try
                {
                    if (reader.HasExited) { _pinReaders.Remove(reader); continue; }
                    if (!string.IsNullOrEmpty(pin))
                    {
                        reader.StandardInput.WriteLine(pin);
                        reader.StandardInput.Flush();
                        Log.Write("已把 PIN 送入等待中的 Sunshine（-0 模式）");
                        reply.Set("message", "已把 PIN 送入等待中的 Sunshine，等 Moonlight 完成配对。");
                    }
                    else
                    {
                        reply.Set("message", "Sunshine 已在 -0 待命模式运行。Moonlight 给出 PIN 后，执行 `cdesk sun pin <PIN>`。");
                    }
                    reply.Set("state", "运行中").Set("running", "1");
                    return reply;
                }
                catch (Exception ex)
                {
                    Log.Write("向 -0 Sunshine 写 PIN 失败：" + ex.Message);
                    _pinReaders.Remove(reader);
                }
            }

            if (Sunshine.FindInCurrentSession(executable) != null)
            {
                reply.Set("state", "运行中").Set("running", "1")
                     .Set("message", "Sunshine 正在运行（不是 -0 模式）。要换 -0 模式先 `cdesk sun stop` 再 `cdesk sun start`。");
                return reply;
            }

            ProcessStartInfo start = new ProcessStartInfo(executable, "\"" + configuration + "\" -0");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.WorkingDirectory = Path.GetDirectoryName(executable);
            try
            {
                Process process = Process.Start(start);
                if (process == null) throw new IOException("Windows 没有返回进程。");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                _pinReaders.Add(process);

                if (!string.IsNullOrEmpty(pin))
                {
                    process.StandardInput.WriteLine(pin);
                    process.StandardInput.Flush();
                }

                if (process.WaitForExit(1500))
                {
                    reply.Ok = false;
                    reply.Error = "Sunshine 启动后立刻退出（退出码 " + process.ExitCode + "），请查看 sunshine.log。";
                    reply.Set("state", "错误").Set("running", "0");
                    return reply;
                }

                Log.Write(string.IsNullOrEmpty(pin)
                    ? "已用 -0 模式启动 Sunshine（待命，等 PIN）"
                    : "已用 -0 模式启动 Sunshine 并喂入 PIN（配对不经过网页端）");
                reply.Set("state", "启动中").Set("running", "1")
                     .Set("message", string.IsNullOrEmpty(pin)
                         ? "Sunshine 已以 -0 模式启动（待命）。Moonlight 给出 PIN 后，执行 `cdesk sun pin <PIN>`。"
                         : "已以 -0 模式启动 Sunshine，PIN 已送入，等 Moonlight 完成配对。");
                return reply;
            }
            catch (Exception ex)
            {
                reply.Ok = false;
                reply.Error = "启动 -0 配对失败：" + ex.Message;
                return reply;
            }
        }

        private static Message SunStop(Message request)
        {
            string executable = request.Get("sunshine.exe");
            Message reply = Pong(request);
            Process running = Sunshine.FindInCurrentSession(executable);
            if (running == null)
            {
                reply.Set("state", "未启动").Set("running", false).Set("message", "本会话里没有 Sunshine 进程。");
                return reply;
            }
            try
            {
                using (running)
                {
                    running.Kill();
                    running.WaitForExit(5000);
                }
                reply.Set("state", "未启动").Set("running", false).Set("message", "已结束本会话里的 Sunshine。");
            }
            catch (Exception ex)
            {
                reply.Ok = false;
                reply.Error = "结束 Sunshine 失败：" + ex.Message;
                reply.Set("state", "错误").Set("running", false).Set("message", reply.Error);
            }
            return reply;
        }

        /// <summary>
        /// 用 Sunshine 自带的 `-0`（从 stdin 读 PIN）完成配对——**不经过网页端**，
        /// 所以彻底绕开 CSRF：它的 origin 白名单和 token 校验只服务于浏览器。
        ///
        /// 注意 `-0` 是"启动时读取 PIN"，所以必须由它自己把 Sunshine 拉起来：
        /// 调用方要先 `sun stop`，这里启动后把 PIN 写进 stdin 并**保持管道打开**
        /// （写满即关会让进程以为输入结束）。
        /// </summary>
        /// <summary>
        /// RustDesk 通道：在本会话（子会话）里跑第二份实例。
        ///
        /// 这里之所以要"在本会话里"，是因为 RustDesk 的配置按用户走：
        /// 控制台那份（55488）用 %APPDATA%\RustDesk 与 21118；
        /// 子会话这份（wu2）用另一个 %APPDATA% 与 21120，互不影响。
        /// </summary>
        private static Message RustDeskCommand(Message request)
        {
            Message reply = Pong(request);
            Config config = Config.Load();
            try
            {
                RustDeskRemoteHost host = new RustDeskRemoteHost();
                HostStatus status;
                switch (request.Command)
                {
                    case "RD_START": status = host.Start(config); break;
                    case "RD_STOP": status = host.Stop(config); break;
                    default: status = host.Status(config); break;
                }
                reply.Set("state", status.State.ToString())
                     .Set("port", status.Port)
                     .Set("message", status.Message ?? "");
                reply.Ok = status.State != HostState.Error && status.State != HostState.Missing;
                if (!reply.Ok) reply.Error = status.Message ?? "RustDesk 通道不可用";
                return reply;
            }
            catch (Exception ex)
            {
                reply.Ok = false;
                reply.Error = "RustDesk 操作失败：" + ChildLink.Flatten(ex);
                return reply;
            }
        }
        private static Message PinStatus()
        {
            Message reply = new Message("PIN_STATUS");
            int alive = 0;
            foreach (Process reader in _pinReaders.ToArray())
            {
                try
                {
                    if (reader.HasExited) { _pinReaders.Remove(reader); continue; }
                    alive++;
                }
                catch (Exception) { _pinReaders.Remove(reader); }
            }
            reply.Set("ready", alive > 0 ? "1" : "0");
            return reply;
        }
        private static Message SunPin(Message request)
        {
            Message reply = Pong(request);
            string executable = request.Get("sunshine.exe");
            string configuration = request.Get("sunshine.conf");
            string pin = request.Get("pin");

            if (!File.Exists(executable))
            {
                reply.Ok = false;
                reply.Error = "找不到 sunshine.exe：" + executable;
                return reply;
            }

            // 已经有从 -0 模式启动、还在跑的 Sunshine：把 PIN 写进它的 stdin 即可。
            // （Sunshine 的 -0 是在收到 /pair 请求时才从 stdin 读 PIN，所以必须"先待命、后送 PIN"。）
            foreach (Process reader in _pinReaders.ToArray())
            {
                try
                {
                    if (reader.HasExited) { _pinReaders.Remove(reader); continue; }
                    if (string.IsNullOrEmpty(pin))
                    {
                        reply.Set("message", "Sunshine 已以 -0 模式待命。Moonlight 给出 PIN 后，执行 `cdesk sun pin <PIN>`。");
                        return reply;
                    }
                    reader.StandardInput.WriteLine(pin);
                    reader.StandardInput.Flush();
                    Log.Write("已把 PIN 送入等待中的 Sunshine（-0 模式）");
                    reply.Set("message", "已把 PIN 送入等待中的 Sunshine，等 Moonlight 完成配对。");
                    return reply;
                }
                catch (Exception ex)
                {
                    Log.Write("向 -0 Sunshine 写 PIN 失败：" + ex.Message);
                    _pinReaders.Remove(reader);
                }
            }

            // 没有等待中的 -0 Sunshine：如果 Sunshine 正在跑（普通模式），先让用户停掉/用 sun pin 待命。
            if (Sunshine.FindInCurrentSession(executable) != null)
            {
                reply.Ok = false;
                reply.Error = "Sunshine 正在以普通模式运行；请先 `cdesk sun stop`，再执行 `cdesk sun start` 让它以 -0 待命。";
                return reply;
            }

            int deduped = SunshineState.Dedupe(configuration);
            if (deduped > 0) Log.Write("已去掉 " + deduped + " 条重复的已配对客户端记录");
            return StartSunshinePinMode(executable, configuration, pin, "SUN_PIN");
        }
        /// <summary>
        /// 用命令行注册 Sunshine 的网页端账号密码，等价于首次打开网页端时的注册向导。
        ///
        /// 为什么走这条路而不是让人去浏览器里填：Sunshine 的网页端有 CSRF 保护，
        /// 用局域网地址访问时会被挡（提示 csrf_allowed_origins），在分身里用 127.0.0.1
        /// 访问又可能因为会话/状态文件被占用而报 500。`--creds` 是它自带的官方入口，
        /// 一次写进 credentials.json，不用网页端。
        ///
        /// 前提：Sunshine 必须没在运行（它会独占状态文件），所以调用方要先 SUN_STOP。
        /// </summary>
        private static Message SunCreds(Message request)
        {
            Message reply = Pong(request);
            string executable = request.Get("sunshine.exe");
            string configuration = request.Get("sunshine.conf");
            string user = request.Get("user");
            string password = request.Get("password");

            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password))
            {
                reply.Ok = false;
                reply.Error = "必须同时提供账号和密码。";
                return reply;
            }
            if (!File.Exists(executable))
            {
                reply.Ok = false;
                reply.Error = "找不到 sunshine.exe：" + executable;
                return reply;
            }
            if (Sunshine.FindInCurrentSession(executable) != null)
            {
                reply.Ok = false;
                reply.Error = "Sunshine 正在运行，请先 `cdesk sun stop`（它会占用状态文件）。";
                return reply;
            }

            ProcessStartInfo start = new ProcessStartInfo(executable,
                "\"" + configuration + "\" --creds \"" + user + "\" \"" + password + "\"");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.WorkingDirectory = Path.GetDirectoryName(executable);
            try
            {
                using (Process process = Process.Start(start))
                {
                    if (process == null) throw new IOException("Windows 没有返回进程。");
                    string stdout = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();
                    if (!process.WaitForExit(30000))
                    {
                        try { process.Kill(); } catch (Exception) { }
                        reply.Ok = false;
                        reply.Error = "sunshine --creds 30 秒没有返回。";
                        return reply;
                    }
                    if (process.ExitCode != 0)
                    {
                        reply.Ok = false;
                        reply.Error = "sunshine --creds 退出码 " + process.ExitCode
                                      + (string.IsNullOrWhiteSpace(stderr) ? "" : "：" + stderr.Trim());
                        return reply;
                    }
                    Log.Write("已用 --creds 注册 Sunshine 账号：" + user);
                    reply.Set("message", "已注册网页端账号「" + user + "」。");
                    return reply;
                }
            }
            catch (Exception ex)
            {
                reply.Ok = false;
                reply.Error = "执行 sunshine --creds 失败：" + ex.Message;
                return reply;
            }
        }

        /// <summary>在子会话里启动一个程序。用于把游戏/工具直接放进分身。</summary>
        private static Message Launch(Message request)
        {
            Message reply = Pong(request);
            string path = request.Get("path");
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                reply.Ok = false;
                reply.Error = "程序不存在：" + path;
                return reply;
            }

            ProcessStartInfo start = new ProcessStartInfo(path, request.Get("args", ""));
            string working = request.Get("workdir", "");
            start.WorkingDirectory = string.IsNullOrEmpty(working) ? Path.GetDirectoryName(path) : working;
            start.UseShellExecute = false;
            start.WindowStyle = ProcessWindowStyle.Normal;
            try
            {
                using (Process process = Process.Start(start))
                {
                    if (process == null) throw new IOException("Windows 没有返回进程。");
                    reply.Set("pid", process.Id).Set("message", "已在子会话中启动 " + Path.GetFileName(path));
                    Log.Write("已在子会话启动 " + path + "，pid " + process.Id);
                }
            }
            catch (Exception ex)
            {
                reply.Ok = false;
                reply.Error = "启动失败：" + ex.Message;
            }
            return reply;
        }

        /// <summary>GetNamedPipeClientProcessId 单独放这里，避免 Native 依赖 System.IO.Pipes。</summary>
        private static class NativePipe
        {
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
            private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

            internal static bool GetClientProcessId(NamedPipeServerStream pipe, out uint processId)
            {
                return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out processId);
            }
        }
    }

    /// <summary>
    /// 主桌面这一侧的助手客户端：负责和子会话里的助手通信，并把"连不上"翻译成能看懂的话。
    /// </summary>
    internal static class AgentClient
    {
        /// <summary>
        /// 目标账户 SID。助手运行在子会话里，用自身账户身份命名管道；
        /// 主桌面可能以另一个账户运行，因此这里要先翻译目标账户的 SID。
        /// </summary>
        internal static string TargetSid(Config config)
        {
            string sid = Native.AccountSid(config.TargetAccount);
            return string.IsNullOrEmpty(sid) ? Native.CurrentUserSid : sid;
        }

        internal static Message Call(Config config, uint sessionId, Message request, int timeoutMs)
        {
            string pipeName = Pipes.AgentName(TargetSid(config), sessionId);
            Message reply = TryCall(pipeName, request, timeoutMs);
            if (reply.Ok) return reply;

            // 兜底：子会话助手不在（或没响应）时，直接往那个会话里注入启动一个 cdesk.exe agent。
            // 同账户机器（180）上计划任务已经在控制台会话跑着，IgnoreNew 不会给子会话再开一个，
            // 只能靠这里补上。
            if (TryStartAgent(config, sessionId))
            {
                Message again = TryCall(pipeName, request, timeoutMs);
                if (again.Ok) return again;
                return again;
            }
            return reply;
        }

        private static Message TryCall(string pipeName, Message request, int timeoutMs)
        {
            try
            {
                return Pipes.Call(pipeName, request, 1500, timeoutMs);
            }
            catch (TimeoutException)
            {
                return Message.Fail(request.Command,
                    "子会话助手没有在 " + timeoutMs + " ms 内响应。它可能正忙，或刚登录尚未启动。");
            }
            catch (Exception ex)
            {
                return Message.Fail(request.Command,
                    "连不上子会话助手：" + ChildLink.Flatten(ex)
                    + Environment.NewLine
                    + "原因通常是：install 没有为目标账户登记启动项，或该账户还没在分身里登录过一次。"
                    + "运行 `cdesk install -user <账户>` 并重新 `cdesk up`。");
            }
        }

        private static readonly Dictionary<uint, DateTime> LastInject = new Dictionary<uint, DateTime>();

        private static bool TryStartAgent(Config config, uint sessionId)
        {
            try
            {
                // 限流：同一个会话 10 秒内只尝试注入一次，避免每条失败命令都干等 12 秒。
                lock (LastInject)
                {
                    DateTime last;
                    if (LastInject.TryGetValue(sessionId, out last) && (DateTime.UtcNow - last).TotalSeconds < 10)
                        return false;
                    LastInject[sessionId] = DateTime.UtcNow;
                }

                Message ping = TryCall(Pipes.AgentName(TargetSid(config), sessionId), new Message("PING"), 2500);
                if (ping.Ok) return true;

                string account = SessionInject.SessionUser(sessionId);
                if (string.IsNullOrEmpty(account))
                {
                    Log.Write("兜底启动子会话助手：会话 " + sessionId + " 里取不到登录用户，放弃");
                    return false;
                }

                Log.Write("子会话助手未响应，兜底注入启动（会话 " + sessionId + "，账户 " + account + "）");
                ElevatedLaunch.RunAsLoggedOnUser(account, sessionId, Path.Combine(Paths.InstallRoot, "cdesk.exe"),
                    "agent", Paths.InstallRoot);

                for (int i = 0; i < 12; i++)
                {
                    Thread.Sleep(1000);
                    Message again = TryCall(Pipes.AgentName(TargetSid(config), sessionId), new Message("PING"), 2500);
                    if (again.Ok)
                    {
                        Log.Write("子会话助手已由兜底启动就绪（会话 " + sessionId + "）");
                        return true;
                    }
                }
                Log.Write("兜底启动子会话助手后仍未就绪（会话 " + sessionId + "）");
            }
            catch (Exception ex)
            {
                Log.Write("兜底启动子会话助手失败：" + ex.Message);
            }
            return false;
        }

        internal static bool Ping(Config config, uint sessionId)
        {
            Message reply = Call(config, sessionId, new Message("PING"), 2500);
            return reply.Ok;
        }
    }
}