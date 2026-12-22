using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CDesk
{
    /// <summary>
    /// 守护进程：整个方案里唯一长期活着的进程。
    ///
    /// 它做三件事：
    ///  1) 持有一个屏幕外的隐藏窗口，里面是 RDP ActiveX——子会话靠这条连接存活，
    ///     连接一断，子会话里的画面、声音、Sunshine 捕获都会失效；
    ///  2) 在命名管道上接收命令行发来的指令；
    ///  3) 通过助手管道把"在分身里启动 Sunshine"这类请求转给子会话内部。
    ///
    /// 没有界面、没有托盘、没有图标：正因为如此，关闭查看器的行为也被去掉了——
    /// 用户只能通过 `cdesk down` 显式结束，避免误关窗口把正在跑的游戏一起带走。
    /// </summary>
    internal sealed class Daemon : ApplicationContext
    {
        private const int DefaultConnectTimeout = 90;

        private readonly Config _config;
        private readonly ChildLink _link;
        private readonly SynchronizationContext _sync;
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private readonly System.Windows.Forms.Timer _watch;
        private readonly object _dispatchGate = new object();

        private Thread _pipeThread;
        private System.Threading.Timer _autoStreamTimer;
        private int _autoStreamAttempts;
        private volatile bool _stopping;
        private string _stateText = "未连接";
        private bool _wasConnected;
        private uint? _sessionId;

        internal Daemon(Config config)
        {
            _config = config;

            // 顺手清理部署留下的旧版本 exe（保留最近 3 个）。
            // 守护进程是提权跑的，程序目录可写；普通终端里删不动就算了（失败静默）。
            Paths.PruneOldBinaries(3);

            // 音频档位在连接前就要定好：RDP 只在建立连接时读这些设置。
            string audioMode = _config.Get(Config.KeyAudioMode, "stream");
            ChildLink.MuteAudio = !string.Equals(audioMode, "stream", StringComparison.OrdinalIgnoreCase)
                                  && !string.Equals(audioMode, "off", StringComparison.OrdinalIgnoreCase);
            bool audioStream = string.Equals(audioMode, "stream", StringComparison.OrdinalIgnoreCase);
            bool audioOff = string.Equals(audioMode, "off", StringComparison.OrdinalIgnoreCase);
            Log.Write("音频模式 " + audioMode + (ChildLink.MuteAudio
                ? "（不重定向：主会话听不到子会话声音，串流也没有声音）"
                : audioStream
                    ? "（保留重定向 + 静音本进程音频会话：主会话听不到、串流有声）"
                    : "（保留重定向、不静音：主会话与串流都能听到）"));

            KeepAwake(true);

            // 串流有声模式：RDP 把子会话声音送到本进程（守护进程），由 Sunshine 在子会话里抓取；
            // 本进程在主会话里的那路声音要静音，否则主会话也会听见。
            // 只静音"本进程的音频会话"，不动系统默认设备（那会静音整个主会话）。
            StartAudioSessionWatch(audioMode);
            _link = new ChildLink();

            int width;
            int height;
            _config.GetSize(out width, out height);
            _link.EnsureHost(new System.Drawing.Size(width, height));

            // 控件创建后 WinForms 才装好同步上下文；必须先建窗口再取，否则 Post 会落到错误的线程。
            _sync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            // 2 秒一次的状态巡检：RDP 会话被外部断开时，及时把状态改回"未连接"，
            // 否则 `cdesk status` 会一直报告一个已经死掉的会话。
            _watch = new System.Windows.Forms.Timer();
            _watch.Interval = 2000;
            _watch.Tick += OnWatchTick;
            _watch.Start();

            StartPipeServer();
            Log.Write("守护进程就绪，控制管道 " + Pipes.ControlName());
        }

        internal void Shutdown()
        {
            _stopping = true;
            // 兜底：RDP 控件在音频会话还挂着时 Dispose 可能卡死（165 上实测过一次），
            // 那样进程会留在原地、管道却已关掉，后面的 `up` 会因为"已经有一个守护进程"而超时。
            // 这里另外开一个线程，2.5 秒后无论如何硬退出。
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(2500);
                try { Environment.Exit(0); } catch (Exception) { }
            });
            try { _watch.Stop(); } catch (Exception) { }
            try { StopAutoStreamTimer(); } catch (Exception) { }
            try { _link.Dispose(); } catch (Exception) { }
            try { ExitThread(); } catch (Exception) { }
        }

        private void OnWatchTick(object sender, EventArgs e)
        {
            try
            {
                int state = _link.State;
                if (_wasConnected && state != 1)
                {
                    _wasConnected = false;
                    _sessionId = null;
                    _stateText = "已断开";
                    Log.Write("RDP 连接已断开（子会话可能被注销或查看器被关闭）。");
                }
                else if (state == 1)
                {
                    bool firstTime = !_wasConnected;
                    _wasConnected = true;
                    _stateText = "已连接";
                    if (!_sessionId.HasValue) _sessionId = Native.ChildSessionId();
                    if (firstTime) AutoStartStreaming();
                }
            }
            catch (Exception ex)
            {
                Log.Write("巡检异常：" + ex.Message);
            }

            WriteStatusSnapshot();
        }

        /// <summary>
        /// 周期性写一份状态快照到 data\status.txt。
        ///
        /// 管道是唯一入口，但它可能因为权限/占用连不上；有了这份快照，
        /// 命令行即使连不上也能告诉使用者"守护进程还活着、子会话是什么状态"。
        /// 写入用临时文件再替换，避免读到半截内容。
        /// </summary>
        private void WriteStatusSnapshot()
        {
            try
            {
                int state = 0;
                try { state = _link.State; }
                catch (Exception) { }
                uint? session = Native.ChildSessionId();
                StringBuilder text = new StringBuilder();
                text.AppendLine("updated=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                text.AppendLine("pid=" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
                text.AppendLine("daemonSession=" + Native.CurrentSessionId.ToString(CultureInfo.InvariantCulture));
                text.AppendLine("elevated=" + (Native.IsElevated ? "1" : "0"));
                text.AppendLine("state=" + (state == 1 ? "已连接" : _stateText));
                text.AppendLine("connected=" + (state == 1 ? "1" : "0"));
                text.AppendLine("childSession=" + (session.HasValue ? session.Value.ToString(CultureInfo.InvariantCulture) : "0"));
                text.AppendLine("account=" + _config.TargetAccount);
                text.AppendLine("crossAccount=" + (_config.CrossAccount ? "1" : "0"));

                string temporary = Paths.StatusFile + ".tmp";
                File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(false));
                if (File.Exists(Paths.StatusFile)) File.Delete(Paths.StatusFile);
                File.Move(temporary, Paths.StatusFile);
            }
            catch (Exception)
            {
                // 快照失败不影响守护进程本身。
            }
        }

        // ------------------------------------------------------------------ 管道服务

        private void StartPipeServer()
        {
            _pipeThread = new Thread(PipeLoop);
            _pipeThread.IsBackground = true;
            _pipeThread.Name = "cdesk-control";
            _pipeThread.Start();
        }

        private void PipeLoop()
        {
            string name = Pipes.ControlName();
            PipeSecurity security = Pipes.ControlSecurity();
            while (!_stopping)
            {
                try
                {
                    using (NamedPipeServerStream pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                               PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security))
                    {
                        // 守护进程是高完整性；把管道标签压到中等，
                        // 否则普通权限的命令行会被"禁止向上写"挡住。
                        PipeLabel.RelaxToMedium(pipe);
                        pipe.WaitForConnection();
                        Message request = null;
                        try
                        {
                            request = Frame.Read(pipe, 10000);
                        }
                        catch (Exception ex)
                        {
                            Log.Write("控制管道读取出错：" + ex.Message);
                        }
                        if (request == null) continue;

                        Message reply = Dispatch(request);
                        try
                        {
                            Frame.Write(pipe, reply, 15000);
                        }
                        catch (Exception ex)
                        {
                            Log.Write("控制管道回写出错：" + ex.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (_stopping) return;
                    Log.Write("控制管道异常，1 秒后重建：" + ex.Message);
                    Thread.Sleep(1000);
                }
            }
        }

        /// <summary>
        /// 把命令搬到 UI 线程执行：RDP 控件有线程亲和性，连接与状态读取都必须在那个线程上。
        /// 等待带超时，避免某条命令卡死时把整个命令行也拖住。
        /// </summary>
        private Message Dispatch(Message request)
        {
            Message reply = null;
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            try
            {
                _sync.Post(delegate
                {
                    try
                    {
                        reply = Handle(request);
                    }
                    catch (Exception ex)
                    {
                        reply = Message.Fail(request.Command, "守护进程处理失败：" + ChildLink.Flatten(ex));
                        Log.Write("处理 " + request.Command + " 失败：" + ChildLink.Flatten(ex));
                    }
                    finally
                    {
                        done.Set();
                    }
                }, null);
            }
            catch (Exception ex)
            {
                return Message.Fail(request.Command, "无法投递到 UI 线程：" + ex.Message);
            }

            int timeout = TimeoutFor(request.Command);
            if (!done.Wait(timeout))
                return Message.Fail(request.Command, "命令 " + request.Command + " 超时（" + timeout / 1000 + " 秒）未完成。");

            return reply ?? Message.Fail(request.Command, "没有返回结果。");
        }

        private static int TimeoutFor(string command)
        {
            switch ((command ?? "").ToUpperInvariant())
            {
                case "UP": return 240000;
                case "DOWN": return 60000;
                default: return 30000;
            }
        }

        private Message Handle(Message request)
        {
            switch ((request.Command ?? "").ToUpperInvariant())
            {
                case "PING":
                    return Ping(request);
                case "STATUS":
                    return Status(request);
                case "UP":
                    return DoUp(request);
                case "DOWN":
                    return DoDown(request);
                case "SHUTDOWN":
                    ScheduleExit(300);
                    return new Message("SHUTDOWN").Set("message", "守护进程已停止（未注销子会话）。");
                case "SUN_STATUS":
                    return SunStatus(request);
                case "SUN_START":
                    return SunCommand(request, "SUN_START");
                case "SUN_UNPAIR":
                    return SunUnpair(request);
                case "SUN_STOP":
                    return SunCommand(request, "SUN_STOP");
                case "SUN_CREDS":
                    return SunCommand(request, "SUN_CREDS");
                case "SUN_PIN":
                    return SunCommand(request, "SUN_PIN");

                case "RD_STATUS":
                case "RD_START":
                case "RD_STOP":
                    return RustDeskCommand(request);
                case "LAUNCH":
                    return Launch(request);
                case "SHOW":
                    _link.SetVisible(true);
                    return new Message("SHOW").Set("message", "分身画面已显示到主桌面。操作完记得 `cdesk hide`。");
                case "HIDE":
                    _link.SetVisible(false);
                    return new Message("HIDE").Set("message", "分身画面已收回屏幕外。");
                default:
                    return Message.Fail(request.Command, "未知命令：" + request.Command);
            }
        }

        // ------------------------------------------------------------------ 各命令

        private Message Ping(Message request)
        {
            Message reply = new Message(request.Command);
            reply.Set("session", Native.CurrentSessionId)
                 .Set("pid", Process.GetCurrentProcess().Id)
                 .Set("version", Program.Version)
                 .Set("user", Environment.UserName)
                 .Set("elevated", Native.IsElevated)
                 .Set("root", Paths.InstallRoot);
            return reply;
        }

        private Message Status(Message request)
        {
            Message reply = Ping(request);
            int state = _link.State;
            uint? session = Native.ChildSessionId();
            _sessionId = session;
            string account = _config.TargetAccount;

            reply.Set("state", state == 1 ? "已连接" : _stateText)
                 .Set("connected", state == 1)
                 .Set("childSession", session.HasValue ? session.Value.ToString(CultureInfo.InvariantCulture) : "0")
                 .Set("account", account)
                 .Set("crossAccount", _config.CrossAccount)
                 .Set("uptime", (int)(DateTime.UtcNow - _startedAt).TotalSeconds);

            if (state == 1 && session.HasValue)
            {
                // 助手是单线程的：它正在启动 Sunshine 时，2.5 秒的 PING 会超时，
                // 界面就会误报"助手无响应"。给足 8 秒。
                Message agent = AgentClient.Call(_config, session.Value, new Message("PING"), 8000);
                reply.Set("agent", agent.Ok);
                if (agent.Ok)
                {
                    reply.Set("agentElevated", agent.GetBool("elevated"));
                    HostStatus host = QuerySunshine(session.Value);
                    reply.Set("sun", host.StateText).Set("sunPort", host.Port).Set("sunMessage", host.Message);
                }
                else
                {
                    reply.Set("agentMessage", agent.Error);
                }
            }
            else
            {
                reply.Set("agent", false);
            }
            return reply;
        }

        private Message DoUp(Message request)
        {
            if (_link.State == 1)
            {
                uint? existing = Native.ChildSessionId();
                Message already = new Message("UP");
                already.Set("session", existing.HasValue ? existing.Value.ToString(CultureInfo.InvariantCulture) : "0")
                       .Set("message", "子会话已经在运行。");
                return already;
            }

            int width;
            int height;
            _config.GetSize(out width, out height);
            if (request.Fields.ContainsKey("width") && request.Fields.ContainsKey("height"))
            {
                width = request.GetInt("width", width);
                height = request.GetInt("height", height);
            }

            string user = request.Get("user", _config.TargetUser);
            string account = Environment.MachineName + "\\" + user;
            string password = request.Get("password");
            if (string.IsNullOrEmpty(password)) password = CredentialStore.Load(user);
            if (string.IsNullOrEmpty(password))
                return Message.Fail("UP", "需要 " + account + " 的 Windows 登录密码（不是 PIN）。加 --password 或在交互终端里运行由本程序提示输入。");

            if (Native.PasswordRejected(user, password))
            {
                CredentialStore.Clear();
                return Message.Fail("UP", "Windows 拒绝了这个密码（" + account + "）。已清除保存的密码，请重新确认后重试。");
            }

            _stateText = "连接中";

            // 与命令行重复一次这个检查：守护进程才是真正发起连接的一方，
            // 直接调管道或换了客户端时也要能给出可读的原因。
            string listenerDetail;
            if (!Native.RdpListenerReady(out listenerDetail))
            {
                _stateText = "连接失败";
                Log.Write("放弃连接：RDP 监听器未就绪（" + listenerDetail + "）");
                return Message.Fail("UP", "RDP 监听器没有就绪：" + listenerDetail
                    + Environment.NewLine
                    + "监听器创建失败时服务仍显示运行中，客户端只会得到「出现了内部错误」。"
                    + "以管理员身份运行 scripts\\repair-rdp-listener.ps1 后重试。");
            }

            Log.Write("开始建立子会话：account=" + account + " size=" + width + "x" + height);
            _link.EnsureHost(new System.Drawing.Size(width, height));
            ConnectResult result = _link.Connect(account, password, _config.GetInt(Config.KeyTimeout, DefaultConnectTimeout));

            if (!result.Success)
            {
                _stateText = "连接失败";
                // RDP 控件只会说"出现了内部错误"，把系统日志里的真实原因一并带上，
                // 否则用户和日志都无从下手。
                string diagnosis = RdpDiagnostics.RecentFailure(3);
                string message = result.Error + diagnosis;

                // 这台机器上跨账户（子会话账户 ≠ 控制台账户）会被 RDP 的授权检查拒绝，
                // 日志里是 AccessCheck/AuthorizeClient。直接把结论写进错误里，别让用户再猜。
                if (diagnosis.IndexOf("AccessCheck", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    message += Environment.NewLine
                        + "判断：这台机器拒绝了「跨账户」子会话（子会话账户与控制台账户不同）。"
                        + Environment.NewLine
                        + "解决：改用控制台账户建分身 —— cdesk up --user " + Environment.UserName;
                }

                Log.Write("子会话建立失败：" + message.Replace(Environment.NewLine, " | "));
                Message failed = Message.Fail("UP", message);
                failed.Set("state", _stateText);
                return failed;
            }

            _sessionId = result.SessionId;
            _wasConnected = true;
            _stateText = "已连接";

            // 连接时窗口是显示着的（子会话初始化需要它真的被显示），连上之后立刻收起来：
            // 用户要的是"后台开一个桌面"，不该在屏幕上看到这块画面。
            // 需要看/操作分身时用 `cdesk show`。
            _link.SetVisible(false);

            // 只有真正登录成功才落盘，避免把打错的密码记住。
            // 有密码就存（DPAPI 按当前用户加密），因为 `cdesk sun start` 要用它自动注册
            // Sunshine 网页端账号；不给用户再加一个"记得带 --save"的坑。
            if (!string.IsNullOrEmpty(password)) CredentialStore.Save(user, password);

            Message reply = Ping(new Message("UP"));
            reply.Command = "UP";
            reply.Set("session", (int)result.SessionId)
                 .Set("state", _stateText)
                 .Set("account", account)
                 .Set("message", "子会话 " + result.SessionId + " 已建立（" + width + "x" + height + "）。");

            // 助手是登录后由启动项拉起的，给它一点时间；拿不到也不算失败。
            Message agent = AgentClient.Call(_config, result.SessionId, new Message("PING"), 4000);
            reply.Set("agent", agent.Ok);
            if (!agent.Ok) reply.Set("agentMessage", agent.Error);

            // 手动/自启动 `up` 走的是这条路：这里已经连上，巡检里的"第一次连上"分支不会再触发，
            // 所以必须在这里主动排一次自动串流（以前只在巡检里排，导致 autoStream 从来没生效过）。
            AutoStartStreaming();
            return reply;
        }

        private Message DoDown(Message request)
        {
            uint? session = Native.ChildSessionId();
            string message;
            try
            {
                _link.Disconnect();
                _wasConnected = false;
                _stateText = "未连接";

                if (session.HasValue)
                {
                    ChildLink.Logoff(session.Value);
                    message = "已断开 RDP 并注销子会话 " + session.Value + "，其中的程序已关闭。";
                }
                else
                {
                    message = "已断开 RDP。当前没有可注销的子会话。";
                }
            }
            catch (Exception ex)
            {
                message = "注销子会话失败：" + ChildLink.Flatten(ex)
                          + "（跨账户时注销需要会话所有者身份；可在该会话内手动注销，或重启电脑）";
                Log.Write(message);
            }

            _sessionId = null;
            Message reply = new Message("DOWN");
            reply.Set("message", message);
            ScheduleExit(1200);
            return reply;
        }

        /// <summary>
        /// 连上子会话后自动把串流拉起来（autoStream）。
        ///
        /// 这是"唤醒/开机自动恢复"的另一半：自启动任务只负责 `cdesk up`，
        /// 子会话建立后如果没人起 Sunshine，机器醒了也还是连不上。
        /// 等几秒是因为子会话刚建立时助手还没就绪，立刻发命令会失败。
        /// </summary>
        private void AutoStartStreaming()
        {
            if (!string.Equals(_config.Get(Config.KeyAutoStream, "on"), "on", StringComparison.OrdinalIgnoreCase))
                return;

            // 一定要把 Timer 存成字段：以前用局部变量注册，委托/句柄没有外部根引用，
            // 8 秒之内被 GC 回收，回调一次都不跑——165 重启后"子会话起来了但 Sunshine 没起"。
            // 另外子会话刚建立时助手不一定就绪，失败要重试（每 15 秒一次，最多 6 次）。
            _autoStreamAttempts = 0;
            if (_autoStreamTimer != null)
            {
                _autoStreamTimer.Dispose();
                _autoStreamTimer = null;
            }
            _autoStreamTimer = new System.Threading.Timer(AutoStreamTick, null, 8000, 15000);
        }

        private void AutoStreamTick(object state)
        {
            try
            {
                int attempt = ++_autoStreamAttempts;
                Message status = SunStatus(null);
                if (status != null && status.Ok && status.Get("state") == "运行中")
                {
                    Log.Write("串流已在运行，跳过自动启动。");
                    StopAutoStreamTimer();
                    return;
                }

                Message reply = SunCommand(new Message("SUN_START"), "SUN_START");
                if (reply != null && reply.Ok)
                {
                    Log.Write("已自动启动串流（autoStream）");
                    StopAutoStreamTimer();
                    return;
                }

                string reason = reply == null ? "守护进程无响应" : reply.Error;
                Log.Write("自动启动串流失败（第 " + attempt + " 次）：" + reason);
                if (attempt >= 6) StopAutoStreamTimer();
            }
            catch (Exception ex)
            {
                Log.Write("自动启动串流异常：" + ex.Message);
                if (_autoStreamAttempts >= 6) StopAutoStreamTimer();
            }
        }

        private void StopAutoStreamTimer()
        {
            if (_autoStreamTimer != null)
            {
                try { _autoStreamTimer.Dispose(); } catch (Exception) { }
                _autoStreamTimer = null;
            }
        }

        /// <summary>
        /// 守护进程活着的时候就别让机器休眠。
        ///
        /// 不这么做的后果是实测过的：笔记本按默认电源计划睡了，几小时后
        /// 整个子会话连同 Sunshine 一起消失，Moonlight 那边显示"离线"。
        /// 释放方式是用 EsContinuous 单独调一次（不再带 SystemRequired）。
        /// </summary>
        private void KeepAwake(bool on)
        {
            try
            {
                string mode = _config.Get(Config.KeyKeepAwake, "system");
                if (!on || string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
                {
                    Native.SetThreadExecutionState(Native.EsContinuous);
                    return;
                }

                uint flags = Native.EsContinuous | Native.EsSystemRequired;
                if (string.Equals(mode, "display", StringComparison.OrdinalIgnoreCase))
                    flags |= Native.EsDisplayRequired;

                uint previous = Native.SetThreadExecutionState(flags);
                if (previous == 0) Log.Write("保活失败：SetThreadExecutionState 返回 0");
                else Log.Write("已阻止系统休眠（模式 " + mode + "）");
            }
            catch (Exception ex)
            {
                Log.Write("保活调用异常：" + ex.Message);
            }
        }

        /// <summary>
        /// 在 audio.mode=stream 时，每 2 秒检查并静音"本进程"在默认渲染端点上的音频会话。
        ///
        /// RDP 控件创建音频会话有延迟（要等连接建立并且有声音流过），所以必须轮询而不是设一次。
        /// 只在状态变化时写日志，免得每 2 秒刷一行。
        /// </summary>
        private void StartAudioSessionWatch(string audioMode)
        {
            bool mute = string.Equals(audioMode, "stream", StringComparison.OrdinalIgnoreCase);
            bool shouldClear = string.Equals(audioMode, "off", StringComparison.OrdinalIgnoreCase);
            int lastCount = -1;

            System.Threading.Timer timer = new System.Threading.Timer(delegate(object state)
            {
                try
                {
                    if (mute)
                    {
                        int count = AudioSessionMute.SetMuteForCurrentProcess(true);
                        if (count != lastCount)
                        {
                            lastCount = count;
                            Log.Write("已静音本进程音频会话（命中 " + count + " 个）");
                        }
                    }
                    else if (shouldClear && lastCount != 0)
                    {
                        AudioSessionMute.SetMuteForCurrentProcess(false);
                        lastCount = 0;
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("音频会话轮询异常：" + ex.Message);
                }
            }, null, 3000, 2000);
        }
        private void ScheduleExit(int delayMs)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(delayMs);
                Shutdown();
            });
        }

        private uint? ActiveSession
        {
            get { return Native.ChildSessionId(); }
        }

        private HostStatus QuerySunshine(uint sessionId)
        {
            string executable = Sunshine.Locate(_config.Get(Config.KeySunshineExe));
            HostStatus status = new HostStatus();
            if (executable == null)
            {
                status.State = HostState.Missing;
                status.Message = "找不到 sunshine.exe。";
                return status;
            }

            SunshineLayout layout;
            try
            {
                // 查询路径不落盘：只推算配置位置与端口。
                layout = SunshineLayout.Prepare(executable, _config.GetInt(Config.KeySunshinePort, 47989), false);
            }
            catch (Exception ex)
            {
                status.State = HostState.Error;
                status.Message = "准备串流配置失败：" + ex.Message;
                return status;
            }

            Message request = new Message("STATUS");
            request.Set("sunshine.exe", layout.Executable).Set("sunshine.conf", layout.Configuration);
            Message reply = AgentClient.Call(_config, sessionId, request, 4000);
            if (!reply.Ok)
            {
                status.State = HostState.Error;
                status.Message = reply.Error;
                status.Port = layout.Port;
                return status;
            }

            status.Port = reply.GetInt("port", layout.Port);
            status.Executable = layout.Executable;
            status.Configuration = layout.Configuration;
            status.Message = reply.Get("message", "");
            string state = reply.Get("state", "");
            if (state == "运行中") status.State = HostState.Running;
            else if (state == "启动中") status.State = HostState.Starting;
            else if (state == "未安装") status.State = HostState.Missing;
            else if (state == "未启动") status.State = HostState.Stopped;
            else status.State = HostState.Error;
            return status;
        }

        /// <summary>
        /// 检查有没有"别的会话里还跑着另一个 Sunshine"。
        ///
        /// 101 上实测：系统里先前装过一份 Sunshine（服务方式跑在主会话），和分身里的那份
        /// 同时抢端口、同时发 mDNS，Moonlight 配对时 PIN 送到另一个实例，结果就是
        /// "输入配对码后连接立刻关闭"。这里只要发现就给出提示（不自动杀，避免误伤）。
        /// </summary>
        private static string ForeignSunshineWarning(uint childSession)
        {
            try
            {
                StringBuilder warning = null;
                foreach (Process process in Process.GetProcessesByName("sunshine"))
                {
                    try
                    {
                        if (process.SessionId == childSession) continue;
                        string path = "";
                        try { path = process.MainModule == null ? "" : process.MainModule.FileName; }
                        catch (Exception) { }
                        if (warning == null) warning = new StringBuilder();
                        warning.Append("⚠ 会话 " + process.SessionId + " 里还跑着另一个 Sunshine（pid " + process.Id
                                       + (string.IsNullOrEmpty(path) ? "" : "，" + path)
                                       + "）：它和分身里的 Sunshine 会抢端口、也会抢 mDNS 名字，配对会串到别的实例上。")
                               .Append(Environment.NewLine)
                               .Append("  建议把那一份停掉/禁用（服务的话：Stop-Service + Set-Service -StartupType Disabled）。");
                    }
                    catch (Exception)
                    {
                        // 读不到某个进程的会话号就跳过它
                    }
                }
                return warning == null ? null : warning.ToString();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private Message SunUnpair(Message request)
        {
            uint? session = ActiveSession;
            if (_link.State != 1 || !session.HasValue)
                return Message.Fail("SUN_UNPAIR", "还没有子会话。先执行 `cdesk up`。");

            string executable = Sunshine.Locate(_config.Get(Config.KeySunshineExe));
            if (executable == null)
                return Message.Fail("SUN_UNPAIR", "找不到 sunshine.exe。把便携版放到程序目录的 Sunshine\\ 下，或 `cdesk config set sunshine.exe <路径>`。");

            SunshineLayout layout;
            try
            {
                layout = SunshineLayout.Prepare(executable, _config.GetInt(Config.KeySunshinePort, 47989), false);
            }
            catch (Exception ex)
            {
                return Message.Fail("SUN_UNPAIR", "准备串流配置失败：" + ex.Message);
            }

            Message stop = new Message("SUN_STOP");
            stop.Set("sunshine.exe", layout.Executable);
            AgentClient.Call(_config, session.Value, stop, 20000);
            System.Threading.Thread.Sleep(2000);

            int cleared = SunshineState.Clear(layout.Configuration);
            Log.Write("串流：已清除 " + cleared + " 条已配对客户端记录");

            Message forward = new Message("SUN_START");
            forward.Set("sunshine.exe", layout.Executable)
                   .Set("sunshine.conf", layout.Configuration)
                   .Set("port", layout.Port)
                   .Set("elevate", _config.Get(Config.KeySunshineElevate, "auto"))
                   .Set("pinMode", _config.Get(Config.KeySunshinePin, "stdin"));
            Message restart = AgentClient.Call(_config, session.Value, forward, 40000);

            Message reply = new Message("SUN_UNPAIR");
            reply.Set("cleared", cleared.ToString(System.Globalization.CultureInfo.InvariantCulture));
            string tail = restart != null && restart.Ok
                ? "Sunshine 已重新启动。"
                : "Sunshine 重启失败：" + (restart == null ? "守护进程无响应" : restart.Error);
            reply.Set("message", "已清除 " + cleared + " 条已配对客户端记录。" + tail);
            return reply;
        }
        private Message SunStatus(Message request)
        {
            uint? session = ActiveSession;
            if (_link.State != 1 || !session.HasValue)
                return Message.Fail("SUN_STATUS", "还没有子会话。先执行 `cdesk up`。");

            HostStatus status = QuerySunshine(session.Value);
            Message reply = new Message("SUN_STATUS");
            string foreign = ForeignSunshineWarning(session.Value);
            string message = status.Message;
            if (!string.IsNullOrEmpty(foreign))
                message = (string.IsNullOrEmpty(message) ? "" : message + Environment.NewLine) + foreign;
            reply.Set("state", status.StateText)
                 .Set("port", status.Port)
                 .Set("message", message)
                 .Set("sunshine.exe", status.Executable)
                 .Set("sunshine.conf", status.Configuration);
            try
            {
                Message pin = AgentClient.Call(_config, session.Value, new Message("PIN_STATUS"), 3000);
                reply.Set("pinReady", pin != null && pin.Ok && pin.Get("ready") == "1" ? "1" : "0");
            }
            catch (Exception) { reply.Set("pinReady", "0"); }
            if (status.State == HostState.Error)
            {
                reply.Ok = false;
                reply.Error = status.Message;
            }
            return reply;
        }

        private Message SunCommand(Message request, string command)
        {
            uint? session = ActiveSession;
            if (_link.State != 1 || !session.HasValue)
                return Message.Fail(command, "还没有子会话。先执行 `cdesk up`。");

            string executable = Sunshine.Locate(_config.Get(Config.KeySunshineExe));
            if (executable == null)
                return Message.Fail(command, "找不到 sunshine.exe。把便携版放到程序目录的 Sunshine\\ 下，或 `cdesk config set sunshine.exe <路径>`。");

            SunshineLayout layout;
            try
            {
                layout = SunshineLayout.Prepare(executable, _config.GetInt(Config.KeySunshinePort, 47989));

                // 自动避让出来的端口要记下来，否则每次重建配置都可能再往上漂一位
                // （47989 被主桌面的串流端占着时，就可能漂成 48991 → 48993 …），
                // 客户端那边看到的主机端口就会莫名其妙地变。
                int configured = _config.GetInt(Config.KeySunshinePort, 47989);
                if (layout.Port != configured)
                {
                    _config.Set(Config.KeySunshinePort, layout.Port.ToString(CultureInfo.InvariantCulture));
                    Log.Write("串流基准端口已固定在 " + layout.Port + "（原本 " + configured + " 被占用）");
                }
            }
            catch (Exception ex)
            {
                return Message.Fail(command, "准备串流配置失败：" + ex.Message);
            }

            // 启动 Sunshine 前先看它有没有网页端账号。没有就用分身的账户和它的 Windows 密码
            // 自动注册一份——否则用户连上 Moonlight 才发现"没注册"，还得回头折腾网页端
            // （而网页端跨机访问会被 CSRF 挡，在分身里用 127.0.0.1 又可能 500）。
            if (command == "SUN_START")
            {
                string credentials = Path.Combine(layout.DataDirectory, "credentials.json");
                if (!File.Exists(credentials))
                {
                    string account = _config.Get(Config.KeyUser, "");
                    string secret = string.IsNullOrEmpty(account) ? null : CredentialStore.Load(account);
                    if (!string.IsNullOrEmpty(account) && !string.IsNullOrEmpty(secret))
                    {
                        // --creds 要求 Sunshine 没在运行（它独占状态文件）。
                        // 注意不能在这里用 Sunshine.FindInCurrentSession 判断：守护进程在会话 1，
                        // 而 Sunshine 跑在分身会话里，那个方法只能看到自己所在会话。
                        // 所以无条件先让助手停一次（没在跑时它会直接返回）。
                        Message stop = new Message("SUN_STOP");
                        stop.Set("sunshine.exe", layout.Executable);
                        AgentClient.Call(_config, session.Value, stop, 20000);
                        System.Threading.Thread.Sleep(2000);

                        Message creds = new Message("SUN_CREDS");
                        creds.Set("sunshine.exe", layout.Executable)
                             .Set("sunshine.conf", layout.Configuration)
                             .Set("port", layout.Port)
                             .Set("user", account)
                             .Set("password", secret);
                        Message credsReply = AgentClient.Call(_config, session.Value, creds, 40000);
                        Log.Write(credsReply.Ok
                            ? "已自动注册 Sunshine 网页端账号：" + account
                            : "自动注册 Sunshine 账号失败：" + credsReply.Error);
                    }
                }
            }

            Message forward = new Message(command);
            forward.Set("sunshine.exe", layout.Executable)
                   .Set("sunshine.conf", layout.Configuration)
                   .Set("port", layout.Port)
                   .Set("elevate", _config.Get(Config.KeySunshineElevate, "auto"))
                   .Set("pinMode", _config.Get(Config.KeySunshinePin, "stdin"));

            // 注册账号要用调用方传进来的账号密码（命令行参数）。
            if (command == "SUN_CREDS")
            {
                forward.Set("user", request.Get("user", ""))
                       .Set("password", request.Get("password", ""));
            }

            // 无浏览器配对：把 PIN 交给 -0 模式。
            if (command == "SUN_PIN")
                forward.Set("pin", request.Get("pin", ""));

            Message reply = AgentClient.Call(_config, session.Value, forward, 40000);
            reply.Command = command;
            string foreignWarning = ForeignSunshineWarning(session.Value);
            if (!string.IsNullOrEmpty(foreignWarning))
                reply.Set("message", (reply.Get("message") ?? "") + Environment.NewLine + foreignWarning);
            if (reply.Ok) Log.Write("串流命令 " + command + " 完成：port=" + layout.Port);
            else Log.Write("串流命令 " + command + " 失败：" + reply.Error);
            return reply;
        }

        /// <summary>
        /// 把 RustDesk 的启动/停止/查询转发给子会话里的助手——
        /// 只有助手在子会话里，才能真正在那个会话里拉起进程。
        /// </summary>
        private Message RustDeskCommand(Message request)
        {
            uint? session = ActiveSession;
            if (_link.State != 1 || !session.HasValue)
                return Message.Fail(request.Command, "还没有子会话。先执行 `cdesk up`。");

            Message reply = AgentClient.Call(_config, session.Value, new Message(request.Command), 90000);
            reply.Command = request.Command;
            if (reply.Ok) Log.Write("RustDesk 命令 " + request.Command + " 完成：" + reply.Get("state", ""));
            else Log.Write("RustDesk 命令 " + request.Command + " 失败：" + reply.Error);
            return reply;
        }
        private Message Launch(Message request)
        {
            uint? session = ActiveSession;
            if (_link.State != 1 || !session.HasValue)
                return Message.Fail("LAUNCH", "还没有子会话。先执行 `cdesk up`。");

            Message forward = new Message("LAUNCH");
            forward.Set("path", request.Get("path", ""))
                   .Set("args", request.Get("args", ""))
                   .Set("workdir", request.Get("workdir", ""));
            Message reply = AgentClient.Call(_config, session.Value, forward, 20000);
            reply.Command = "LAUNCH";
            return reply;
        }
    }
}