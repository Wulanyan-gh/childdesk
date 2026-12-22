using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CDesk
{
    /// <summary>
    /// 把进程注入到**指定会话**里运行，用该会话已登录用户的令牌。
    ///
    /// 为什么需要它：子会话只能由「交互式会话里的进程」发起。而远程维护（SSH/WinRM）
    /// 落在 session 0，既没有交互桌面，也没有控制台账户的密码——按理说寸步难行。
    /// 但只要当前进程是管理员并且能开启 SeTcbPrivilege，就能用
    /// <c>WTSQueryUserToken</c> 拿到目标会话的登录令牌，再用 <c>CreateProcessAsUser</c>
    /// 在它的桌面上起进程。这既是 Windows 服务启动用户进程的标准手法，
    /// 也让我们不必索要控制台账户的密码。
    /// </summary>
    internal static class SessionInject
    {
        private const uint TokenAdjustPrivileges = 0x20;      // TOKEN_ADJUST_PRIVILEGES
        private const uint TokenQuery = 0x08;                 // TOKEN_QUERY
        private const uint SePrivilegeEnabled = 0x2;          // SE_PRIVILEGE_ENABLED
        private const uint CreateUnicodeEnvironment = 0x400;  // CREATE_UNICODE_ENVIRONMENT
        private const int StartfUseShowWindow = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid { internal uint LowPart; internal int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            internal uint Count;
            internal Luid Luid;
            internal uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            internal int Size;
            internal string Reserved;
            internal string Desktop;
            internal string Title;
            internal int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            internal short ShowWindow, Reserved2;
            internal IntPtr Reserved2Ptr;
            internal IntPtr StdInput, StdOutput, StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            internal IntPtr Process;
            internal IntPtr Thread;
            internal uint ProcessId;
            internal uint ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool LookupPrivilegeValue(string system, string name, out Luid luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll,
            ref TokenPrivileges newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessAsUser(IntPtr token, string application, string commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint flags,
            IntPtr environment, string currentDirectory, ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint code);

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, uint sessionId,
            int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr memory);

        /// <summary>取某个会话里登录的用户名（形如 机器\\用户）；没有登录用户时返回 null。</summary>
        internal static string SessionUser(uint sessionId)
        {
            IntPtr buffer;
            int bytes;
            // WTSUserName = 5
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, 5, out buffer, out bytes)) return null;
            try
            {
                string name = Marshal.PtrToStringUni(buffer);
                if (string.IsNullOrEmpty(name)) return null;
                return Environment.MachineName + "\\" + name;
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }

        /// <summary>当前进程所在会话号。</summary>
        internal static uint CurrentSessionId()
        {
            return (uint)Process.GetCurrentProcess().SessionId;
        }

        /// <summary>控制台（交互）会话号，没有登录用户时返回 0xFFFFFFFF。</summary>
        internal static uint ConsoleSessionId()
        {
            return WTSGetActiveConsoleSessionId();
        }

        /// <summary>在当前令牌里开启 SeTcbPrivilege。管理员默认持有但未启用。</summary>
        internal static bool EnableTcbPrivilege()
        {
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
                    return false;
                Luid luid;
                if (!LookupPrivilegeValue(null, "SeTcbPrivilege", out luid)) return false;
                TokenPrivileges state = new TokenPrivileges
                {
                    Count = 1,
                    Luid = luid,
                    Attributes = SePrivilegeEnabled
                };
                SetLastError(0);   // 必须先清零：AdjustTokenPrivileges 成功时不会重置最后错误
                if (!AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero)) return false;
                // AdjustTokenPrivileges 在"权限不在令牌里"时也返回 true，只把最后错误设为 1300，
                // 所以必须显式看这个错误码，不能只看返回值。
                return Marshal.GetLastWin32Error() == 0;
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        /// <summary>
        /// 在指定会话的用户桌面上启动进程。返回进程号；失败抛异常并带上 Win32 代码。
        /// </summary>
        internal static uint Run(uint sessionId, string executable, string arguments, string workingDirectory)
        {
            if (!EnableTcbPrivilege())
                throw new InvalidOperationException(
                    "无法启用 SeTcbPrivilege（需要管理员，且该权限要授予 Administrators）。"
                    + "先运行 `cdesk doctor --fix` 补回，再重开一个终端。");

            IntPtr userToken;
            if (!WTSQueryUserToken(sessionId, out userToken))
            {
                int error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error,
                    "取不到会话 " + sessionId + " 的登录令牌（Win32 " + error + "）");
            }

            try
            {
                StartupInfo info = new StartupInfo();
                info.Size = Marshal.SizeOf(typeof(StartupInfo));
                info.Desktop = "winsta0\\default";   // 必须是用户桌面，否则窗口不可见
                info.Flags = StartfUseShowWindow;
                info.ShowWindow = 1;

                string commandLine = "\"" + executable + "\"";
                if (!string.IsNullOrEmpty(arguments)) commandLine += " " + arguments;

                ProcessInformation process;
                if (!CreateProcessAsUser(userToken, executable, commandLine,
                        IntPtr.Zero, IntPtr.Zero, false, CreateUnicodeEnvironment,
                        IntPtr.Zero, workingDirectory, ref info, out process))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "在会话 " + sessionId + " 里创建进程失败");

                CloseHandle(process.Thread);
                CloseHandle(process.Process);
                Log.Write("已在会话 " + sessionId + " 注入启动：" + executable + " " + arguments);
                return process.ProcessId;
            }
            finally
            {
                CloseHandle(userToken);
            }
        }
    }
}