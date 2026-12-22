using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace CDesk
{
    /// <summary>
    /// 本地安全策略里的"用户权限分配"检查与修补。
    ///
    /// 目前只关心一项：<c>SeTcbPrivilege</c>（以操作系统权限行事）。
    /// 终端服务创建 RDP 监听器（WinStation 对象）需要它；原版 Windows 默认把它授予
    /// Administrators、LOCAL SERVICE、NETWORK SERVICE。一些"安全加固"教程会把它清空，
    /// 后果就是：TermService 正常运行、端口不监听、事件日志刷
    /// 「远程桌面服务启动失败，状态代码 0x80070005」，而客户端只看到一句内部错误。
    ///
    /// 注意：改策略只对**新创建**的令牌生效。承载 TermService 的 svchost 往往是开机时
    /// 就存在的，必须重启电脑（或重启那个 svchost）才会带上新权限。
    /// </summary>
    internal static class Privileges
    {
        private const string TcbAccountSids = "*S-1-5-32-544,*S-1-5-19,*S-1-5-20";

        /// <summary>读取当前的 SeTcbPrivilege 授权列表；读不到返回 null。</summary>
        internal static string ReadSeTcb()
        {
            string export = Path.Combine(Path.GetTempPath(), "cdesk-secpol-" + Guid.NewGuid().ToString("N") + ".inf");
            try
            {
                string output;
                if (Setup.RunTool("secedit.exe", "/export /cfg \"" + export + "\" /areas USER_RIGHTS", out output) != 0)
                    return null;
                if (!File.Exists(export)) return null;
                foreach (string line in File.ReadAllLines(export, Encoding.Unicode))
                {
                    string trimmed = line.Trim();
                    if (!trimmed.StartsWith("SeTcbPrivilege", StringComparison.OrdinalIgnoreCase)) continue;
                    int sep = trimmed.IndexOf('=');
                    if (sep < 0) return "";
                    return trimmed.Substring(sep + 1).Trim();
                }
                return "";
            }
            catch (Exception ex)
            {
                Log.Write("读取 SeTcbPrivilege 失败：" + ex.Message);
                return null;
            }
            finally
            {
                try { File.Delete(export); } catch (Exception) { }
            }
        }

        /// <summary>当前授权是否包含 NETWORK SERVICE(S-1-5-20)。</summary>
        internal static bool SeTcbIncludesNetworkService(string current)
        {
            if (string.IsNullOrEmpty(current)) return false;
            return current.IndexOf("S-1-5-20", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>把 SeTcbPrivilege 补回默认的三个主体（Administrators/LOCAL SERVICE/NETWORK SERVICE）。</summary>
        internal static bool RestoreSeTcb(out string before, out string after)
        {
            before = ReadSeTcb();
            after = before;
            if (!Native.IsElevated)
            {
                Log.Write("未提权，无法修改 SeTcbPrivilege");
                return false;
            }

            string inf = Path.Combine(Path.GetTempPath(), "cdesk-settcb-" + Guid.NewGuid().ToString("N") + ".inf");
            string db = Path.Combine(Path.GetTempPath(), "cdesk-secedit-" + Guid.NewGuid().ToString("N") + ".sdb");
            try
            {
                StringBuilder text = new StringBuilder();
                text.AppendLine("[Unicode]");
                text.AppendLine("Unicode=yes");
                text.AppendLine("[Version]");
                text.AppendLine("signature=\"$CHICAGO$\"");
                text.AppendLine("Revision=1");
                text.AppendLine("[Privilege Rights]");
                text.AppendLine("SeTcbPrivilege = " + TcbAccountSids);
                File.WriteAllText(inf, text.ToString(), new UnicodeEncoding(false, true));

                string output;
                int code = Setup.RunTool("secedit.exe",
                    "/configure /db \"" + db + "\" /cfg \"" + inf + "\" /areas USER_RIGHTS", out output);
                after = ReadSeTcb();
                Log.Write("恢复 SeTcbPrivilege：exit=" + code + "，现在=" + (after ?? "读取失败"));
                return code == 0 && SeTcbIncludesNetworkService(after);
            }
            catch (Exception ex)
            {
                Log.Write("恢复 SeTcbPrivilege 失败：" + ex.Message);
                return false;
            }
            finally
            {
                try { File.Delete(inf); } catch (Exception) { }
                try { File.Delete(db); } catch (Exception) { }
            }
        }

        /// <summary>取服务进程 PID（sc queryex 的输出里带 PID）。</summary>
        internal static bool TryGetServiceProcessId(string serviceName, out int processId)
        {
            processId = 0;
            try
            {
                string output;
                Setup.RunTool("sc.exe", "queryex " + serviceName, out output);
                System.Text.RegularExpressions.Match match =
                    System.Text.RegularExpressions.Regex.Match(output ?? "", @"PID\s*:\s*(\d+)");
                return match.Success && int.TryParse(match.Groups[1].Value, out processId) && processId > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 读取指定进程令牌里是否含有某项权限。用于判断"策略已改但进程还没重新登录"。
        /// 需要管理员（对服务进程查询令牌）。
        /// </summary>
        internal static bool ProcessHasPrivilege(int processId, string privilegeName)
        {
            IntPtr process = Native.OpenProcessForQuery((uint)processId);
            if (process == IntPtr.Zero) return false;
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!Native.OpenProcessToken(process, 0x0008 /*TOKEN_QUERY*/, out token)) return false;

                int needed;
                Native.GetTokenInformation(token, 3 /*TokenPrivileges*/, IntPtr.Zero, 0, out needed);
                if (needed <= 0) return false;
                IntPtr buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(needed);
                try
                {
                    if (!Native.GetTokenInformation(token, 3, buffer, needed, out needed)) return false;
                    int count = System.Runtime.InteropServices.Marshal.ReadInt32(buffer, 0);
                    int itemSize = 12; // LUID(8) + DWORD attributes
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr item = new IntPtr(buffer.ToInt64() + 4 + i * itemSize);
                        long luid = System.Runtime.InteropServices.Marshal.ReadInt64(item);
                        StringBuilder name = new StringBuilder(256);
                        int size = 256;
                        if (Native.LookupPrivilegeName(null, ref luid, name, ref size)
                            && string.Equals(name.ToString(), privilegeName, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    return false;
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                if (token != IntPtr.Zero) Native.CloseHandle(token);
                Native.CloseHandle(process);
            }
        }
    }
}