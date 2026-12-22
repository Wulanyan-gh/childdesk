using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;

namespace CDesk
{
    /// <summary>一条体检结论。</summary>
    internal sealed class CheckResult
    {
        internal string Title = "";
        internal bool Ok;
        internal bool Blocking;
        internal string Detail = "";
        internal string Hint = "";
    }

    /// <summary>
    /// 只读环境体检。桌面分身失败时终端服务只会给出「发生内部错误」这类无信息量的话，
    /// 所以把真正可能卡住的系统项一条条查出来。
    ///
    /// 这里刻意不改任何系统设置——修复动作集中在 install 里，便于"先看一眼再决定"。
    /// </summary>
    internal static class Doctor
    {
        private const string TerminalServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
        private const string TerminalServerPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
        private const string TermServiceKey = @"SYSTEM\CurrentControlSet\Services\TermService";
        private const string TermServiceParametersKey = @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
        private const string TerminalServerClientKey = @"Software\Microsoft\Terminal Server Client";

        internal static List<CheckResult> Run(Config config, out bool blockingFailure)
        {
            List<CheckResult> results = new List<CheckResult>();
            blockingFailure = false;

            results.Add(CheckChildSessionApi());
            results.Add(CheckChildSessionsEnabled());
            results.Add(CheckElevation());
            results.Add(CheckTermService());
            results.Add(CheckRdpHost());
            results.Add(CheckRdpListener());
            results.Add(CheckRdpTcpSecurity());
            results.Add(CheckSeTcbPrivilege());
            results.Add(CheckServiceDll());
            results.Add(CheckDwmFrameInterval());
            results.Add(CheckSuppressWhenMinimized());
            results.Add(CheckSunshine(config));
            results.Add(CheckSessions());

            foreach (CheckResult result in results)
                if (!result.Ok && result.Blocking) blockingFailure = true;
            return results;
        }

        internal static void Print(List<CheckResult> results)
        {
            foreach (CheckResult result in results)
            {
                string mark = result.Ok ? "[ OK ]" : (result.Blocking ? "[FAIL]" : "[ -- ]");
                Console.WriteLine(mark + " " + result.Title);
                if (!string.IsNullOrEmpty(result.Detail)) Console.WriteLine("        " + result.Detail);
                if (!result.Ok && !string.IsNullOrEmpty(result.Hint)) Console.WriteLine("        建议: " + result.Hint);
            }
        }

        private static CheckResult Ok(string title, string detail)
        {
            return new CheckResult { Title = title, Ok = true, Detail = detail };
        }

        private static CheckResult Fail(string title, string detail, string hint, bool blocking)
        {
            return new CheckResult { Title = title, Ok = false, Detail = detail, Hint = hint, Blocking = blocking };
        }

        /// <summary>Windows 10 1803 起 wtsapi32 才导出 WTSEnableChildSessions；更早的系统怎么设都没用。</summary>
        private static CheckResult CheckChildSessionApi()
        {
            try
            {
                Native.ChildSessionsEnabled();
                return Ok("系统提供 Child Session 接口", "wtsapi32!WTSEnableChildSessions 可用（Windows 10 1803+）");
            }
            catch (EntryPointNotFoundException)
            {
                return Fail("系统版本过低", "wtsapi32 没有导出 WTSEnableChildSessions。",
                    "升级到 Windows 10 1803 或更新版本，桌面分身无法在更早的系统上启用。", true);
            }
            catch (Exception ex)
            {
                return Fail("无法查询 Child Session 状态", ChildLink.Flatten(ex),
                    "通常是权限问题：用管理员身份运行一次 `cdesk install`。", true);
            }
        }

