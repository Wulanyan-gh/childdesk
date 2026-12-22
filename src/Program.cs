using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CDesk
{
    /// <summary>
    /// 命令行入口。
    ///
    /// 设计上刻意做成"一次性命令 + 常驻守护进程"两段式：
    /// 命令行本身不持有任何窗口或 RDP 连接，敲完就退出；
    /// 需要长期存在的东西（隐藏 RDP 窗口、控制管道）都交给 `cdesk daemon`。
    /// 这样 `cdesk status` 之类的查询永远不会干扰正在运行的子会话。
    /// </summary>
    internal static class Program
    {
        internal const string Version = "1.0";
        private const string InternalDaemon = "daemon";
        private const string InternalAgent = "agent";

        [STAThread]
        internal static int Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); }
            catch (Exception) { }

            string command = args.Length == 0 ? "" : args[0].ToLowerInvariant();

            // 内部模式：由安装的任务/命令行自己拉起，不面向使用者。
            // 助手任务（cdesk-agent-*）的动作就是直接跑 `cdesk.exe agent`，它是控制台程序，
            // 在主会话里会留下一个常驻黑框——这里无条件隐藏（子会话里看不见无所谓）。
            if (command == InternalDaemon || command == InternalAgent) Native.HideConsole();
            if (command == InternalDaemon) return RunDaemon();
            if (command == InternalAgent) return RunAgent();

            // 提权后的子进程带着 --out 回来：把输出同时写一份给父进程转发。
            string relay = Option(args, "--out");
            if (!string.IsNullOrEmpty(relay)) OutputRelay.Attach(relay);

            // 静默模式（自启动任务会带上）：把控制台窗口藏起来，不闪黑框。
            foreach (string value in args)
            {
                if (string.Equals(value, "--hidden", StringComparison.OrdinalIgnoreCase))
                {
                    Native.HideConsole();
                    break;
                }
            }

            // 守护进程是提权跑的，普通终端连它的管道会得到"对路径的访问被拒绝"。
            // 这种情况下自动以管理员身份重跑本命令（输入的是同一组参数，输出照旧转发）。
            if (!Native.IsElevated && NeedsElevationForDaemon(command))
            {
                int elevated = EnsureElevated(args);
                if (elevated >= 0) return elevated;
            }

            try
            {
                switch (command)
                {
                    case "": case "help": case "-h": case "--help": case "/?":
                        PrintUsage();
                        return command == "" ? 2 : 0;

                    case "version": case "--version": case "-v":
                        Console.WriteLine("cdesk " + Version + "  (" + Paths.InstallRoot + ")");
                        return 0;

                    case "status":
                        return ShowStatus();

                    case "up":
                        return DoUp(args);

                    case "down":
                        return DoDown();

                    case "sun":
                        return DoSun(args);

                    case "rd":
                        return DoRustDesk(args);

                    case "launch":
                        return DoLaunch(args);

                    case "doctor":
                        return DoDoctor(args);

                    case "diag":
                        return DoDiag();

                    case "exec":
                        return DoExec(args);

                    case "web":
                        return DoWeb();

                    case "autostart":
                        return DoAutoStart(args);

                    case "audio":
                        return DoAudio(args);

                    case "stop":
                        return DoStopDaemon();

                    case "install":
                        return DoInstall(args);

                    case "uninstall":
                        return DoUninstall(args);

                    case "config":
                        return DoConfig(args);

                    case "passwd":
                        return DoPassword();

                    case "show":
                        return DoToggleViewer(true);

                    case "hide":
                        return DoToggleViewer(false);

                    case "uac":
                        return DoUac(args);

                    case "log":
                        return DoLog(args);

                    default:
                        Console.Error.WriteLine("未知命令：" + command);
                        PrintUsage();
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("执行失败：" + ChildLink.Flatten(ex));
                Log.Write("命令 " + command + " 失败：" + ex);
                return 1;
            }
        }

        // ------------------------------------------------------------------ 内部模式

        private static int RunDaemon()
        {
            // 守护进程由命令行以隐藏方式拉起，没有控制台；所有输出走日志文件。
            try { Console.SetOut(TextWriter.Null); } catch (Exception) { }
            try
            {
                Native.DisableProcessWindowsGhosting();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string mutexName = "Local\\cdesk.daemon." + Native.CurrentUserSid + "." + Paths.RootDigest;
                bool created;
                using (Mutex singleton = new Mutex(false, mutexName, out created))
                {
                    if (!created)
                    {
                        Log.Write("守护进程已在运行，重复实例退出。");
                        return 0;
                    }
                    if (!Native.IsElevated)
                        Log.Write("警告：守护进程未提权，子会话可能无法建立。");

                    Config config = Config.Load();
                    config.EnsureDefaults();
                    using (Daemon daemon = new Daemon(config))
                    {
                        Application.Run(daemon);
                    }
                    return 0;
                }
            }
            catch (Exception ex)
            {
                Log.Write("守护进程启动失败：" + ex);
                return 1;
            }
        }

        private static int RunAgent()
        {
            try { Console.SetOut(TextWriter.Null); } catch (Exception) { }
            Config config = Config.Load();
            return Agent.Run(config);
        }

        // ------------------------------------------------------------------ 查询类

        private static int ShowStatus()
        {
            Message reply = AskDaemon(new Message("STATUS"), 8000);
            if (reply == null)
            {
                string problem;
                bool reachable = DaemonReachable(out problem);
                if (!reachable && problem != null)
                {
                    Console.WriteLine("守护进程：在运行，但命令行连不上它 —— " + problem);
                    Console.WriteLine("         多半是权限差异：守护进程是管理员权限。用管理员终端再试一次 `cdesk status`。");
                }
                else
                {
                    Console.WriteLine("守护进程：未运行");
                }
                Console.WriteLine("子会话能力：" + (SafeChildSessions() ? "已启用" : "未启用（先运行 cdesk install）"));
                uint? child = SafeChildSessionId();
                Console.WriteLine("子会话      ：" + (child.HasValue ? child.Value.ToString(CultureInfo.InvariantCulture) : "无"));
                string listenerDetail;
                Console.WriteLine("RDP 监听器  ：" + (Native.RdpListenerReady(out listenerDetail) ? "就绪" : "不可用 —— " + listenerDetail));
                Console.WriteLine();
                ShowStatusSnapshot();
                Console.WriteLine("用 `cdesk up` 建立桌面分身。");
                return 0;
            }

            bool connected = reply.GetBool("connected");
            string daemonVersion = reply.Get("version", "");
            Console.WriteLine("守护进程：运行中（pid " + reply.GetInt("pid", 0) + "，已运行 " + reply.GetInt("uptime", 0) + " 秒"
                              + (daemonVersion.Length == 0 ? "，旧版本" : "，版本 " + daemonVersion) + "）");
            if (daemonVersion.Length == 0)
                Console.WriteLine("         注意：这是升级前启动的守护进程，新版本的行为要等它重启后才生效。");
            Console.WriteLine("状态    ：" + reply.Get("state", "?"));
            Console.WriteLine("账户    ：" + reply.Get("account", "?") + (reply.GetBool("crossAccount") ? "（跨账户）" : ""));
            if (connected)
            {
                Console.WriteLine("子会话  ：" + reply.Get("childSession", "?"));
                Console.WriteLine("助手    ：" + (reply.GetBool("agent") ? "已连接" : "未响应")
                                  + (reply.GetBool("agent") ? (reply.GetBool("agentElevated") ? "（已提权）" : "（未提权）") : ""));
                if (!string.IsNullOrEmpty(reply.Get("agentMessage"))) Console.WriteLine("          " + reply.Get("agentMessage"));
                int sunPort = reply.GetInt("sunPort", 0);
                Console.WriteLine("Sunshine：" + reply.Get("sun", "?") + "，端口 " + sunPort);
                if (sunPort > 0) Console.WriteLine("          网页端 " + SunshineLayout.WebUrl(sunPort));
                if (!string.IsNullOrEmpty(reply.Get("sunMessage"))) Console.WriteLine("          " + reply.Get("sunMessage"));
            }
            else
            {
                Console.WriteLine("提示    ：还没建立子会话，用 `cdesk up`。");
            }
            return 0;
        }

        private static int DoDoctor(string[] args)
        {
            Config config = Config.Load();

            // --fix：先修再查。修复动作见 Repair.cs（照 BetterGI 的「查」与「修」分离）。
            if (args != null && Array.IndexOf(args, "--fix") >= 0)
            {
                if (!Native.IsElevated)
                {
                    int code = EnsureElevated(args);
                    if (code >= 0) return code;
                }
                Console.WriteLine("cdesk " + Version + " 环境修复");
                Console.WriteLine();
                List<string> notes = Repair.RunAll();
                if (notes.Count == 0) Console.WriteLine("  没有需要修的地方。");
                foreach (string note in notes) Console.WriteLine("  - " + note);
                Console.WriteLine();
            }

            Console.WriteLine("cdesk " + Version + " 环境体检" + (args != null && Array.IndexOf(args, "--fix") >= 0 ? "（修复后）" : "（只读，不改任何设置）"));
            Console.WriteLine("程序目录：" + Paths.InstallRoot);
            Console.WriteLine();
            bool blocking;
            List<CheckResult> results = Doctor.Run(config, out blocking);
            Doctor.Print(results);

            Console.WriteLine();
            Console.WriteLine(new RustDeskRemoteHost().Status(config).Message);
            Console.WriteLine();
            Console.WriteLine(blocking ? "结论：存在阻塞项，先按上面的建议处理。" : "结论：没有发现阻塞项。");
            return blocking ? 1 : 0;
        }

        // ------------------------------------------------------------------ 生命周期

        /// <summary>
        /// 管道连不上时，读守护进程写下的状态快照。
        /// 有它至少能回答"守护进程还活着吗、子会话是什么状态"，而不是只留一句"未运行"。
        /// </summary>
        private static void ShowStatusSnapshot()
        {
            try
            {
                if (!File.Exists(Paths.StatusFile)) return;
                string[] lines = File.ReadAllLines(Paths.StatusFile, Encoding.UTF8);
                if (lines.Length == 0) return;

                // 守护进程正常运行时每 2 秒刷新一次；超过 15 秒没更新说明它已经不在了，
                // 这份内容只是最后一次现场，不能当成"当前状态"读。
                DateTime updated;
                bool stale = true;
                foreach (string line in lines)
                {
                    if (!line.StartsWith("updated=", StringComparison.OrdinalIgnoreCase)) continue;
                    if (DateTime.TryParse(line.Substring(8).Trim(), out updated)
                        && (DateTime.Now - updated).TotalSeconds < 15)
                        stale = false;
                    break;
                }

                Console.WriteLine(stale
                    ? "守护进程状态快照（最后一次，进程已退出）："
                    : "守护进程状态快照（" + Path.GetFileName(Paths.StatusFile) + "）：");
                foreach (string line in lines)
                {
                    int sep = line.IndexOf('=');
                    if (sep <= 0) continue;
                    Console.WriteLine("  " + line.Substring(0, sep).PadRight(14) + line.Substring(sep + 1));
                }
                Console.WriteLine();
            }
            catch (Exception)
            {
                // 快照读不到就当没有。
            }
        }

        /// <summary>
        /// 定位"命令行连不上守护进程"这类问题的最后一招：把双方各自算出来的管道名、
        /// 当前身份、以及真实异常都摆出来。命名管道跨权限/跨会话出问题时，只有这些原始信息有用。
        /// </summary>
        private static int DoDiag()
        {
            Console.WriteLine("cdesk " + Version + " 连接诊断");
            Console.WriteLine(new string('-', 56));
            Console.WriteLine("程序目录    : " + Paths.InstallRoot);
            Console.WriteLine("目录指纹    : " + Paths.RootDigest);
            Console.WriteLine("控制管道名  : " + Pipes.ControlName());
            Console.WriteLine("当前账户    : " + Environment.UserName + "（SID " + Native.CurrentUserSid + "）");
            Console.WriteLine("会话号      : " + Native.CurrentSessionId + "，控制台 " + Native.WTSGetActiveConsoleSessionId());
            Console.WriteLine("管理员      : " + (Native.IsElevated ? "是" : "否"));
            Console.WriteLine("子会话能力  : " + (SafeChildSessions() ? "已启用" : "未启用"));
            string listenerDetail;
            Console.WriteLine("RDP 监听器  : " + (Native.RdpListenerReady(out listenerDetail) ? "就绪" : "不可用 —— " + listenerDetail));
            Console.WriteLine();

            Console.WriteLine("管道命名空间里的 cdesk 管道：");
            try
            {
                string[] names = System.IO.Directory.GetFiles(@"\\.\pipe\");
                int found = 0;
                foreach (string name in names)
                {
                    if (name.IndexOf("cdesk", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    found++;
                    Console.WriteLine("  " + name.Substring(@"\\.\pipe\".Length));
                }
                if (found == 0) Console.WriteLine("  （一个都没有）");
            }
            catch (Exception ex)
            {
                Console.WriteLine("  枚举失败：" + ex.Message);
            }
            Console.WriteLine();

            Console.WriteLine("连接测试：");
            foreach (int timeout in new[] { 500, 2000 })
            {
                string error;
                bool ok = Pipes.Exists(Pipes.ControlName(), timeout, out error);
                Console.WriteLine("  " + timeout + " ms: " + (ok ? "成功" : "失败 —— " + error));
            }
            return 0;
        }

        private static int DoUp(string[] args)
        {
            // 密码必须在**提权之前、在当前这个窗口**问：提权后的子进程会拿到一个新控制台，
            // 那个窗口里的提示用户往往看不到，输入也会失效。
            // 因此先在这里把密码拿到手，写进临时文件交给提权进程，避免在新窗口里重新输入。
            if (!Native.IsElevated)
            {
                Config pre = Config.Load();
                pre.EnsureDefaults();
                string pendingUser = Option(args, "--user");
                string preUser = string.IsNullOrEmpty(pendingUser) ? pre.TargetUser : pendingUser;
                string prePassword = Option(args, "--password");
                if (string.IsNullOrEmpty(prePassword)) prePassword = CredentialStore.Load(preUser);
                if (string.IsNullOrEmpty(prePassword))
                {
                    prePassword = PromptPassword(pre, preUser);
                    if (prePassword == null) return 1;
                }

                string passwordFile = Path.Combine(Paths.DataDirectory, "cdesk-pw-" + Guid.NewGuid().ToString("N") + ".txt");
                try
                {
                    File.WriteAllText(passwordFile, prePassword, new UTF8Encoding(false));
                    string[] forwarded = new string[args.Length + 2];
                    Array.Copy(args, forwarded, args.Length);
                    forwarded[args.Length] = "--password-file";
                    forwarded[args.Length + 1] = passwordFile;
                    return EnsureElevated(forwarded);
                }
                finally
                {
                    try { File.Delete(passwordFile); } catch (Exception) { }
                }
            }

            Config config = Config.Load();
            config.EnsureDefaults();

            string user = Option(args, "--user");
            if (!string.IsNullOrEmpty(user)) config.Set(Config.KeyUser, user);
            string size = Option(args, "--size");
            if (!string.IsNullOrEmpty(size)) config.Set(Config.KeySize, size);
            string timeout = Option(args, "--timeout");
            if (!string.IsNullOrEmpty(timeout)) config.Set(Config.KeyTimeout, timeout);
            config.Save();

            int width;
            int height;
            config.GetSize(out width, out height);
            string targetUser = config.TargetUser;

            // 监听器没起来时，RDP 控件只会给一句"出现了内部错误"，排查起来非常费劲。
            // 与其让用户等十几秒拿到一句废话，不如现在就说明白。
            // 先确保终端服务在跑（重启后它是「手动」，默认停止）。
            string serviceDetail;
            Native.EnsureTermServiceRunning(out serviceDetail);

            string listenerDetail;
            if (!Native.RdpListenerReady(out listenerDetail))
            {
                Console.Error.WriteLine("无法建立子会话：RDP 监听器没有就绪。");
                Console.Error.WriteLine("  详情：" + listenerDetail);
                Console.Error.WriteLine("  原因通常是监听器创建失败（事件日志里是「远程桌面服务启动失败，0x80070005」），");
                Console.Error.WriteLine("  服务本身仍显示运行中，所以看起来一切正常。");
                Console.Error.WriteLine("  修复：以管理员身份运行 scripts\\repair-rdp-listener.ps1，然后重试。");
                return 1;
            }

            string password = Option(args, "--password");
            bool remember = HasFlag(args, "--save");

            // 提权路径会把密码放在临时文件里传过来；读完就删，不留在磁盘上。
            string relayedPasswordFile = Option(args, "--password-file");
            if (string.IsNullOrEmpty(password) && !string.IsNullOrEmpty(relayedPasswordFile))
            {
                try
                {
                    if (File.Exists(relayedPasswordFile))
                    {
                        password = File.ReadAllText(relayedPasswordFile, Encoding.UTF8);
                        remember = true;
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("读取临时密码文件失败：" + ex.Message);
                }
                finally
                {
                    try { File.Delete(relayedPasswordFile); } catch (Exception) { }
                }
            }

            if (string.IsNullOrEmpty(password)) password = CredentialStore.Load(targetUser);
            if (string.IsNullOrEmpty(password))
            {
                password = PromptPassword(config, targetUser);
                if (password == null) return 1;
                remember = true;   // 手工输入的一律在登录成功后保存，下次免输
            }

            if (!EnsureDaemon()) return 1;

            // 守护进程可能是上次以普通权限起的：那样它没法建立子会话，先明确指出来，
            // 免得用户看到一堆"连接失败"却不知道原因。
            Message ping = AskDaemon(new Message("PING"), 6000);
            if (ping != null && !ping.GetBool("elevated"))
            {
                Console.Error.WriteLine("当前守护进程不是以管理员身份运行的，无法建立子会话。");
                Console.Error.WriteLine("先执行 `cdesk stop`，再在管理员终端里重新运行 `cdesk up`。");
                return 1;
            }

            // 升级 exe 后旧守护进程仍在运行是最容易踩的坑：它跑的是旧代码，
            // 新加的检查与修复对它不起作用。
            if (ping != null)
            {
                string daemonVersion = ping.Get("version");
                if (string.IsNullOrEmpty(daemonVersion))
                {
                    Console.Error.WriteLine("检测到旧版守护进程仍在运行（cdesk.exe 已更新，进程还是旧的）。");
                    Console.Error.WriteLine("请以管理员身份执行 `cdesk stop` 让它退出，再重新运行 `cdesk up`。");
                    return 1;
                }
                if (!string.Equals(daemonVersion, Version, StringComparison.Ordinal))
                {
                    Console.Error.WriteLine("守护进程是 " + daemonVersion + "，当前 cdesk.exe 是 " + Version + "。");
                    Console.Error.WriteLine("请先以管理员身份执行 `cdesk stop`，再重新运行 `cdesk up`，否则新逻辑不生效。");
                    return 1;
                }
            }

            Message request = new Message("UP");
            request.Set("user", targetUser)
                   .Set("width", width)
                   .Set("height", height)
                   .Set("password", password)
                   .Set("save", remember);

            Console.WriteLine("正在建立桌面分身（" + width + "x" + height + "，账户 " + Environment.MachineName + "\\" + targetUser + "）…");
            Message reply = AskDaemon(request, 240000);
            if (reply == null) return 1;

            if (!reply.Ok)
            {
                Console.Error.WriteLine("失败：" + reply.Error);
                return 1;
            }

            Console.WriteLine(reply.Get("message", "已建立。"));
            Console.WriteLine("子会话号：" + reply.Get("session", "?"));
            if (!reply.GetBool("agent"))
                Console.WriteLine("[!] 子会话助手还没响应，稍等几秒后 `cdesk status` 再看；若一直不行，检查 install 是否登记了该账户。");
            Console.WriteLine();
            Console.WriteLine("下一步：`cdesk sun start` 在分身里拉起串流；`cdesk down` 注销分身。");
            return 0;
        }

        private static int DoDown()
        {
            // 正常情况下由守护进程执行注销（它已经是管理员身份，能断开 RDP + 注销会话）。
            string problem;
            if (DaemonReachable(out problem))
            {
                Message reply = AskDaemon(new Message("DOWN"), 60000);
                if (reply == null) return 1;
                Console.WriteLine(reply.Ok ? reply.Get("message", "已完成。") : "失败：" + reply.Error);
                return reply.Ok ? 0 : 1;
            }

            // 守护进程不在或没响应时，只要还有子会话，就得绕过它直接注销。
            // `WTSLogoffSession` 需要管理员权限，所以这一步要先提权。
            uint? child = SafeChildSessionId();
            if (!child.HasValue)
            {
                if (problem != null)
                {
                    Console.Error.WriteLine("守护进程在运行但连不上：" + problem);
                    Console.Error.WriteLine("（当前没有子会话，可以直接 `cdesk stop` 停掉它。）");
                    return 1;
                }
                Console.WriteLine("守护进程未运行，也没有残留的子会话。");
                return 0;
            }

            if (!Native.IsElevated)
            {
                // 提权后由子进程重新走一遍本流程：那时会直接注销。
                int code = EnsureElevated(new[] { "down" });
                if (code >= 0) return code;
            }

            Console.WriteLine(problem == null
                ? "守护进程未运行，但子会话 " + child.Value + " 仍在（状态可能是「断开」）。正在注销…"
                : "守护进程没有响应（" + problem + "），改为直接注销子会话 " + child.Value + "…");
            return LogoffDirectly(child.Value);
        }

        /// <summary>
        /// 绕过守护进程直接注销子会话。
        /// 适用场景：守护进程已经退出，或卡死；而 `cdesk stop` 只是断开查看器，
        /// 子会话会留在「断开」状态继续跑，必须显式注销才会真正结束。
        /// </summary>
        private static int LogoffDirectly(uint childSessionId)
        {
            try
            {
                Native.LogoffChildSession(childSessionId);
                Console.WriteLine("子会话 " + childSessionId + " 已注销，其中的程序已关闭。");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("注销子会话 " + childSessionId + " 失败：" + ChildLink.Flatten(ex));
                Console.Error.WriteLine("注销会话需要该会话的所有者身份。跨账户时请在分身里手动注销，"
                                        + "或用管理员终端重试；也可以重启电脑。");
                return 1;
            }
        }

        // ------------------------------------------------------------------ 串流

        /// <summary>
        /// 把分身画面显示到主桌面 / 收回屏幕外。
        /// 有些操作只能在分身桌面里做（装虚拟显示器、点 UAC、人工排查），
        /// 这时先用 `cdesk show` 把画面摆出来。
        /// </summary>
        private static int DoToggleViewer(bool visible)
        {
            string problem;
            if (!DaemonReachable(out problem))
            {
                Console.Error.WriteLine(problem == null
                    ? "守护进程未运行：先 `cdesk up`。"
                    : "守护进程在运行但连不上：" + problem);
                return 1;
            }
            Message reply = AskDaemon(new Message(visible ? "SHOW" : "HIDE"), 10000);
            if (reply == null)
            {
                Console.Error.WriteLine("守护进程没有响应。");
                return 1;
            }
            Console.WriteLine(reply.Ok ? reply.Get("message", "完成。") : "失败：" + reply.Error);
            return reply.Ok ? 0 : 1;
        }

        /// <summary>只停守护进程，不注销子会话。用于排查"管道还在但状态不对"的情况。</summary>
        private static int DoStopDaemon()
        {
            string problem;
            if (!DaemonReachable(out problem))
            {
                Console.WriteLine(problem == null ? "守护进程未运行。" : "守护进程在运行但连不上：" + problem);
                return problem == null ? 0 : 1;
            }
            Message reply = AskDaemon(new Message("SHUTDOWN"), 8000);
            Console.WriteLine(reply == null ? "已发送停止请求。" : reply.Get("message", "已停止。"));

            // 停掉守护进程只是断开查看器，子会话会留在「断开」状态继续跑。
            // 必须说清楚，否则用户会以为一切已经结束。
            System.Threading.Thread.Sleep(1500);
            uint? child = SafeChildSessionId();
            if (child.HasValue)
            {
                Console.WriteLine();
                Console.WriteLine("注意：子会话 " + child.Value + " 仍在运行（状态为「断开」，里面的程序没有关闭）。");
                Console.WriteLine("  · 想恢复画面：`cdesk up` 会重新连上这个子会话；");
                Console.WriteLine("  · 想彻底结束：`cdesk down` 注销它（其中的程序会被关闭）。");
            }
            return 0;
        }

        private static int DoSun(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法：cdesk sun status|start|stop|restart|creds <账号> <密码>|pin [PIN]|unpair");
                return 2;
            }

            string action = args[1].ToLowerInvariant();

            // restart = 先停再起。改了 sunshine.conf（例如换捕获后端）后需要它才生效。
            if (action == "restart")
            {
                int stopped = DoSun(new[] { "sun", "stop" });
                System.Threading.Thread.Sleep(1500);
                int started = DoSun(new[] { "sun", "start" });
                return started != 0 ? started : stopped;
            }

            string command;
            switch (action)
            {
                case "status": command = "SUN_STATUS"; break;
                case "start": command = "SUN_START"; break;
                case "stop": command = "SUN_STOP"; break;
                case "creds": command = "SUN_CREDS"; break;
                case "pin": command = "SUN_PIN"; break;
                case "unpair": command = "SUN_UNPAIR"; break;
                default:
                    Console.Error.WriteLine("未知子命令：" + action);
                    return 2;
            }

            // pin：用 Sunshine 自带的 -0（从 stdin 读 PIN）完成配对。
            // 这是**不经过网页端**的配对方式，所以彻底避开 CSRF（那道检查只为浏览器服务）。
            //
            // 两步走：`sun pin`（不带 PIN）→ 让 Sunshine 以 -0 待命（此时它会在收到 /pair 时阻塞等 stdin）；
            //         Moonlight 给出 PIN 后 `sun pin <PIN>` → 把 PIN 写进那个待命的 Sunshine。
            // 不能"先拿到 PIN 再启动"：那样必须先杀掉 Moonlight 正在等的那次配对请求，PIN 就作废了。
            if (command == "SUN_PIN")
            {
                string pin = args.Length >= 3 ? args[2] : "";

                if (string.IsNullOrEmpty(pin))
                {
                    Message state = AskDaemon(new Message("SUN_STATUS"), 15000);
                    if (state != null && state.Ok && state.Get("state") != "未启动"
                        && state.Get("pinReady") != "1")
                    {
                        Console.WriteLine("先停掉正在跑的 Sunshine（-0 模式要由它自己启动）…");
                        AskDaemon(new Message("SUN_STOP"), 20000);
                        System.Threading.Thread.Sleep(1500);
                    }
                }

                Message pinRequest = new Message("SUN_PIN");
                pinRequest.Set("pin", pin);
                Message pinReply = AskDaemon(pinRequest, 60000);
                if (pinReply == null)
                {
                    Console.Error.WriteLine("守护进程没有响应。");
                    return 1;
                }
                if (!pinReply.Ok)
                {
                    Console.Error.WriteLine("失败：" + pinReply.Error);
                    return 1;
                }
                Console.WriteLine(pinReply.Get("message", "已送入 PIN。"));
                if (string.IsNullOrEmpty(pin))
                    Console.WriteLine("现在让 Moonlight 发起配对；看到 4 位 PIN 后执行 `cdesk sun pin <PIN>`。");
                else
                    Console.WriteLine("Moonlight 那边应该会自己完成配对；成功后可继续用 `cdesk sun start` 正常启动。");
                return 0;
            }

            // creds 用 Sunshine 自带的 --creds 注册网页端账号，完全绕开网页端：
            // 网页端有 CSRF 保护（跨机访问会被拒），首次注册还可能因为状态文件被占用报 500。
            // 它要求 Sunshine 没在运行，所以这里自动「停 → 注册 → 起」。
            if (command == "SUN_CREDS")
            {
                if (args.Length < 4)
                {
                    Console.Error.WriteLine("用法：cdesk sun creds <账号> <密码>");
                    return 2;
                }
                string account = args[2];
                string secret = args[3];

                Message before = AskDaemon(new Message("SUN_STATUS"), 15000);
                bool wasRunning = before != null && before.Ok && before.Get("running") == "1";
                if (before != null && before.Ok && before.Get("state") != "未启动")
                {
                    AskDaemon(new Message("SUN_STOP"), 20000);
                    System.Threading.Thread.Sleep(1500);
                }

                Message msg = new Message("SUN_CREDS");
                msg.Set("user", account).Set("password", secret);
                Message credsReply = AskDaemon(msg, 60000);
                if (credsReply == null)
                {
                    Console.Error.WriteLine("守护进程没有响应（命令超时）。");
                    return 1;
                }
                if (!credsReply.Ok)
                {
                    Console.Error.WriteLine("失败：" + credsReply.Error);
                    return 1;
                }
                Console.WriteLine(credsReply.Get("message", "已注册。"));

                if (wasRunning)
                {
                    Console.WriteLine("正在重新启动 Sunshine…");
                    int started = DoSun(new[] { "sun", "start" });
                    if (started != 0) return started;
                }
                else
                {
                    Console.WriteLine("提示：直接用 `cdesk sun start` 拉起 Sunshine；Moonlight 配对时把 PIN 填进网页端即可。");
                }
                return 0;
            }

            string problem;
            if (!DaemonReachable(out problem))
            {
                Console.Error.WriteLine(problem == null
                    ? "守护进程未运行：先 `cdesk up`。"
                    : "守护进程在运行但连不上：" + problem + Environment.NewLine
                      + "用管理员终端执行这条命令。");
                return 1;
            }

            Message reply = AskDaemon(new Message(command), 40000);
            if (reply == null)
            {
                Console.Error.WriteLine("守护进程没有响应（命令超时）。");
                return 1;
            }
            if (!reply.Ok)
            {
                Console.Error.WriteLine("失败：" + reply.Error);
                return 1;
            }

            if (command == "SUN_UNPAIR")
            {
                Console.WriteLine(reply.Get("message", "已清除已配对客户端记录。"));
                return 0;
            }
            Console.WriteLine("Sunshine：" + reply.Get("state", "?") + "，端口 " + reply.GetInt("port", 0));
            if (!string.IsNullOrEmpty(reply.Get("message"))) Console.WriteLine(reply.Get("message"));
            if (command == "SUN_START")
            {
                Console.WriteLine();
                int basePort = reply.GetInt("port", 0);
                string web = SunshineLayout.WebUrl(basePort);
                Console.WriteLine("网页端（直接在浏览器打开这个地址，端口会随占用自动避让，别自己拼）：");
                Console.WriteLine("          " + web);
                Console.WriteLine("          账号已自动注册；Moonlight 给出 4 位 PIN 后，到这里填：" + web + "/pin");
                Console.WriteLine("          （网页端要先登录；不想开网页就直接执行 `cdesk sun pin <PIN>`）");
            }
            return 0;
        }

        /// <summary>
        /// `cdesk rd [start|stop|status]` —— 在子会话里跑一份独立的 RustDesk。
        ///
        /// 端口隔离原理（RustDesk 1.5.5 源码）：直连端口取自配置项 `direct-access-port`
        /// （src/rendezvous_mediator.rs 的 get_direct_port），配置文件按用户存放。
        /// 跨账户时子会话用的是另一个账户的 %APPDATA%，所以主会话 21118、分身 21120 可以并存。
        /// </summary>
        private static int DoRustDesk(string[] args)
        {
            string action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            Config config = Config.Load();

            if (action == "status" && !IsDaemonRunning())
            {
                // 没有守护进程时，至少把本机探测结果给出来（安装位置、端口占用、进程）。
                Console.WriteLine(RustDeskRemoteHost.Probe(config).Render());
                Console.WriteLine();
                Console.WriteLine("（子会话未运行，以上是本机探测；`cdesk up` 后可用 `cdesk rd start`）");
                return 0;
            }

            string command;
            switch (action)
            {
                case "start": command = "RD_START"; break;
                case "stop": command = "RD_STOP"; break;
                case "status": command = "RD_STATUS"; break;
                default:
                    Console.Error.WriteLine("用法：cdesk rd [start|stop|status]");
                    return 2;
            }

            Message reply = AskDaemon(new Message(command), 120000);
            if (reply == null)
            {
                Console.Error.WriteLine("守护进程没有响应：先 `cdesk up`。");
                return 1;
            }
            if (!reply.Ok && string.IsNullOrEmpty(reply.Get("message")))
            {
                Console.Error.WriteLine("失败：" + reply.Error);
                return 1;
            }

            int port = reply.GetInt("port", 0);
            Console.WriteLine("RustDesk：" + reply.Get("state", "?") + (port > 0 ? "，端口 " + port : ""));
            if (!string.IsNullOrEmpty(reply.Get("message")))
                foreach (string line in reply.Get("message").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    Console.WriteLine("          " + line.TrimEnd('\r'));
            if (port > 0)
            {
                string host = reply.Get("host", "");
                Console.WriteLine("          连接方式：RustDesk 里输入 " + (host.Length > 0 ? host : "本机局域网 IP") + ":" + port);
            }
            return reply.Ok ? 0 : 1;
        }

        /// <summary>守护进程是否在跑（只探管道，不发命令）。</summary>
        private static bool IsDaemonRunning()
        {
            try
            {
                Message reply = AskDaemon(new Message("PING"), 3000);
                return reply != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int DoLaunch(string[] args)
        {
            // --elevated：用"临时计划任务 + 指定会话"启动（BetterGI 的做法），
            // 目标程序直接以提权令牌跑起来，全程不出现 UAC。适合原神这类要管理员的程序：
            // 双击启动会弹 UAC，而同意框在安全桌面，串流里看不见 → 表现为卡死。
            bool elevated = false;
            List<string> rest = new List<string>();
            foreach (string arg in args)
            {
                if (string.Equals(arg, "--elevated", StringComparison.OrdinalIgnoreCase)) elevated = true;
                else rest.Add(arg);
            }

            if (rest.Count < 2)
            {
                Console.Error.WriteLine("用法：cdesk launch [--elevated] <可执行文件> [参数...]");
                return 2;
            }

            string executable = Path.GetFullPath(rest[1]);
            if (!File.Exists(executable))
            {
                Console.Error.WriteLine("程序不存在：" + executable);
                return 1;
            }

            StringBuilder extra = new StringBuilder();
            for (int i = 2; i < rest.Count; i++)
            {
                if (extra.Length > 0) extra.Append(' ');
                extra.Append(rest[i]);
            }

            if (elevated)
            {
                // 注册"最高权限"任务需要管理员，先把当前进程提上来（这里只弹一次 UAC，
                // 之后要启动的程序都不会再弹）。
                if (!Native.IsElevated)
                {
                    int code = EnsureElevated(rest.ToArray());
                    if (code >= 0) return code;
                }

                uint? session = Native.ChildSessionId();
                if (!session.HasValue)
                {
                    Console.Error.WriteLine("还没有子会话：先 `cdesk up`。");
                    return 1;
                }
                try
                {
                    // 分身账户 = 配置里的 user；不填就用当前账户（同账户场景）。
                    string childAccount = Config.Load().Get(Config.KeyUser, "");
                    if (string.IsNullOrEmpty(childAccount)) childAccount = Environment.UserName;
                    ElevatedLaunch.Run(executable, extra.ToString(), Path.GetDirectoryName(executable),
                                       session.Value, childAccount);
                    Console.WriteLine("已在子会话 " + session.Value + " 里以管理员身份启动 " + Path.GetFileName(executable) + "（没有 UAC）。");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("提权启动失败：" + ChildLink.Flatten(ex));
                    Console.Error.WriteLine("可改用普通启动：cdesk launch \"" + executable + "\"（助手已是管理员，效果通常一样）。");
                    return 1;
                }
            }

            // 普通启动：动作由守护进程转给分身里的助手（它已经是管理员），命令行不弹 UAC。
            Message request = new Message("LAUNCH");
            request.Set("path", executable);
            if (extra.Length > 0) request.Set("args", extra.ToString());
            Message reply = AskDaemon(request, 30000);
            if (reply == null)
            {
                string problem;
                DaemonReachable(out problem);
                Console.Error.WriteLine(problem == null
                    ? "守护进程未运行：先 `cdesk up`。"
                    : "守护进程在运行但连不上：" + problem);
                return 1;
            }
            Console.WriteLine(reply.Ok ? reply.Get("message", "已启动。") : "失败：" + reply.Error);
            return reply.Ok ? 0 : 1;
        }

        private static bool IsElevated()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(identity)
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool RelaunchElevated(string[] args)
        {
            try
            {
                ProcessStartInfo start = new ProcessStartInfo(Paths.Executable);
                StringBuilder line = new StringBuilder();
                foreach (string arg in args) line.Append(Quote(arg)).Append(' ');
                start.Arguments = line.ToString().TrimEnd();
                start.UseShellExecute = true;
                start.Verb = "runas";
                start.WorkingDirectory = Paths.InstallRoot;
                Process process = Process.Start(start);
                if (process == null) return false;
                process.WaitForExit();
                Console.WriteLine("已用管理员权限完成（退出码 " + process.ExitCode + "）。");
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("提权失败：" + ex.Message);
                return false;
            }
        }
        /// <summary>
        /// `cdesk audio [mute|stream|off]` —— 子会话声音去哪。
        ///
        /// BGI 的"桌面分身静音"是 AudioRedirectionMode=2（不重定向）。Annex 实测过：
        /// 那样会让子会话连音频端点都没有，Sunshine 抓不到 → 串流也没声。
        /// 所以这里是三档，默认 mute；两个代价都要让用户看见，不能只写"已静音"。
        /// </summary>
        private static int DoAudio(string[] args)
        {
            Config config = Config.Load();
            string action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";

            if (action != "status")
            {
                if (action != "mute" && action != "stream" && action != "off")
                {
                    Console.Error.WriteLine("用法：cdesk audio [mute|stream|off]");
                    return 2;
                }
                config.Set(Config.KeyAudioMode, action);
                Console.WriteLine("已设 audio.mode = " + action);
                Console.WriteLine("  该设置在**建立连接时**生效：请执行 `cdesk down` 再 `cdesk up`。");
            }

            string mode = config.Get(Config.KeyAudioMode, "stream");
            bool muted = !string.Equals(mode, "stream", StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase);

            Console.WriteLine("当前 audio.mode = " + mode);
            if (muted)
            {
                Console.WriteLine("  主会话扬声器：听不到子会话的声音");
                Console.WriteLine("  Moonlight 串流：没有声音（子会话没有音频端点）");
            }
            else if (string.Equals(mode, "stream", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("  主会话扬声器：听不到子会话的声音（只静音守护进程自己的音频会话）");
                Console.WriteLine("  Moonlight 串流：有声音（Sunshine 在子会话里抓 Remote Audio）");
            }
            else
            {
                Console.WriteLine("  主会话扬声器：能听到子会话的声音");
                Console.WriteLine("  Moonlight 串流：有声音");
            }
            Console.WriteLine();
            Console.WriteLine("  说明：");
            Console.WriteLine("    mute   = BGI 的桌面分身静音（AudioRedirectionMode=2）——子会话没有声卡，串流也无声音。");
            Console.WriteLine("    stream = 保留重定向（子会话有 Remote Audio，Sunshine 能抓）+ 静音本进程音频会话（主会话安静）。");
            Console.WriteLine("    off    = 保留重定向、不静音（主会话和串流都能听到）。");
            return 0;
        }
        /// <summary>
        /// 开机/唤醒自启动的开关。
        ///
        /// 睡眠和关机都会让整个子会话消失（笔记本按默认电源计划睡一觉，串流就没了），
        /// 所以这里登记一个任务：登录后 + 从睡眠唤醒后各跑一次 `cdesk up`，
        /// 守护进程连上子会话后再由 autoStream 把 Sunshine 拉起来。
        /// </summary>
        private static int DoAutoStart(string[] args)
        {
            string action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";
            Config config = Config.Load();

            // 任务必须归属"跑守护进程的那个账户"（控制台账户），不是子账户。
            // 反例（实测踩过）：在跨账户场景里按 --user wu2 登记，任务会从子会话里跑，
            // 既解不开控制台账户存的 DPAPI 密码，也没法再开一个子会话。
            // 子账户由 `up` 自己去读配置（config user），不必写进任务。
            string account = Option(args, "--run-as") ?? Environment.UserName;
            if (account.IndexOf('\\') >= 0) account = account.Substring(account.IndexOf('\\') + 1);

            switch (action)
            {
                case "on":
                case "install":
                {
                    // 登记"最高权限"的计划任务需要管理员；没提权就自己重新拉起一次（UAC 已静默时不会弹框）。
                    if (!IsElevated())
                    {
                        if (RelaunchElevated(args)) return 0;
                        Console.Error.WriteLine("登记自启动任务需要管理员权限：请用管理员身份运行本命令。");
                        return 1;
                    }

                    string sid = Native.AccountSid(Environment.MachineName + "\\" + account);
                    if (string.IsNullOrEmpty(sid))
                    {
                        Console.Error.WriteLine("找不到账户 " + account + " 的 SID。");
                        return 1;
                    }
                    string error;
                    if (!Setup.RegisterAutoStartTask(account, sid, out error))
                    {
                        Console.Error.WriteLine("登记自启动任务失败：" + error);
                        return 1;
                    }
                    Console.WriteLine("已登记自启动任务：" + Setup.AutoStartTaskName(account));
                    Console.WriteLine("  触发：登录后 / 从睡眠唤醒后（Power-Troubleshooter 事件 1）");
                    Console.WriteLine("  动作：cdesk up（自动重连子会话）→ 守护进程再自动启动串流");
                    return 0;
                }
                case "off":
                case "uninstall":
                {
                    if (!IsElevated())
                    {
                        if (RelaunchElevated(args)) return 0;
                        Console.Error.WriteLine("删除自启动任务需要管理员权限。");
                        return 1;
                    }
                    string error;
                    if (!Setup.RemoveAutoStartTask(account, out error))
                    {
                        Console.Error.WriteLine("删除自启动任务失败：" + error);
                        return 1;
                    }
                    Console.WriteLine("已删除自启动任务：" + Setup.AutoStartTaskName(account));
                    return 0;
                }
                default:
                {
                    bool exists = Setup.AutoStartTaskExists(account);
                    Console.WriteLine("账户      ：" + account);
                    Console.WriteLine("自启动任务：" + Setup.AutoStartTaskName(account) + "（" + (exists ? "已登记" : "未登记") + "）");
                    Console.WriteLine("自动串流  ：autoStream = " + config.Get(Config.KeyAutoStream, "on"));
                    Console.WriteLine("防休眠    ：keepAwake = " + config.Get(Config.KeyKeepAwake, "system"));
                    return 0;
                }
            }
        }
        /// <summary>
        /// 打印（并尝试打开）串流网页端的完整地址。
        ///
        /// 端口会随占用自动避让，所以"记住一个数字"这件事本身就不靠谱——
        /// 让用户去猜端口只会撞到"打不开、极慢"（连的是已关闭的旧端口）。
        /// </summary>
        private static int DoWeb()
        {
            Message reply = AskDaemon(new Message("SUN_STATUS"), 20000);
            if (reply == null || !reply.Ok)
            {
                Console.Error.WriteLine(reply == null
                    ? "守护进程没有响应：先 `cdesk up`。"
                    : "取不到串流状态：" + reply.Error);
                return 1;
            }
            int port = reply.GetInt("port", 0);
            if (port <= 0)
            {
                Console.Error.WriteLine("Sunshine 还没启动：先 `cdesk sun start`。");
                return 1;
            }
            string url = SunshineLayout.WebUrl(port);
            string local = "https://127.0.0.1:" + (port + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Console.WriteLine("网页端（局域网）：" + url);
            Console.WriteLine("网页端（本机）  ：" + local + "    ← 在分身所在的这台机器上打开一定不会遇到 CSRF");
            Console.WriteLine("配对页：任一个地址后面加 /pin");
            Console.WriteLine("账号：串流账号（cdesk 自动用分身账户注册，密码就是该账户的 Windows 密码）");
            return 0;
        }
        // ------------------------------------------------------------------ 跨会话执行

        /// <summary>
        /// `cdesk exec <会话号> <命令...>`：把一条 cdesk 命令注入到指定会话里执行。
        ///
        /// 用途：通过 SSH/WinRM 远程维护时，当前进程在 session 0，既没有交互桌面、
        /// 也没有控制台账户的密码，而子会话只能由交互式会话里的进程发起。
        /// 这里用 WTSQueryUserToken 拿到那个会话的登录令牌，把命令以该用户的身份投进去，
        /// 输出写文件再由本进程读回来。
        /// </summary>
        private static int DoExec(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法：cdesk exec <会话号> <命令...>");
                Console.Error.WriteLine("  例：cdesk exec 1 up --user wu2 --password <密码>");
                return 2;
            }

            uint sessionId;
            if (!uint.TryParse(args[1], out sessionId))
            {
                Console.Error.WriteLine("会话号不是数字：" + args[1]);
                return 2;
            }

            StringBuilder inner = new StringBuilder();
            for (int i = 2; i < args.Length; i++)
            {
                if (inner.Length > 0) inner.Append(' ');
                inner.Append(args[i]);
            }

            string output = Path.Combine(Paths.DataDirectory, "exec-" + DateTime.Now.ToString("HHmmss") + ".txt");
            string exe = Path.Combine(Paths.InstallRoot, "cdesk.exe");
            string commandLine = "/c \"\"" + exe + "\" " + inner + " > \"" + output + "\" 2>&1\"";

            // 走"注册交互令牌任务 + RunEx 指定会话"这条路：不需要控制台账户的密码，
            // 也不需要 SeTcbPrivilege（WTSQueryUserToken 那条路在部分机器上会被拒绝）。
            string account = SessionInject.SessionUser(sessionId);
            if (string.IsNullOrEmpty(account))
            {
                Console.Error.WriteLine("会话 " + sessionId + " 里没有登录的用户，注入无从下手。");
                return 1;
            }

            try
            {
                ElevatedLaunch.RunAsLoggedOnUser(account, sessionId,
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"), commandLine, Paths.InstallRoot);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("注入失败（" + account + " → 会话 " + sessionId + "）：" + ChildLink.Flatten(ex));
                return 1;
            }

            // 等命令把结果写出来。注意不能"一看到非空就返回"：命令可能分多次写出，
            // 所以以"文件大小连续两次没变化"作为结束判据（最多等 3 分钟）。
            DateTime deadline = DateTime.UtcNow.AddMinutes(3);
            string text = null;
            long lastLength = -1;
            int stableRounds = 0;
            while (DateTime.UtcNow < deadline)
            {
                System.Threading.Thread.Sleep(600);
                if (!File.Exists(output)) continue;
                long length;
                try
                {
                    using (FileStream stream = new FileStream(output, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite))
                    {
                        length = stream.Length;
                        if (length == 0) { lastLength = 0; continue; }
                        using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                            text = reader.ReadToEnd();
                    }
                }
                catch (IOException)
                {
                    continue;   // 对方还在写
                }

                if (length == lastLength) stableRounds++;
                else { stableRounds = 0; lastLength = length; }

                if (stableRounds >= 2) break;
            }

            if (string.IsNullOrEmpty(text))
            {
                Console.Error.WriteLine("命令已在会话 " + sessionId + " 里执行，但没有读到输出（也许还在跑）。");
                Console.Error.WriteLine("输出文件：" + output);
                return 1;
            }

            Console.Write(text);
            return 0;
        }
        // ------------------------------------------------------------------ 安装与配置

        /// <summary>
        /// UAC 相关设置。子会话里"点不动 UAC"是结构性问题：同意框跑在安全桌面，
        /// 串流只抓交互桌面，而 consent.exe 又拒绝合成输入，所以再怎么提权也点不了。
        ///
        /// 真正可行的解法是让 UAC **不出现**：把管理员程序的提权策略改成"不提示直接提升"。
        /// 这也是游戏机/串流机的常见取舍（会降低本地安全性，可随时改回）。
        /// </summary>
        private static int DoUac(string[] args)
        {
            const string policy = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
            string action = args.Length > 1 ? args[1].ToLowerInvariant() : "status";

            if (action == "status")
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(policy))
                {
                    int lua = key == null ? -1 : ToInt(key.GetValue("EnableLUA"), -1);
                    int consent = key == null ? -1 : ToInt(key.GetValue("ConsentPromptBehaviorAdmin"), -1);
                    int secure = key == null ? -1 : ToInt(key.GetValue("PromptOnSecureDesktop"), -1);
                    Console.WriteLine("EnableLUA                  = " + lua + "（0 = 完全关闭 UAC）");
                    Console.WriteLine("ConsentPromptBehaviorAdmin = " + consent
                                      + "（0 = 管理员程序静默提权；5 = 默认，弹同意框）");
                    Console.WriteLine("PromptOnSecureDesktop      = " + secure
                                      + "（1 = 同意框在安全桌面，串流里看不到；0 = 显示在交互桌面）");
                    Console.WriteLine();
                    Console.WriteLine(consent == 0
                        ? "当前：管理员程序不会弹 UAC —— 在分身里双击也能直接起来。"
                        : "当前：会弹 UAC。想让分身里双击也能启动，执行 `cdesk uac silent`。");
                }
                return 0;
            }

            if (action != "silent" && action != "default")
            {
                Console.Error.WriteLine("用法：cdesk uac status|silent|default");
                return 2;
            }

            int code = EnsureElevated(args);
            if (code >= 0) return code;

            int behavior = action == "silent" ? 0 : 5;
            int desktop = action == "silent" ? 0 : 1;
            try
            {
                using (Microsoft.Win32.RegistryKey key =
                       Microsoft.Win32.Registry.LocalMachine.OpenSubKey(policy, true))
                {
                    if (key == null) throw new InvalidOperationException("打不开策略注册表项。");
                    key.SetValue("ConsentPromptBehaviorAdmin", behavior, Microsoft.Win32.RegistryValueKind.DWord);
                    key.SetValue("PromptOnSecureDesktop", desktop, Microsoft.Win32.RegistryValueKind.DWord);
                }
                Console.WriteLine(action == "silent"
                    ? "已改为「管理员程序静默提权」：分身里双击需要管理员的程序也不会弹 UAC。"
                    : "已恢复默认 UAC：提权时会弹同意框（在安全桌面，串流里看不到）。");
                Console.WriteLine("改动立即生效，无需重启。恢复默认：cdesk uac default");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("设置失败：" + ChildLink.Flatten(ex));
                return 1;
            }
        }

        private static int ToInt(object value, int fallback)
        {
            if (value == null) return fallback;
            int parsed;
            return int.TryParse(value.ToString(), out parsed) ? parsed : fallback;
        }

        private static int DoInstall(string[] args)
        {
            int elevated = EnsureElevated(args);
            if (elevated >= 0) return elevated;

            Config config = Config.Load();
            config.EnsureDefaults();
            string user = Option(args, "--user");
            Setup.InstallReport report = Setup.Install(config, user, user, Option(args, "--keep-uac") != null);

            Console.WriteLine("cdesk 环境准备");
            Console.WriteLine(new string('-', 52));
            foreach (string line in report.Lines) Console.WriteLine(line);
            Console.WriteLine(new string('-', 52));
            Console.WriteLine(report.Warnings.Count == 0
                ? "完成。下一步：`cdesk up`。"
                : "完成，但有 " + report.Warnings.Count + " 条警告需要看一眼。");
            // 有警告也返回 0：设置可能仍然可用，警告里写清了哪一项没做成。
            return 0;
        }

        private static int DoUninstall(string[] args)
        {
            int elevated = EnsureElevated(args);
            if (elevated >= 0) return elevated;

            Config config = Config.Load();
            Setup.InstallReport report = Setup.Uninstall(config, Option(args, "--user"));
            foreach (string line in report.Lines) Console.WriteLine(line);
            return 0;
        }

        private static int DoConfig(string[] args)
        {
            Config config = Config.Load();
            config.EnsureDefaults();
            if (args.Length == 1 || args[1].ToLowerInvariant() == "list")
            {
                string[] keys =
                {
                    Config.KeyUser, Config.KeySize, Config.KeyTimeout, Config.KeySunshineExe,
                    Config.KeySunshinePort, Config.KeySunshineElevate, Config.KeyRustDeskPort
                };
                foreach (string key in keys)
                    Console.WriteLine(key.PadRight(22) + " = " + config.Get(key, ""));
                return 0;
            }

            string action = args[1].ToLowerInvariant();
            if (action == "get" && args.Length >= 3)
            {
                Console.WriteLine(config.Get(args[2], ""));
                return 0;
            }
            if (action == "set" && args.Length >= 4)
            {
                config.Set(args[2], args[3]);
                config.Save();
                Console.WriteLine("已设置 " + args[2] + " = " + args[3]);
                return 0;
            }
            Console.Error.WriteLine("用法：cdesk config [list | get <键> | set <键> <值>]");
            return 2;
        }

        private static int DoPassword()
        {
            Config config = Config.Load();
            config.EnsureDefaults();
            string password = PromptPassword(config, config.TargetUser);
            if (password == null) return 1;
            if (Native.PasswordRejected(config.TargetUser, password))
            {
                Console.Error.WriteLine("Windows 拒绝了这个密码，未保存。");
                return 1;
            }
            CredentialStore.Save(config.TargetUser, password);
            Console.WriteLine("已保存 " + config.TargetAccount + " 的登录密码（DPAPI 加密，仅本机本账户可解）。");
            return 0;
        }

        private static int DoLog(string[] args)
        {
            int count = 40;
            string n = Option(args, "-n");
            if (!string.IsNullOrEmpty(n)) int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out count);
            if (!File.Exists(Paths.LogFile))
            {
                Console.WriteLine("还没有日志：" + Paths.LogFile);
                return 0;
            }
            string[] lines = File.ReadAllLines(Paths.LogFile, Encoding.UTF8);
            int start = Math.Max(0, lines.Length - Math.Max(1, count));
            for (int i = start; i < lines.Length; i++) Console.WriteLine(lines[i]);
            return 0;
        }

        // ------------------------------------------------------------------ 伙伴进程

        /// <summary>取守护进程；没跑就先拉起来（隐藏窗口，不弹控制台）。</summary>
        private static bool EnsureDaemon()
        {
            if (Pipes.Exists(Pipes.ControlName(), 400)) return true;

            Log.Write("启动守护进程");
            // 用 cmd 的 /c 起进程，并把它的标准流重定向到 nul：
            //  · 直接 CreateProcess 会让守护进程继承命令行的 stdout/stderr 句柄，调用方要等句柄关闭才结束，
            //    表现就是"命令卡住不返回"；
            //  · ShellExecute 虽然不继承句柄，但它依赖外壳，在被沙箱/服务限制的环境里可能直接阻塞。
            // 走 cmd + nul 重定向两头都不占，且不会多出一个控制台窗口。
            ProcessStartInfo start = new ProcessStartInfo("cmd.exe",
                "/c \"\"" + SelfPath() + "\" " + InternalDaemon + " >nul 2>&1\"");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WorkingDirectory = Paths.InstallRoot;
            try
            {
                Process.Start(start);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("无法启动守护进程：" + ex.Message);
                return false;
            }

            for (int i = 0; i < 80; i++)
            {
                Thread.Sleep(250);
                if (Pipes.Exists(Pipes.ControlName(), 300)) return true;
            }
            string problem;
            DaemonReachable(out problem);
            Console.Error.WriteLine("守护进程启动超时" + (problem == null ? "" : "（" + problem + "）")
                                    + "，请查看 " + Paths.LogFile);
            return false;
        }

        /// <summary>
        /// 守护进程是否可达。
        /// 返回 false 时 <paramref name="problem"/> 为 null 表示"它确实没在跑"，
        /// 非 null 表示"它在跑但连不上"，并给出具体原因（访问被拒绝 / 超时等）。
        /// 两者处理方式完全不同，不能都报成"未运行"。
        /// </summary>
        private static bool DaemonReachable(out string problem)
        {
            problem = null;
            string error;
            if (Pipes.Exists(Pipes.ControlName(), 500, out error)) return true;
            if (string.IsNullOrEmpty(error)) return false;
            bool missing = error.IndexOf("找不到", StringComparison.Ordinal) >= 0
                           || error.IndexOf("not find", StringComparison.OrdinalIgnoreCase) >= 0
                           || error.IndexOf("cannot find", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!missing) problem = error;
            return false;
        }

        /// <summary>这些命令需要和守护进程通信；守护进程若是管理员的，普通终端会被拒。</summary>
        private static bool NeedsElevationForDaemon(string command)
        {
            switch (command)
            {
                case "status": case "stop": case "down": case "sun": case "rd":
                case "launch": case "show": case "hide": case "web": case "exec":
                    break;
                default:
                    return false;
            }

            try
            {
                Pipes.Call(Pipes.ControlName(), new Message("PING"), 800, 3000);
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
            catch (Exception ex)
            {
                string message = ChildLink.Flatten(ex);
                return message.IndexOf("拒绝访问", StringComparison.Ordinal) >= 0
                       || message.IndexOf("Access is denied", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
        /// <summary>发一条命令给守护进程；守护进程不在时返回 null。</summary>
        private static Message AskDaemon(Message request, int timeoutMs)
        {
            // 守护进程的管道是"一次连接服务一个请求"：它回复完就关掉这个实例、再建下一个。
            // 客户端紧跟着再连时，偶尔会撞上正在切换的实例，拿到 ERROR_ACCESS_DENIED
            // （180 上 stop 时实测过："访问被拒绝"，实际守护进程还活着）。
            // 所以遇到这种"被拒/管道忙"要重试几次，别的错误（比如没在运行）不重试。
            string last = null;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    return Pipes.Call(Pipes.ControlName(), request, 1000, timeoutMs);
                }
                catch (Exception ex)
                {
                    last = ChildLink.Flatten(ex);
                    bool retryable = ex is UnauthorizedAccessException
                                     || last.IndexOf("拒绝", StringComparison.Ordinal) >= 0
                                     || last.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0
                                     || (last.IndexOf("管道", StringComparison.Ordinal) >= 0 && last.IndexOf("使用", StringComparison.Ordinal) >= 0);
                    if (!retryable || attempt == 3) break;
                    System.Threading.Thread.Sleep(150);
                }
            }
            Log.Write("与守护进程通信失败：" + last);
            return null;
        }

        private static string SelfPath()
        {
            try { return Process.GetCurrentProcess().MainModule.FileName; }
            catch (Exception) { return Paths.Executable; }
        }

        /// <summary>
        /// 需要管理员的命令自己提权：以 runas 重新执行同样的参数并等待退出。
        /// 返回 &gt;= 0 表示"已经由子进程完成"，调用方直接返回这个退出码；
        /// 返回 -1 表示当前已经是管理员，可以继续执行。
        ///
        /// 提权后的子进程会拿到一个新控制台窗口，原来的输出就丢了（用户看到的是
        /// "命令毫无反应，窗口一闪而过"）。这里让子进程把输出同时写一份到临时文件，
        /// 父进程边等边转发，于是无论在原控制台还是被重定向的环境里都能看到进度。
        /// </summary>
        private static int EnsureElevated(string[] args)
        {
            if (Native.IsElevated) return -1;

            string relay = Path.Combine(Path.GetTempPath(), "cdesk-out-" + Guid.NewGuid().ToString("N") + ".txt");
            StringBuilder line = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) line.Append(' ');
                line.Append(Quote(args[i]));
            }
            line.Append(" --out ").Append(Quote(relay));

            ProcessStartInfo start = new ProcessStartInfo(SelfPath(), line.ToString());
            start.UseShellExecute = true;
            start.Verb = "runas";
            start.WorkingDirectory = Paths.InstallRoot;
            try
            {
                Console.WriteLine("（需要管理员权限，正在请求提权；输出会在下面陆续显示）");
                using (Process process = Process.Start(start))
                {
                    int consumed = 0;
                    while (!process.HasExited)
                    {
                        consumed = Pump(relay, consumed);
                        Thread.Sleep(150);
                    }
                    consumed = Pump(relay, consumed);
                    return process.ExitCode;
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                if (ex.NativeErrorCode == Native.ErrorCancelled)
                {
                    Console.Error.WriteLine("已取消管理员授权，命令未执行。");
                    return 1;
                }
                Console.Error.WriteLine("提权失败：" + ex.Message);
                return 1;
            }
            finally
            {
                try { File.Delete(relay); } catch (Exception) { }
            }
        }

        /// <summary>把子进程写到中继文件里的新内容转发到当前控制台，返回已消费的字符数。</summary>
        private static int Pump(string path, int consumed)
        {
            try
            {
                if (!File.Exists(path)) return consumed;
                string text;
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    text = reader.ReadToEnd();
                }
                if (text.Length > consumed)
                {
                    Console.Write(text.Substring(consumed));
                    Console.Out.Flush();
                    return text.Length;
                }
                return consumed;
            }
            catch (Exception)
            {
                return consumed;
            }
        }

        private static string Quote(string argument)
        {
            if (string.IsNullOrEmpty(argument)) return "\"\"";
            return argument.IndexOf(' ') >= 0 ? "\"" + argument.Replace("\"", "\\\"") + "\"" : argument;
        }

        // ------------------------------------------------------------------ 参数与输入

        private static string Option(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        private static bool HasFlag(string[] args, string name)
        {
            foreach (string arg in args)
                if (string.Equals(arg, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// 隐藏输入的密码提示。子会话的 RDP 登录要的是账户真实密码，不是 Hello PIN——
        /// 这一点最容易踩坑，所以在提示里直接写明。
        /// </summary>
        private static string PromptPassword(Config config, string user)
        {
            Console.WriteLine();
            Console.WriteLine("需要 " + Environment.MachineName + "\\" + user + " 的 Windows 登录密码（不是 PIN，也不会显示在屏幕上）。");
            Console.Write("密码：");
            StringBuilder text = new StringBuilder();
            try
            {
                while (true)
                {
                    ConsoleKeyInfo key = Console.ReadKey(true);
                    if (key.Key == ConsoleKey.Enter) break;
                    if (key.Key == ConsoleKey.Backspace)
                    {
                        if (text.Length > 0) text.Length--;
                        continue;
                    }
                    if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
                }
                Console.WriteLine();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine("无法读取输入（没有可交互控制台）：" + ex.Message);
                return null;
            }

            if (text.Length == 0)
            {
                Console.Error.WriteLine("密码为空，已取消。");
                return null;
            }
            return text.ToString();
        }

        private static bool SafeChildSessions()
        {
            try { return Native.ChildSessionsEnabled(); }
            catch (Exception) { return false; }
        }

        private static uint? SafeChildSessionId()
        {
            try { return Native.ChildSessionId(); }
            catch (Exception) { return null; }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("cdesk " + Version + " — Windows 桌面分身命令行（无窗口、无托盘）");
            Console.WriteLine();
            Console.WriteLine("用法：cdesk <命令> [选项]");
            Console.WriteLine();
            Console.WriteLine("  install [--user 账户] [--keep-uac]   一次准备：子会话、系统项、助手自启、防火墙、UAC 静默");
            Console.WriteLine("  up [--user 账户] [--password 密码]   建立/连接子会话（起守护进程）");
            Console.WriteLine("  down                                 断开 RDP 并注销子会话（关掉其中的程序）");
            Console.WriteLine("  stop                                 只停守护进程，子会话保留");
            Console.WriteLine("  status                               守护进程 / 子会话 / 助手 / 串流状态");
            Console.WriteLine("  show | hide                          把分身画面显示到当前桌面 / 收回屏幕外");
            Console.WriteLine("  sun status|start|stop|restart        串流控制");
            Console.WriteLine("  sun creds <账号> <密码>              注册串流网页端账号（不需要浏览器）");
            Console.WriteLine("  sun pin <PIN>                        用 -0 模式配对（不经过网页端，避开 CSRF）");
            Console.WriteLine("  web                                  打印串流网页端完整地址（端口会自动避让）");
            Console.WriteLine("  rd status|start|stop                 在子会话里起/停 RustDesk");
            Console.WriteLine("  audio [stream|mute|off]              子会话声音去向（默认 stream：主会话听不到、串流有声）");
            Console.WriteLine("  launch <exe> [参数...] [--elevated]  在子会话里启动程序");
            Console.WriteLine("  exec <会话号> <cdesk 命令...>        把命令注入指定会话执行（远程维护，不要密码）");
            Console.WriteLine("  autostart [on|off|install|uninstall] 可选：登录后/睡眠唤醒后自动拉起分身与串流");
            Console.WriteLine("                                       --run-as <账户> 指定任务归属（默认当前账户）");
            Console.WriteLine("  doctor [--fix]                       环境体检；--fix 自动修可修项");
            Console.WriteLine("  uac status|silent|default            UAC 策略（silent = 管理员程序不再弹同意框）");
            Console.WriteLine("  config list|get <键>|set <键> <值>   配置项（见 docs\\项目说明.md）");
            Console.WriteLine("  passwd                               保存目标账户的 Windows 登录密码（DPAPI）");
            Console.WriteLine("  log [-n 行数] | version | help        日志 / 版本 / 帮助");
            Console.WriteLine("  uninstall                            移除助手自启、开机自启与防火墙规则");
            Console.WriteLine();
            Console.WriteLine("典型顺序：install → up → sun start →（用完）down");
            Console.WriteLine("数据目录：" + Paths.DataDirectory);
        }
    }
}