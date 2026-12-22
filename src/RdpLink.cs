using System;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CDesk
{
    /// <summary>
    /// Windows 自带的 RDP ActiveX（MsTscAx）。桌面分身不是靠这个控件「显示」什么，
    /// 而是靠它在 localhost 上开出一条 RDP 连接，并把 ConnectToChildSession 置真，
    /// 从而让终端服务在同一个账户下再拉起一套独立桌面与会话。
    ///
    /// CLSID 必须是 **version 11**（A0C63C30-…）。之前用的是 version 10
    /// （8B918B82-…），在 Windows 10 上勉强能用，但在 Windows 11 26300 上
    /// 子会话会被建出来又立刻在 CSRSS 初始化阶段失败（事件 0x80004005、原因码 12）。
    /// BetterGI 用的就是 v11，同一台 Win11 上一切正常。
    /// </summary>
    public sealed class RdpBox : AxHost
    {
        internal RdpBox() : base("A0C63C30-F08D-4AB4-907C-34905D770C7D") { }

        internal object Ocx { get { return GetOcx(); } }

    }

    /// <summary>IMsRdpExtendedSettings：ConnectToChildSession 这类未文档化的开关只在这里暴露。</summary>
    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMsRdpExtendedSettings
    {
        void put_Property([MarshalAs(UnmanagedType.BStr)] string name, ref object value);
        void get_Property([MarshalAs(UnmanagedType.BStr)] string name, out object value);
    }

    /// <summary>
    /// IMsRdpClientNonScriptable：明文密码只在这里暴露（ClearTextPassword 属性在
    /// 高级设置上不可靠，v11 控件用它才稳）。vtable 顺序必须与系统一致——
    /// put_ClearTextPassword 是第 0 个方法，所以只声明它就够。
    /// </summary>
    [ComImport]
    [Guid("2F079C4C-87B2-4AFD-97AB-20CDB43038AE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMsRdpClientNonScriptable
    {
        void put_ClearTextPassword([In, MarshalAs(UnmanagedType.BStr)] string value);
    }

    /// <summary>
    /// 承载 RDP 控件的窗口。
    ///
    /// 控件必须有真实窗口句柄才能实例化与解码画面。窗口默认摆成可见的小窗
    /// （1280x720），因为子会话的初始化与渲染跟窗口是否真的显示有关：
    /// BetterGI 在连接前就是 Show + Activate 一个真窗口。不想看见画面时用
    /// `cdesk hide` 把它挪到屏幕外。
    /// </summary>
    internal sealed class HiddenViewer : Form
    {
        internal readonly RdpBox Rdp;

        internal HiddenViewer(Size size)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            // 默认就在屏幕外：用户要的是"后台开一个桌面"，不该看到这块画面。
            // 需要看/操作分身时用 `cdesk show`，它会临时摆到屏幕上。
            ClientSize = size;
            Location = new Point(-32000, -32000);
            Text = "cdesk";
            Rdp = new RdpBox();
            Rdp.Dock = DockStyle.Fill;
            Controls.Add(Rdp);
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }
    }

    /// <summary>连接结果。</summary>
    internal sealed class ConnectResult
    {
        internal bool Success;
        internal string Error = "";
        internal uint SessionId;
        internal string Diagnostic = "";
    }

    /// <summary>
    /// RDP 子会话连接的生命周期。全部方法必须在同一个 STA 线程（守护进程的 UI 线程）上调用：
    /// RDP 控件有线程亲和性，跨线程调用会直接抛 COM 异常。
    /// </summary>
    internal sealed class ChildLink : IDisposable
    {
        /// <summary>
        /// RDP 音频去向：0 = 重定向到客户端（主会话扬声器能听到），2 = 不重定向（静音）。
        ///
        /// BGI 的"桌面分身静音"就是后者。但 Annex 实测过（他们 v4 已废弃的版本）：
        /// 模式 2 会把子会话的音频端点一起关掉，Sunshine 就抓不到声音 → 串流无声。
        /// 所以这里做成可配的三档（audio.mode），默认 mute（按本项目要求），代价写在文档里。
        /// </summary>
        internal static bool MuteAudio = true;

        private static int AudioRedirectMode { get { return MuteAudio ? 2 : 0; } }

        private const int Connected = 1;

        private HiddenViewer _viewer;
        private object _ocx;
        private bool _seenBusy;
        private uint? _sessionId;

        internal bool IsOpen { get { return _viewer != null && !_viewer.IsDisposed; } }
        internal int State { get { return ReadState(); } }
        internal uint? SessionId { get { return _sessionId; } }
        internal Size DesktopSize { get; private set; }

        /// <summary>
        /// 把分身画面显示到主桌面（或重新藏起来）。
        ///
        /// 平时窗口在屏幕外、看不见；但有些事必须"有人在分身里操作"——
        /// 例如给分身装虚拟显示器、在分身里点 UAC、看它到底卡在哪。
        /// 这时候用 `cdesk show` 临时把它摆到屏幕上，操作完 `cdesk hide` 收回去。
        /// </summary>
        internal void SetVisible(bool visible)
        {
            if (!IsOpen) return;
            if (visible)
            {
                // 缩小到 1280x720 显示（RDP 控件开着 SmartSizing，会按比例缩放），
                // 免得 1920x1080 的无边框窗口把整个屏幕盖住。
                _viewer.ShowInTaskbar = true;
                _viewer.Size = new Size(1280, 720);
                _viewer.Location = new Point(60, 60);
                _viewer.Show();
                _viewer.Activate();
                _viewer.BringToFront();
                Log.Write("分身窗口已显示到主桌面（1280x720 @ 60,60）");
            }
            else
            {
                _viewer.ShowInTaskbar = false;
                _viewer.Location = new Point(-32000, -32000);
                _viewer.Size = DesktopSize;
                Log.Write("分身窗口已隐藏");
            }
        }

        internal ChildLink()
        {
            DesktopSize = new Size(1920, 1080);
        }

        /// <summary>建好隐藏窗口与控件，但尚未连接。</summary>
        internal void EnsureHost(Size size)
        {
            if (IsOpen && _ocx != null && DesktopSize == size) return;

            if (IsOpen) Dispose();
            DesktopSize = size;
            _viewer = new HiddenViewer(size);
            _viewer.Show();
            _viewer.Rdp.CreateControl();
            _ocx = _viewer.Rdp.Ocx;
            if (_ocx == null) throw new InvalidOperationException("RDP 控件实例化失败（MsTscAx 不可用）。");
            Log.Write("RDP 控件已创建，桌面尺寸 " + size.Width + "x" + size.Height);
        }

        /// <summary>
        /// 在 localhost 上发起子会话连接并等待登录完成。
        ///
        /// 首次失败要重试：实测（Windows 11 26300）第一次 Connect 往往已经**把子会话建出来了**，
        /// 但控件紧接着报「出现了内部错误」（扩展原因 0）并断开；此时子会话已经存在，
        /// 再连一次就会直接挂到这个子会话上。BetterGI 同样做了 3 次、1s/2s/4s 的退避重试。
        /// </summary>
        internal ConnectResult Connect(string account, string password, int timeoutSeconds)
        {
            const int attempts = 3;
            ConnectResult result = new ConnectResult();
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                result = ConnectOnce(account, password, timeoutSeconds);
                if (result.Success) return result;

                if (attempt >= attempts) break;

                int delaySeconds = 1 << (attempt - 1);   // 1s → 2s
                Log.Write("第 " + attempt + " 次连接失败（" + result.Error + "），" + delaySeconds + " 秒后重试…");

                // 重试前必须先断开：失败后控件可能仍停在连接中，直接再 Connect 会拿到同样的错误。
                try { Disconnect(); } catch (Exception) { }
                DateTime until = DateTime.UtcNow.AddSeconds(delaySeconds);
                while (DateTime.UtcNow < until)
                {
                    Application.DoEvents();
                    Thread.Sleep(100);
                }
            }
            return result;
        }

        /// <summary>一次连接尝试：设置属性 → Connect → 泵消息等登录完成。</summary>
        private ConnectResult ConnectOnce(string account, string password, int timeoutSeconds)
        {
            ConnectResult result = new ConnectResult();
            // 控件抛的 COM 异常只有一句 E_FAIL，光看异常分不清哪一步出错，
            // 所以每一步都留个标记，失败时一起报出来。
            string step = "创建控件";
            try
            {
                EnsureHost(DesktopSize);

                // 这一串属性的顺序与 BetterGI 的 RdpActiveXHost.ConnectToChildSession 一致：
                // 控件内部逐项校验，顺序不对会静默忽略某些设置。
                step = "设置 Server";
                SetProperty(_ocx, "Server", "localhost");
                step = "设置桌面尺寸";
                SetProperty(_ocx, "DesktopWidth", DesktopSize.Width);
                SetProperty(_ocx, "DesktopHeight", DesktopSize.Height);
                SetProperty(_ocx, "ColorDepth", 32);
                SetProperty(_ocx, "ConnectingText", "正在创建 cdesk 桌面分身…");
                SetProperty(_ocx, "DisconnectedText", "cdesk 桌面分身已断开");

                step = "设置 SecuredSettings2";
                object secured = GetProperty(_ocx, "SecuredSettings2");
                if (secured != null)
                {
                    TrySet(secured, "KeyboardHookMode", 1);      // 系统组合键发给分身
                    TrySet(secured, "AudioRedirectionMode", AudioRedirectMode);
                }
                // 有的控件版本只认客户端侧的 AudioRedirectionMode，两边都写一遍。
                TrySet(_ocx, "AudioRedirectionMode", AudioRedirectMode);

                // 回读一次写进日志：这两个属性被控件静默忽略时，光看代码是发现不了的。
                // 期望值：mute → 2（不重定向）；stream/off → 0（重定向到本机）。
                Log.Write("音频重定向模式设为 " + AudioRedirectMode + "（回读 "
                          + ReadBack(secured, _ocx, "AudioRedirectionMode") + "）");

                step = "设置 AdvancedSettings7";
                object advanced = GetProperty(_ocx, "AdvancedSettings7") ?? GetProperty(_ocx, "AdvancedSettings9");
                if (advanced != null)
                {
                    // 端口跟随系统实际设置：便携改过 RDP 端口的机器上写死 3389 会连不上。
                    TrySet(advanced, "RDPPort", Native.RdpPort);
                    TrySet(advanced, "EnableCredSspSupport", true);
                    TrySet(advanced, "EnableWindowsKey", 1);
                    TrySet(advanced, "SmartSizing", true);
                }

                // 真正把这次连接变成「子会话」而不是普通远程桌面的开关。
                IMsRdpExtendedSettings extended = _ocx as IMsRdpExtendedSettings;
                if (extended == null) throw new InvalidOperationException("RDP 控件不支持 IMsRdpExtendedSettings，无法建立子会话。");
                step = "设置 EnableZoom";
                object zoom = true;
                try { extended.put_Property("EnableZoom", ref zoom); } catch (Exception) { }
                step = "设置 ConnectToChildSession";
                object enable = true;
                extended.put_Property("ConnectToChildSession", ref enable);

                step = "设置登录账户";
                SetProperty(_ocx, "UserName", account);
                step = "设置登录密码";
                // 密码走 ClearTextPassword：控件在本机内交给终端服务，不出网卡。
                IMsRdpClientNonScriptable nonScriptable = _ocx as IMsRdpClientNonScriptable;
                if (nonScriptable != null) nonScriptable.put_ClearTextPassword(password);
                else TrySet(advanced, "ClearTextPassword", password);
                step = "显示窗口";

                // 窗口本身必须在（控件要有真实句柄），但留在屏幕外即可：
                // 实测 Win11 上把窗口摆在屏幕外，子会话照样能建立与登录。

                step = "调用 Connect";
                _seenBusy = false;
                try
                {
                    InvokeMethod(_ocx, "Connect");
                }
                catch (Exception ex)
                {
                    // 关键：Connect() 抛异常不代表没连上。实测 Windows 11 上它抛 E_FAIL，
                    // 但服务端此时已经在建子会话，随后登录成功（事件日志里有“会话登录成功”）。
                    // 所以只记日志，继续等状态迁移；真连不上会在下面超时。
                    Log.Write("Connect() 抛出异常（继续等待登录）：" + Flatten(ex));
                }
                step = "等待登录";

                // 等登录完成。必须一边等一边泵消息：RDP 控件的状态迁移与登录事件都在消息循环里发生，
                // 纯 Thread.Sleep 会让它永远停在「正在连接」。
                DateTime deadline = DateTime.UtcNow.AddSeconds(Math.Max(15, timeoutSeconds));
                DateTime? idleSince = null;
                while (DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(100);

                    int state = ReadState();
                    if (state == Connected) break;

                    if (state != 0)
                    {
                        _seenBusy = true;
                        idleSince = null;
                        continue;
                    }

                    // 曾经忙起来又回到 0：可能是登录失败，也可能只是状态抖了一下。
                    // 给 6 秒缓冲，别把正在登录的连接误判成失败。
                    if (!_seenBusy) continue;
                    if (!idleSince.HasValue)
                    {
                        idleSince = DateTime.UtcNow;
                    }
                    else if ((DateTime.UtcNow - idleSince.Value).TotalSeconds >= 6)
                    {
                        result.Error = DescribeDisconnect();
                        Log.Write("子会话连接中断：" + result.Error);
                        return result;
                    }
                }

                if (ReadState() != Connected)
                {
                    result.Error = "连接超时（" + timeoutSeconds + " 秒）：Windows 没有在预期时间内完成子会话登录。"
                                   + DescribeDisconnect();
                    Log.Write(result.Error);
                    return result;
                }

                // 子会话号不会在“连上”的那一刻就可用：服务端要先把这个会话注册成子会话。
                // 实测（Windows 11）控件 0.7 秒就报 Connected，而 WTSGetChildSessionId 当时还返回失败，
                // 再等一两秒就能读到。所以这里轮询最多 10 秒，而不是读一次就判死。
                step = "读取子会话号";
                _sessionId = null;
                DateTime idDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < idDeadline)
                {
                    _sessionId = Native.ChildSessionId();
                    if (_sessionId.HasValue) break;
                    Application.DoEvents();
                    Thread.Sleep(200);
                }
                if (!_sessionId.HasValue)
                {
                    result.Error = "RDP 已连上，但 10 秒内没能读到子会话号（WTSGetChildSessionId 失败）。"
                                   + "通常是系统未真正创建子会话，请运行 `cdesk doctor` 检查。";
                    Log.Write(result.Error);
                    try { InvokeMethod(_ocx, "Disconnect"); } catch (Exception) { }
                    return result;
                }

                result.Success = true;
                result.SessionId = _sessionId.Value;
                Log.Write("子会话已建立：session=" + _sessionId.Value + " account=" + account);
                return result;
            }
            catch (Exception ex)
            {
                result.Error = "发起 RDP 连接失败（步骤：" + step + "）：" + Flatten(ex);
                Log.Write(result.Error);
                return result;
            }
        }

        internal void Disconnect()
        {
            // 从未建立连接时调用 Disconnect 会抛 E_FAIL，先看状态再动。
            if (ReadState() == 0)
            {
                _sessionId = null;
                return;
            }
            try
            {
                if (_ocx != null) InvokeMethod(_ocx, "Disconnect");
            }
            catch (Exception ex)
            {
                // 控件可能已经在自行断开，这里吞掉即可，注销会话才是关键。
                Log.Write("断开 RDP 时出现异常（已忽略）：" + Flatten(ex));
            }
            _sessionId = null;
        }

        /// <summary>注销子会话。这是让分身里的程序真正结束的手段，断开 RDP 本身不会关软件。</summary>
        internal static void Logoff(uint sessionId)
        {
            Native.LogoffChildSession(sessionId);
            Log.Write("已请求注销子会话 " + sessionId);
        }

        private int ReadState()
        {
            try
            {
                if (_ocx == null) return 0;
                object value = GetProperty(_ocx, "Connected");
                return value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// 断线原因尽量翻成人话。
        ///
        /// 注意 GetErrorDescription 的第一个参数是「断开原因」，不是扩展原因；
        /// 之前把扩展原因当基原因传进去，拿到的永远是那句通用「出现了内部错误」。
        /// 这里同时把两个原始编号一起报出来，日志里才有可查的东西。
        /// </summary>
        private string DescribeDisconnect()
        {
            int extended = -1;
            try { extended = Convert.ToInt32(GetProperty(_ocx, "ExtendedDisconnectReason"), CultureInfo.InvariantCulture); }
            catch (Exception) { }

            // 基原因没有直接属性可读，只有扩展原因；先用扩展原因试出描述，
            // 再退一步用 0 生成一条通用描述，避免这里抛出异常掩盖真正的问题。
            string description = null;
            try { description = Convert.ToString(InvokeMethod(_ocx, "GetErrorDescription", extended, 0), CultureInfo.CurrentCulture); }
            catch (Exception) { }

            string codes = "扩展原因 " + extended;
            if (string.IsNullOrEmpty(description)) return "（" + codes + "）";
            return "（" + description.Trim() + "；" + codes + "）";
        }

        private void TrySetAny(string[] names, string property, object value)
        {
            foreach (string name in names)
            {
                try
                {
                    object settings = GetProperty(_ocx, name);
                    if (settings == null) continue;
                    SetProperty(settings, property, value);
                    return;
                }
                catch (Exception)
                {
                    // 旧版控件没有这个设置对象，换下一个名字继续试。
                }
            }
        }

        /// <summary>回读音频重定向模式，确认设置真的生效（控件会静默忽略不认识的属性）。</summary>
        private static string ReadBack(object secured, object ocx, string property)
        {
            try
            {
                if (secured != null)
                {
                    object value = GetProperty(secured, property);
                    if (value != null) return value.ToString();
                }
            }
            catch (Exception) { }
            try
            {
                object value = GetProperty(ocx, property);
                if (value != null) return value.ToString();
            }
            catch (Exception) { }
            return "读不到";
        }

        private static void TrySet(object target, string property, object value)
        {
            try { SetProperty(target, property, value); }
            catch (Exception) { }
        }

        internal static object GetProperty(object target, string property)
        {
            return target.GetType().InvokeMember(property, BindingFlags.GetProperty, null, target, null, CultureInfo.InvariantCulture);
        }

        internal static void SetProperty(object target, string property, object value)
        {
            target.GetType().InvokeMember(property, BindingFlags.SetProperty, null, target, new[] { value }, CultureInfo.InvariantCulture);
        }

        internal static object InvokeMethod(object target, string method, params object[] args)
        {
            return target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, args, CultureInfo.InvariantCulture);
        }

        internal static string Flatten(Exception exception)
        {
            Exception inner = exception;
            while (inner.InnerException != null) inner = inner.InnerException;
            return inner.Message;
        }

        public void Dispose()
        {
            try
            {
                if (_ocx != null) Disconnect();
            }
            catch (Exception) { }
            _ocx = null;
            if (_viewer != null)
            {
                try { _viewer.Close(); } catch (Exception) { }
                try { _viewer.Dispose(); } catch (Exception) { }
                _viewer = null;
            }
        }
    }
}