        private static CheckResult CheckChildSessionsEnabled()
        {
            bool enabled;
            try
            {
                enabled = Native.ChildSessionsEnabled();
            }
            catch (Exception ex)
            {
                return Fail("Child Session 状态", ChildLink.Flatten(ex), "以管理员身份运行 `cdesk install`。", true);
            }
            if (enabled) return Ok("Child Session 已启用", "WTSIsChildSessionsEnabled = true");
            return Fail("Child Session 未启用", "WTSIsChildSessionsEnabled = false",
                "运行 `cdesk install`（会调用 WTSEnableChildSessions(true)）。", true);
        }

        private static CheckResult CheckElevation()
        {
            if (Native.IsElevated) return Ok("以管理员身份运行", "权限足够建立子会话与修改系统设置");
            return Fail("当前不是管理员", "未提权",
                "`cdesk up` 与 `cdesk install` 会自动请求提权；纯查询命令可以继续用。", false);
        }

        private static CheckResult CheckTermService()
        {
            string state = "未知";
            string startType = "未知";
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(TermServiceKey))
                {
                    object start = key == null ? null : key.GetValue("Start");
                    if (start is int)
                    {
                        switch ((int)start)
                        {
                            case 2: startType = "自动"; break;
                            case 3: startType = "手动"; break;
                            case 4: startType = "禁用"; break;
                            default: startType = "未知(" + start + ")"; break;
                        }
                    }
                }
                using (ServiceController service = new ServiceController("TermService"))
                {
                    state = service.Status.ToString();
                }
            }
            catch (Exception ex)
            {
                return Fail("远程桌面服务状态", ChildLink.Flatten(ex), "手动运行 services.msc 查看 TermService。", false);
            }

