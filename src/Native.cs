using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace CDesk
{
    /// <summary>一个 Windows 会话的基本信息（来自 WTSEnumerateSessions）。</summary>
    internal sealed class SessionInfo
    {
        internal uint Id;
        internal string Station;
        internal string User;
        internal int State;
        public override string ToString()
        {
            return Id + " " + Station + " " + User + " state=" + State;
        }
    }

    /// <summary>
    /// 所有 Win32 调用集中在这里。桌面分身的核心是 wtsapi32 的 Child Session 三件套：
    /// WTSEnableChildSessions 打开能力，WTSGetChildSessionId 读取会话号，WTSLogoffSession 注销。
    /// 这三个函数是 Windows 10 1803 起才有的导出，更早的系统调用会抛 EntryPointNotFoundException。
    /// </summary>
    internal static class Native
    {
        /// <summary>告诉系统"这个进程还需要干活"，避免空闲休眠把串流掐掉。</summary>
        internal const uint EsContinuous = 0x80000000;
        internal const uint EsSystemRequired = 0x00000001;
        internal const uint EsDisplayRequired = 0x00000002;

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint SetThreadExecutionState(uint flags);

        internal const int WTSActive = 0;
        internal const int WTSDisconnected = 4;
        internal const int WTSListen = 6;
        internal const uint NoSession = 0xFFFFFFFF;
        internal const int ErrorNotFound = 1168;
        internal const int ErrorCancelled = 1223;
        internal const int ErrorLogonFailure = 1326;

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool enable);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSIsChildSessionsEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSGetChildSessionId(out uint sessionId);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSLogoffSession(IntPtr server, uint sessionId, [MarshalAs(UnmanagedType.Bool)] bool wait);

        // 这几个导出必须走 Unicode 版本（W 后缀）：不指定 CharSet 时会绑定 ANSI 版，
        // 返回的站名和用户名是单字节串，按 LPWStr 解出来就是乱码。
        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);

        [DllImport("kernel32.dll")]
        internal static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint length);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);

        [DllImport("user32.dll")]
        internal static extern void DisableProcessWindowsGhosting();

        // ---- 令牌与权限查询（诊断用：判断服务进程是否真的拿到了某项权限）----

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, int length, out int needed);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool LookupPrivilegeName(string system, ref long luid, StringBuilder name, ref int size);

        /// <summary>以最小必要权限打开进程（PROCESS_QUERY_LIMITED_INFORMATION）。</summary>
        internal static IntPtr OpenProcessForQuery(uint processId)
        {
            return OpenProcess(0x1000, false, processId);
        }

        /// <summary>是否以管理员身份运行。启用子会话、写 HKLM、改防火墙都需要它。</summary>
        internal static bool IsElevated
        {
            get
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
        }

        internal static string CurrentUserSid
        {
            get
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    return identity.User.Value;
                }
            }
        }

        internal static int CurrentSessionId
        {
            get
            {
                using (Process process = Process.GetCurrentProcess())
                {
                    return process.SessionId;
                }
            }
        }

        /// <summary>把 "机器\用户" 或 "用户" 翻译成账户 SID；失败返回 null。</summary>
        internal static string AccountSid(string account)
        {
            try
            {
                string name = account;
                int sep = name.LastIndexOf('\\');
                if (sep >= 0) name = name.Substring(sep + 1);
                NTAccount nt = new NTAccount(Environment.MachineName, name);
                return ((SecurityIdentifier)nt.Translate(typeof(SecurityIdentifier))).Value;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>读取指定进程的完整映像路径；被拒绝或已退出时返回 null。</summary>
        internal static string ProcessPath(uint processId)
        {
            IntPtr handle = OpenProcess(0x1000 /*QUERY_LIMITED_INFORMATION*/, false, processId);
            if (handle == IntPtr.Zero) return null;
            try
            {
                StringBuilder path = new StringBuilder(32768);
                uint size = (uint)path.Capacity;
                if (!QueryFullProcessImageName(handle, 0, path, ref size)) return null;
                return path.ToString();
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        internal static bool ChildSessionsEnabled()
        {
            bool enabled;
            if (!WTSIsChildSessionsEnabled(out enabled)) return false;
            return enabled;
        }

        internal static bool EnableChildSessions()
        {
            return WTSEnableChildSessions(true);
        }

        /// <summary>
        /// 确保 TermService 在运行。它的启动类型是「手动」，重启后默认是停止状态，
        /// 不拉起它就没有监听器，也就谈不上子会话。
        /// </summary>
        internal static bool EnsureTermServiceRunning(out string detail)
        {
            try
            {
                using (System.ServiceProcess.ServiceController service =
                       new System.ServiceProcess.ServiceController("TermService"))
                {
                    if (service.Status != System.ServiceProcess.ServiceControllerStatus.Running)
                    {
                        Log.Write("TermService 当前为 " + service.Status + "，正在启动");
                        service.Start();
                        service.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                    }
                    detail = "运行中";
                    return true;
                }
            }
            catch (Exception ex)
            {
                detail = ChildLink.Flatten(ex);
                Log.Write("启动 TermService 失败：" + detail);
                return false;
            }
        }

        /// <summary>终端服务实际使用的 RDP 端口（注册表 PortNumber，缺省 3389）。</summary>
        /// <summary>
        /// 真实的系统 build 号（读注册表）。
        ///
        /// 不能用 <c>Environment.OSVersion</c>：exe 没有清单声明"支持 Windows 10/11"时，
        /// 它一律返回 6.2.9200，于是 Win11 会被当成 Win8。捕获后端要靠它区分。
        /// </summary>
        internal static int OsBuild()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                           @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    object value = key == null ? null : key.GetValue("CurrentBuildNumber");
                    int build;
                    if (value != null && int.TryParse(value.ToString(), out build)) return build;
                }
            }
            catch (Exception)
            {
                // 读不到就退回下面的估值。
            }
            return Environment.OSVersion.Version.Build;
        }
        internal static int RdpPort
        {
            get
            {
                try
                {
                    using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                               @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp"))
                    {
                        object value = key == null ? null : key.GetValue("PortNumber");
                        if (value is int && (int)value > 0 && (int)value <= 65535) return (int)value;
                    }
                }
                catch (Exception)
                {
                    // 读不到就按默认端口处理。
                }
                return 3389;
            }
        }

        /// <summary>
        /// RDP 监听器是否真的起来了。
        ///
        /// 这个检查很关键：TermService 显示「正在运行」并不代表监听器建成了。
        /// 监听器创建失败时（典型报错 0x80070005），服务仍是 Running，
        /// 但端口没有监听、会话表里也没有 Listen 站点；客户端连上去只会得到
        /// RDP 控件的通用「出现了内部错误」，从客户端完全看不出真实原因。
        /// </summary>
        internal static bool RdpListenerReady(out string detail)
        {
            int port = RdpPort;
            bool listening;
            try
            {
                listening = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                    .GetActiveTcpListeners().Any(e => e.Port == port);
            }
            catch (Exception)
            {
                listening = false;
            }

            bool listenStation = false;
            try
            {
                foreach (SessionInfo session in Sessions())
                    if (session.State == WTSListen) listenStation = true;
            }
            catch (Exception)
            {
                // 会话表读不到就只按端口判断。
            }

            if (listening && listenStation)
            {
                detail = "端口 " + port + " 已监听，会话表里有 Listen 站点";
                return true;
            }
            if (listening)
            {
                detail = "端口 " + port + " 在监听，但会话表里没有 Listen 站点（可能是别的程序占用了该端口）";
                return false;
            }
            detail = "端口 " + port + " 没有监听" + (listenStation ? "，但会话表里却有 Listen 站点（状态不一致）" : "，会话表里也没有 Listen 站点");
            return false;
        }

        /// <summary>
        /// RDP-Tcp 的 Security 安全描述符是否还在。
        /// 这个值被删掉后，终端服务无法为监听器建立访问控制，事件日志里就是
        /// 「远程桌面服务启动失败，状态代码 0x80070005」，而服务本身仍显示运行中。
        /// </summary>
        internal static bool RdpTcpSecurityPresent(out string detail)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                           @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp"))
                {
                    if (key == null)
                    {
                        detail = "打不开 RDP-Tcp 注册表项";
                        return false;
                    }
                    byte[] value = key.GetValue("Security") as byte[];
                    if (value == null)
                    {
                        detail = "Security 值不存在";
                        return false;
                    }
                    if (value.Length == 0)
                    {
                        detail = "Security 值为空";
                        return false;
                    }
                    detail = "Security 值存在（" + value.Length + " 字节）";
                    return true;
                }
            }
            catch (Exception ex)
            {
                detail = "读取失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>当前会话的子会话号；没有子会话时返回 null。</summary>
        internal static uint? ChildSessionId()
        {
            uint sessionId;
            if (!WTSGetChildSessionId(out sessionId) || sessionId == NoSession || sessionId == 0) return null;
            return sessionId;
        }

        internal static void LogoffChildSession(uint sessionId)
        {
            if (!WTSLogoffSession(IntPtr.Zero, sessionId, false))
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, "无法注销子会话 " + sessionId + "（Win32 " + error + "）");
            }
        }

        /// <summary>
        /// 校验账户密码，避免把打错的密码存起来。只把明确的「用户名或密码错误」当成拒绝，
        /// 其它错误（账户被锁定、需要改密码等）留给真正的 RDP 登录去报告。
        /// </summary>
        internal static bool PasswordRejected(string user, string password)
        {
            IntPtr token;
            if (LogonUser(user, Environment.MachineName, password, 3 /*LOGON32_LOGON_NETWORK*/, 0, out token))
            {
                CloseHandle(token);
                return false;
            }
            return Marshal.GetLastWin32Error() == ErrorLogonFailure;
        }

        /// <summary>枚举本机所有会话，用于诊断与 RustDesk 会话判断。</summary>
        internal static List<SessionInfo> Sessions()
        {
            List<SessionInfo> result = new List<SessionInfo>();
            IntPtr buffer;
            int count;
            if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out buffer, out count)) return result;
            try
            {
                int size = Marshal.SizeOf(typeof(WTS_SESSION_INFO));
                for (int i = 0; i < count; i++)
                {
                    IntPtr current = new IntPtr(buffer.ToInt64() + i * size);
                    WTS_SESSION_INFO info =
                        (WTS_SESSION_INFO)Marshal.PtrToStructure(current, typeof(WTS_SESSION_INFO));
                    result.Add(new SessionInfo
                    {
                        Id = (uint)info.SessionID,
                        Station = info.pWinStationName,
                        User = QueryString(info.SessionID, 5 /*WTSUserName*/),
                        State = info.State
                    });
                }
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
            return result;
        }

        private static string QueryString(int sessionId, int infoClass)
        {
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, (uint)sessionId, infoClass, out buffer, out bytes)) return "";
            try
            {
                return buffer == IntPtr.Zero ? "" : Marshal.PtrToStringUni(buffer);
            }
            finally
            {
                if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WTS_SESSION_INFO
        {
            internal int SessionID;
            [MarshalAs(UnmanagedType.LPWStr)]
            internal string pWinStationName;
            internal int State;
        }

        // 供"静默启动"（自启动任务）用：把当前进程的控制台窗口藏起来。
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        internal static void HideConsole()
        {
            try
            {
                IntPtr handle = GetConsoleWindow();
                if (handle != IntPtr.Zero) ShowWindow(handle, 0);
            }
            catch (Exception) { }
        }
    }
}