            string detail = "启动类型=" + startType + "，运行状态=" + state;
            if (startType == "禁用")
                return Fail("远程桌面服务已被禁用", detail,
                    "把 TermService 启动类型改回「手动」并启动；`cdesk install` 会尝试启动它。", true);
            if (state != "Running")
                return Fail("远程桌面服务未运行", detail,
                    "启动 TermService（`cdesk install` 会尝试）；若启动后立刻停止，查系统日志里的 TermService 错误。", true);
            return Ok("远程桌面服务正常", detail);
        }

        /// <summary>
        /// 监听器是否真的建成。这是「服务在跑但仍连不上」最常见的原因：
        /// 监听器创建失败时服务状态依然是 Running，只有端口监听和会话表能反映真相。
        /// </summary>
        private static CheckResult CheckRdpListener()
        {
            string detail;
            if (Native.RdpListenerReady(out detail)) return Ok("RDP 监听器已就绪", detail);
            return Fail("RDP 监听器没有起来", detail,
                "运行 scripts\\repair-rdp-listener.ps1（管理员）：它会备份并重建被破坏的 RDP-Tcp 注册表项，"
                + "然后重启终端服务。典型特征：系统日志里「远程桌面服务启动失败，状态代码 0x80070005」。", true);
        }

        /// <summary>RDP-Tcp 的 Security 值丢失正是上面的 0x80070005 的常见成因。</summary>
        private static CheckResult CheckRdpTcpSecurity()
        {
            string detail;
            if (Native.RdpTcpSecurityPresent(out detail)) return Ok("RDP-Tcp 安全描述符正常", detail);

            // 注意：这个值缺失**不一定**致命。实测两台机器都没有它，
            // 只要监听器已经起来了，子会话照样能建（Win10 19045 与 Win11 26300 均验证）。
            // 只有"监听器也没起来"时才把它当阻塞项，否则就是制造无谓的恐慌。
            bool listenerUp = Ports.Listening(Native.RdpPort);
            if (listenerUp)
                return new CheckResult
                {
                    Title = "RDP-Tcp 安全描述符缺失（不影响：监听器已在工作）",
                    Ok = true,
                    Blocking = false,
                    Detail = detail + "；但 3389 已监听，无需处理。"
                };

            return Fail("RDP-Tcp 安全描述符缺失", detail,
                "这个值缺失且监听器没起来时，终端服务无法建立监听器（事件日志 0x80070005）。"
                + "运行 scripts\\repair-rdp-listener.ps1 重建该注册表项。", true);
        }

        /// <summary>
        /// SeTcbPrivilege 是被低估的坑：一些"安全加固"会把它清空，
        /// 于是终端服务没法创建监听器，症状和"监听器坏了"一模一样。
        /// </summary>
        private static CheckResult CheckSeTcbPrivilege()
        {
            if (!Native.IsElevated)
                return new CheckResult
                {
                    Title = "SeTcbPrivilege（需要管理员才能检查）",
                    Ok = false,
                    Blocking = false,
                    Detail = "未提权，无法读取本地安全策略",
                    Hint = "用管理员终端运行 `cdesk doctor` 才能检查这一项。"
                };

            string current = Privileges.ReadSeTcb();
            if (current == null)
                return Fail("无法读取 SeTcbPrivilege", "secedit 导出失败",
                    "手动检查：secpol.msc → 本地策略 → 用户权限分配 → 「以操作系统权限行事」。", false);

            if (Privileges.SeTcbIncludesNetworkService(current))
                return Ok("SeTcbPrivilege 已授予 NETWORK SERVICE", "当前：" + current);

            return Fail("SeTcbPrivilege 未授予 NETWORK SERVICE", "当前：" + (current.Length == 0 ? "（未授予任何主体）" : current),
                "终端服务创建 RDP 监听器需要这项权限，缺了就是 0x80070005。"
                + "运行 `cdesk install` 或 scripts\\fix-rdp-privilege.ps1 补回，然后重启电脑"
                + "（承载 TermService 的 svchost 要重新登录才会拿到新权限）。", true);
        }

        /// <summary>终端服务主机被关掉（fDenyTSConnections=1）时，本机 RDP 监听器不存在，子会话必然连不上。</summary>
        private static CheckResult CheckRdpHost()
        {
            object policy = ReadValue(RegistryHive.LocalMachine, TerminalServerPolicyKey, "fDenyTSConnections");
            object local = ReadValue(RegistryHive.LocalMachine, TerminalServerKey, "fDenyTSConnections");
            int? deny = policy is int ? (int?)policy : (local is int ? (int?)local : null);
            if (deny != 1)
                return Ok("远程桌面主机已允许", "fDenyTSConnections = " + (deny.HasValue ? deny.Value.ToString(CultureInfo.InvariantCulture) : "未设置") + "（只有 1 表示关闭）");

            bool byPolicy = policy is int;
            return Fail("远程桌面主机已关闭", "fDenyTSConnections = 1（" + (byPolicy ? "来自组策略" : "本机设置") + "）",
                byPolicy
                    ? "组策略下发时改本机注册表会被覆盖：在 gpedit.msc 的「计算机配置-管理模板-Windows 组件-远程桌面服务-远程桌面会话主机-连接」中启用「允许用户通过使用远程桌面服务进行远程连接」。"
                    : "运行 `cdesk install`（会把 fDenyTSConnections 改回 0 并重启 TermService）。",
                true);
        }

        /// <summary>RDP Wrapper / SuperRDP 之类会替换 TermService 加载的 DLL，与子会话抢同一个服务。</summary>
        private static CheckResult CheckServiceDll()
        {
            string serviceDll = ReadValue(RegistryHive.LocalMachine, TermServiceParametersKey, "ServiceDll") as string;
            if (string.IsNullOrEmpty(serviceDll))
                return Fail("读不到 ServiceDll", "TermService\\Parameters\\ServiceDll 缺失或不可读",
                    "以管理员身份重试；若值确实缺失，需要修复终端服务注册表。", true);

            string nativePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "termsrv.dll");
            string expanded;
            try { expanded = Environment.ExpandEnvironmentVariables(serviceDll); }
            catch (Exception) { expanded = serviceDll; }

            bool hijacked;
            try
            {
                hijacked = !string.Equals(Path.GetFullPath(expanded), Path.GetFullPath(nativePath), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                hijacked = true;
            }

            if (!hijacked) return Ok("终端服务模块为系统原版", "ServiceDll = " + serviceDll);
            return Fail("远程桌面服务被第三方补丁接管", "ServiceDll = " + serviceDll,
                "这是 RDP Wrapper / SuperRDP 之类留下的。子会话与它抢同一个服务，必须先还原成 "
                + nativePath + "（并清理其开机任务），否则分身会时好时坏。", true);
        }

        /// <summary>DWMFRAMEINTERVAL=8 让子会话桌面以约 60fps 刷新，默认值是 15（约 30fps 上限）。</summary>
        private static CheckResult CheckDwmFrameInterval()
        {
            object value = ReadValue(RegistryHive.LocalMachine, TerminalServerKey + @"\WinStations", "DWMFRAMEINTERVAL");
            if (value is int && (int)value == 8) return Ok("子会话刷新率设置", "DWMFRAMEINTERVAL = 8");
            return Fail("子会话刷新率未设置", "DWMFRAMEINTERVAL = " + (value == null ? "未设置" : value.ToString()),
                "运行 `cdesk install` 写为 8；不设也能用，只是子桌面看起来更迟滞。", false);
        }

        /// <summary>不设这个值时，RDP 查看器最小化后画面更新会被系统压缩甚至暂停。</summary>
        private static CheckResult CheckSuppressWhenMinimized()
        {
            object value = ReadValue(RegistryHive.CurrentUser, TerminalServerClientKey, "RemoteDesktop_SuppressWhenMinimized");
            if (value is int && (int)value == 2) return Ok("查看器最小化行为", "RemoteDesktop_SuppressWhenMinimized = 2");
            return Fail("查看器最小化行为未设置", "RemoteDesktop_SuppressWhenMinimized = " + (value == null ? "未设置" : value.ToString()),
                "运行 `cdesk install` 写为 2，避免窗口被系统当作最小化后暂停刷新。", false);
        }

        private static CheckResult CheckSunshine(Config config)
        {
            string executable = Sunshine.Locate(config.Get(Config.KeySunshineExe));
            if (executable == null)
                return Fail("Sunshine 串流端", "未找到 sunshine.exe",
                    "把便携版解压到程序目录的 Sunshine\\ 下，或 `cdesk config set sunshine.exe <路径>`。没有它也能建桌面分身，只是没有串流。", false);

            HostStatus status = new SunshineRemoteHost().Status(config);
            if (status.State == HostState.Running || status.State == HostState.Starting)
                return Ok("Sunshine 串流端", executable + " · " + status.StateText + " · 端口 " + status.Port);
            return Fail("Sunshine 已安装但未运行", executable + " · " + status.StateText,
                "`cdesk sun start`（需要先 `cdesk up`，Sunshine 必须跑在子会话里）。", false);
        }

        /// <summary>把当前会话表列出来，便于确认「子会话到底建没建出来」。</summary>
        private static CheckResult CheckSessions()
        {
            List<SessionInfo> sessions = Native.Sessions();
            List<string> lines = new List<string>();
            uint? child = null;
            try { child = Native.ChildSessionId(); }
            catch (Exception) { }

            foreach (SessionInfo session in sessions)
                lines.Add("  " + session.Id + "  " + session.Station + (string.IsNullOrEmpty(session.User) ? "" : "  " + session.User));

            string text = "当前 " + (uint)Native.CurrentSessionId + "，控制台 " + Native.WTSGetActiveConsoleSessionId()
                          + "，子会话 " + (child.HasValue ? child.Value.ToString(CultureInfo.InvariantCulture) : "无")
                          + Environment.NewLine + string.Join(Environment.NewLine, lines.ToArray());
            return Ok("会话表", text);
        }

        private static object ReadValue(RegistryHive hive, string path, string name)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (RegistryKey key = baseKey.OpenSubKey(path))
                {
                    return key == null ? null : key.GetValue(name);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}