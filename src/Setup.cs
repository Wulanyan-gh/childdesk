using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using Microsoft.Win32;

namespace CDesk
{
    /// <summary>
    /// 一次性环境准备与清理。
    ///
    /// 做的事情都是"让子会话能建立"的必要条件：
    ///   · 打开 Child Session 能力；
    ///   · 允许远程桌面主机（只连 localhost，不对外开 3389 的口子）；
    ///   · 子会话刷新率与查看器最小化行为；
    ///   · 给目标账户登记一个登录即起的隐藏任务，用来在分身里拉起助手。
    /// 全部设置都会打印出来，uninstall 也能照着逐条还原。
    /// </summary>
    internal static class Setup
    {
        private const string TerminalServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
        private const string TerminalServerClientKey = @"Software\Microsoft\Terminal Server Client";
        private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
        private const string FirewallRuleName = "cdesk Sunshine";
        private const string TaskPrefix = "cdesk-agent-";

        internal sealed class InstallReport
        {
            internal readonly List<string> Lines = new List<string>();
            internal readonly List<string> Warnings = new List<string>();

            internal void Add(string line)
            {
                Lines.Add(line);
            }

            internal void Warn(string line)
            {
                Warnings.Add(line);
                Lines.Add("[!] " + line);
            }
        }

        internal static InstallReport Install(Config config, string user, string accountOverride, bool keepUac)
        {
            InstallReport report = new InstallReport();
            if (!Native.IsElevated)
            {
                report.Warn("未以管理员身份运行：child sessions、注册表与防火墙设置会失败。请用管理员终端执行。");
                return report;
            }

            if (!string.IsNullOrEmpty(accountOverride))
            {
                config.Set(Config.KeyUser, accountOverride);
                config.Save();
                report.Add("目标账户已设为 " + accountOverride);
            }

            // 1) Child Session 能力
            try
            {
                bool before = Native.ChildSessionsEnabled();
                bool ok = Native.EnableChildSessions();
                bool after = Native.ChildSessionsEnabled();
                report.Add("Child Session：" + (before ? "原本已启用" : "已启用") + "（调用成功=" + ok + "，当前=" + after + "）");
                if (!after) report.Warn("WTSEnableChildSessions 之后状态仍为关闭，检查系统版本（需 Windows 10 1803+）。");
            }
            catch (EntryPointNotFoundException)
            {
                report.Warn("当前系统没有 WTSEnableChildSessions 导出，无法使用桌面分身（需 Windows 10 1803+）。");
                return report;
            }
            catch (Exception ex)
            {
                report.Warn("启用 Child Session 失败：" + ChildLink.Flatten(ex));
            }

            // 2) 远程桌面主机开关：子会话走 loopback 的 RDP 通道，主机必须允许连接
            WriteDword(RegistryHive.LocalMachine, TerminalServerKey, "fDenyTSConnections", 0, report, "fDenyTSConnections");
            WriteDword(RegistryHive.LocalMachine, TerminalServerKey + @"\WinStations", "DWMFRAMEINTERVAL", 8, report, "DWMFRAMEINTERVAL");
            WriteDword(RegistryHive.CurrentUser, TerminalServerClientKey, "RemoteDesktop_SuppressWhenMinimized", 2, report, "RemoteDesktop_SuppressWhenMinimized");

            // 3) 终端服务必须是运行状态
            try
            {
                using (ServiceController service = new ServiceController("TermService"))
                {
                    if (service.Status != ServiceControllerStatus.Running)
                    {
                        service.Start();
                        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                    }
                    report.Add("TermService：" + service.Status);
                }
            }
            catch (Exception ex)
            {
                report.Warn("启动 TermService 失败：" + ChildLink.Flatten(ex));
            }

            // 3b) SeTcbPrivilege：终端服务创建监听器需要它。
            //     被"安全加固"清空是 0x80070005 的常见成因，而且改完必须重启才生效。
            try
            {
                string current = Privileges.ReadSeTcb();
                if (current == null)
                {
                    report.Warn("无法读取 SeTcbPrivilege，跳过检查。");
                }
                else if (Privileges.SeTcbIncludesNetworkService(current))
                {
                    report.Add("SeTcbPrivilege：已授予 NETWORK SERVICE（" + current + "）");
                }
                else
                {
                    string before;
                    string after;
                    if (Privileges.RestoreSeTcb(out before, out after))
                        report.Add("SeTcbPrivilege：原来缺少 NETWORK SERVICE（原值 " + (string.IsNullOrEmpty(before) ? "空" : before)
                                   + "），已补回 → " + after + "。**需要重启一次**才生效。");
                    else
                        report.Warn("SeTcbPrivilege 补回失败（原值 " + (string.IsNullOrEmpty(before) ? "空" : before)
                                    + "）。这会导致 RDP 监听器建不起来（0x80070005）。");
                }
            }
            catch (Exception ex)
            {
                report.Warn("检查 SeTcbPrivilege 失败：" + ChildLink.Flatten(ex));
            }

            // 3c) 监听器是否真的起来了
            string listenerDetail;
            if (Native.RdpListenerReady(out listenerDetail))
            {
                report.Add("RDP 监听器：" + listenerDetail);
            }
            else
            {
                report.Warn("RDP 监听器未就绪（" + listenerDetail + "）。"
                            + "如果刚补过 SeTcbPrivilege，请重启电脑后再试；否则运行 scripts\\repair-rdp-listener.ps1。");
            }

            // 4) 数据目录与默认配置
            try
            {
                Directory.CreateDirectory(Paths.DataDirectory);
                config.EnsureDefaults();
                config.Save();
                report.Add("配置已写入 " + Paths.ConfigFile);
            }
            catch (Exception ex)
            {
                report.Warn("写配置失败：" + ChildLink.Flatten(ex));
            }

            // 5) 助手自启动（按目标账户登记）
            string target = string.IsNullOrEmpty(user) ? config.TargetUser : user;
            string sid = Native.AccountSid(Environment.MachineName + "\\" + target);
            if (string.IsNullOrEmpty(sid))
            {
                report.Warn("找不到账户 " + target + "，跳过助手自启动登记。");
            }
            else
            {
                string error;
                if (RegisterAgentTask(target, sid, out error))
                    report.Add("助手自启动：已登记计划任务 " + TaskPrefix + target + "（登录时以最高权限隐藏启动）");
                else
                {
                    report.Warn("登记计划任务失败（" + error + "），改用启动文件夹方式。");
                    if (WriteStartupHook(target, out error))
                        report.Add("助手自启动：已写入 " + target + " 的启动文件夹");
                    else
                        report.Warn("写启动文件夹失败：" + error);
                }

                // 跨账户时，子会话账户需要能写自己的串流状态与日志
                if (!string.Equals(target, Environment.UserName, StringComparison.OrdinalIgnoreCase))
                {
                    string aclError;
                    if (GrantDataAccess(target, out aclError))
                        report.Add("已授予 " + target + " 对 data\\ 的修改权限（串流状态与日志需要写入）");
                    else
                        report.Warn("授予 data\\ 权限失败：" + aclError);
                }
            }

            // 6) 防火墙：只为串流端口放行，3389 不对公网开放
            string sunshine = Sunshine.Locate(config.Get(Config.KeySunshineExe));
            if (sunshine == null)
            {
                report.Add("Sunshine：未安装，跳过防火墙规则（桌面分身本身不依赖它）");
            }
            else
            {
                int port = config.GetInt(Config.KeySunshinePort, 47989);
                int free = Ports.FindFree(port, port + 40);
                if (free == 0) report.Warn("47989 附近的端口段都被占用，串流可能需要改 sunshine.port。");
                else if (free != port)
                {
                    config.Set(Config.KeySunshinePort, free.ToString(CultureInfo.InvariantCulture));
                    config.Save();
                    report.Add("sunshine.port 从 " + port + " 调整到 " + free + "（原端口段被占用）");
                }
                string firewallError;
                if (AddFirewallRule(sunshine, out firewallError))
                    report.Add("防火墙：已为 " + Path.GetFileName(sunshine) + " 放行入站（规则名 " + FirewallRuleName + "）");
                else
                    report.Warn("添加防火墙规则失败：" + firewallError);
            }

            // UAC 默认调成"静默提权"：子会话里的同意框跑在安全桌面，
            // 串流既看不到也点不动，不解决的话用户每次双击需要管理员的程序都像卡死。
            // 不想要这个默认值时用 `cdesk install --keep-uac`，之后也能 `cdesk uac default` 还原。
            if (keepUac)
            {
                report.Add("UAC：按 --keep-uac 保持系统默认（提权会弹同意框）。");
            }
            else
            {
                string uacError;
                if (Repair.SetUacSilent(out uacError))
                    report.Add("UAC：已设为静默提权（管理员程序不再弹同意框；`cdesk uac default` 可还原）");
                else
                    report.Warn("UAC：设为静默提权失败（" + uacError + "）");
            }

            return report;
        }

        internal static InstallReport Uninstall(Config config, string user)
        {
            InstallReport report = new InstallReport();
            string target = string.IsNullOrEmpty(user) ? config.TargetUser : user;

            if (RemoveAgentTask(target)) report.Add("已删除计划任务 " + TaskPrefix + target);
            if (RemoveStartupHook(target)) report.Add("已删除启动文件夹项");

            string error;
            if (RemoveFirewallRule(out error)) report.Add("已删除防火墙规则 " + FirewallRuleName);
            else if (!string.IsNullOrEmpty(error)) report.Add("防火墙规则：" + error);

            report.Add("系统设置（如需还原，请手动改回）：");
            report.Add("  HKLM\\" + TerminalServerKey + "  fDenyTSConnections = 1");
            report.Add("  HKLM\\" + TerminalServerKey + "\\WinStations  DWMFRAMEINTERVAL = 删除");
            report.Add("  HKCU\\" + TerminalServerClientKey + "  RemoteDesktop_SuppressWhenMinimized = 删除");
            report.Add("  Child Sessions 由系统维护，没有公开的关闭设置；保持启用不影响日常使用。");
            return report;
        }

        // -------------------------------------------------- 开机/唤醒自启动

        private const string AutoStartPrefix = "cdesk-start-";

        internal static string AutoStartTaskName(string user)
        {
            return AutoStartPrefix + user;
        }

        /// <summary>
        /// 登记"开机登录后 + 从睡眠唤醒后"自动拉起分身与串流的任务。
        ///
        /// 两个触发点缺一不可：
        ///  · LogonTrigger —— 关机再开机，用户登录后跑一次；
        ///  · EventTrigger(Power-Troubleshooter/1) —— 睡眠唤醒后跑一次（登录触发不会重放）。
        /// 动作是 `cdesk up`：守护进程不在就拉起它，在就让它重连子会话；
        /// 守护进程连上后如果 autoStream 开着，会自己把串流也起起来。
        /// </summary>
        internal static bool RegisterAutoStartTask(string user, string sid, out string error)
        {
            error = null;
            string xmlPath = Path.Combine(Paths.DataDirectory, "cdesk-start-" + Guid.NewGuid().ToString("N") + ".xml");
            string subscription =
                "<QueryList><Query Id=\"0\" Path=\"System\"><Select Path=\"System\">" +
                "*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]" +
                "</Select></Query></QueryList>";

            try
            {
                // 静默启动：任务跑 wscript.exe 加载这个 vbs，脚本再用"窗口隐藏"方式拉起 cdesk up --hidden。
                // 任务直接跑 cdesk.exe 会弹出黑框——自启动时主会话里会闪两个命令行窗口。
                string vbsPath = Path.Combine(Paths.DataDirectory, "cdesk-autostart.vbs");
                string vbs =
                    "Set shell = CreateObject(\"WScript.Shell\")\r\n" +
                    "shell.CurrentDirectory = \"" + Paths.InstallRoot.Replace("\"", "\"\"") + "\"\r\n" +
                    "shell.Run \"\"\"" + Paths.Executable.Replace("\"", "\"\"") + "\"\" up --hidden\", 0, False\r\n";
                File.WriteAllText(vbsPath, vbs, new System.Text.ASCIIEncoding());

                string xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    "  <RegistrationInfo><Description>cdesk 开机/唤醒后自动拉起桌面分身与串流</Description></RegistrationInfo>\r\n" +
                    "  <Triggers>\r\n" +
                    "    <LogonTrigger><Enabled>true</Enabled><UserId>" + sid + "</UserId></LogonTrigger>\r\n" +
                    "    <EventTrigger><Enabled>true</Enabled><Subscription>" + XmlEscape(subscription) + "</Subscription><Delay>PT10S</Delay></EventTrigger>\r\n" +
                    "  </Triggers>\r\n" +
                    "  <Principals><Principal id=\"Author\">\r\n" +
                    "    <UserId>" + sid + "</UserId>\r\n" +
                    "    <LogonType>InteractiveToken</LogonType>\r\n" +
                    "    <RunLevel>HighestAvailable</RunLevel>\r\n" +
                    "  </Principal></Principals>\r\n" +
                    "  <Settings>\r\n" +
                    "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                    "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                    "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                    "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                    "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                    "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                    "    <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>\r\n" +
                    "    <Priority>4</Priority>\r\n" +
                    "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                    "    <Enabled>true</Enabled>\r\n" +
                    "    <Hidden>true</Hidden>\r\n" +
                    "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                    "    <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>\r\n" +
                    "  </Settings>\r\n" +
                    "  <Actions Context=\"Author\">\r\n" +
                    "    <Exec><Command>" + XmlEscape(Path.Combine(Environment.SystemDirectory, "wscript.exe")) + "</Command>" +
                    "<Arguments>\"" + XmlEscape(vbsPath) + "\"</Arguments>" +
                    "<WorkingDirectory>" + XmlEscape(Paths.InstallRoot) + "</WorkingDirectory></Exec>\r\n" +
                    "  </Actions>\r\n" +
                    "</Task>\r\n";
                File.WriteAllText(xmlPath, xml, new UnicodeEncoding(false, true));

                string output;
                int code = RunTool("schtasks.exe", "/Create /TN \"" + AutoStartTaskName(user) + "\" /XML \"" + xmlPath + "\" /F", out output);
                if (code != 0)
                {
                    error = "schtasks 返回 " + code + "：" + Shorten(output);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ChildLink.Flatten(ex);
                return false;
            }
            finally
            {
                try { File.Delete(xmlPath); } catch (Exception) { }
            }
        }

        internal static bool RemoveAutoStartTask(string user, out string error)
        {
            error = null;
            string output;
            int code = RunTool("schtasks.exe", "/Delete /TN \"" + AutoStartTaskName(user) + "\" /F", out output);
            if (code == 0) return true;
            // 任务不存在时 schtasks 也返回非 0，按"已删除"处理。
            error = Shorten(output);
            return output != null && output.IndexOf("could not be found", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool AutoStartTaskExists(string user)
        {
            string output;
            int code = RunTool("schtasks.exe", "/Query /TN \"" + AutoStartTaskName(user) + "\"", out output);
            return code == 0;
        }
        // ---------------------------------------------------------------- 计划任务

        private static string TaskName(string user)
        {
            return TaskPrefix + user;
        }

        /// <summary>
        /// 用登录触发 + 最高权限 + 隐藏的方式拉起助手。
        /// 选任务而不是启动文件夹，是因为任务可以指定"以最高权限运行"且完全不出窗口——
        /// 子会话里没有人能点 UAC，助手必须一登录就是提权状态，Sunshine 才能正常捕获与注入。
        /// </summary>
        private static bool RegisterAgentTask(string user, string sid, out string error)
        {
            error = null;
            string xmlPath = Path.Combine(Paths.DataDirectory, "cdesk-agent-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                string xml =
                    "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                    "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                    "  <RegistrationInfo><Description>cdesk 子会话助手（登录时启动）</Description></RegistrationInfo>\r\n" +
                    "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + sid + "</UserId></LogonTrigger></Triggers>\r\n" +
                    "  <Principals><Principal id=\"Author\">\r\n" +
                    "    <UserId>" + sid + "</UserId>\r\n" +
                    "    <LogonType>InteractiveToken</LogonType>\r\n" +
                    "    <RunLevel>HighestAvailable</RunLevel>\r\n" +
                    "  </Principal></Principals>\r\n" +
                    "  <Settings>\r\n" +
                    // 元素顺序按 Task Scheduler 的 schema 排列：解析器虽然宽松，旧版本 Windows 会更严。
                    "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                    "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                    "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                    "    <AllowHardTerminate>true</AllowHardTerminate>\r\n" +
                    "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                    "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                    "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                    "    <Priority>4</Priority>\r\n" +
                    "    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n" +
                    "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                    "    <Enabled>true</Enabled>\r\n" +
                    "    <Hidden>true</Hidden>\r\n" +
                    "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                    "  </Settings>\r\n" +
                    "  <Actions Context=\"Author\">\r\n" +
                    "    <Exec><Command>" + XmlEscape(Paths.Executable) + "</Command><Arguments>agent</Arguments>" +
                    "<WorkingDirectory>" + XmlEscape(Paths.InstallRoot) + "</WorkingDirectory></Exec>\r\n" +
                    "  </Actions>\r\n" +
                    "</Task>\r\n";
                File.WriteAllText(xmlPath, xml, new UnicodeEncoding(false, true));

                string output;
                int code = RunTool("schtasks.exe", "/Create /TN \"" + TaskName(user) + "\" /XML \"" + xmlPath + "\" /F", out output);
                if (code != 0)
                {
                    error = "schtasks 返回 " + code + "：" + Shorten(output);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ChildLink.Flatten(ex);
                return false;
            }
            finally
            {
                try { File.Delete(xmlPath); } catch (Exception) { }
            }
        }

        private static bool RemoveAgentTask(string user)
        {
            try
            {
                string output;
                return RunTool("schtasks.exe", "/Delete /TN \"" + TaskName(user) + "\" /F", out output) == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ---------------------------------------------------------------- 启动文件夹（回退方案）

        private static string StartupFolder(string user, out string error)
        {
            error = null;
            UserProfile profile = FindProfile(user);
            if (profile == null)
            {
                error = "找不到账户 " + user + " 的用户配置文件（该账户可能从未登录过）。";
                return null;
            }
            return Path.Combine(profile.ProfilePath, "AppData", "Roaming", "Microsoft", "Windows",
                "Start Menu", "Programs", "Startup");
        }

        private static bool WriteStartupHook(string user, out string error)
        {
            try
            {
                string folder = StartupFolder(user, out error);
                if (folder == null) return false;
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, "cdesk-agent.cmd");
                string content = "@echo off\r\n"
                                 + "rem 由 cdesk install 写入，登录时在子会话里拉起助手（隐藏窗口）\r\n"
                                 + "start \"cdesk-agent\" /b \"" + Paths.Executable + "\" agent\r\n";
                File.WriteAllText(path, content, new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                error = ChildLink.Flatten(ex);
                return false;
            }
        }

        private static bool RemoveStartupHook(string user)
        {
            try
            {
                string error;
                string folder = StartupFolder(user, out error);
                if (folder == null) return false;
                string path = Path.Combine(folder, "cdesk-agent.cmd");
                if (!File.Exists(path)) return false;
                File.Delete(path);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal sealed class UserProfile
        {
            internal string Sid = "";
            internal string ProfilePath = "";
            internal string Account = "";
        }

        /// <summary>按账户名在 ProfileList 里找到配置文件目录。跨账户写启动项就靠它。</summary>
        internal static UserProfile FindProfile(string user)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey list = baseKey.OpenSubKey(ProfileListKey))
                {
                    if (list == null) return null;
                    foreach (string sid in list.GetSubKeyNames())
                    {
                        using (RegistryKey item = list.OpenSubKey(sid))
                        {
                            if (item == null) continue;
                            string path = item.GetValue("ProfileImagePath") as string;
                            if (string.IsNullOrEmpty(path)) continue;
                            string name = "";
                            try { name = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
                            catch (Exception) { }
                            int sep = name.LastIndexOf('\\');
                            if (sep >= 0) name = name.Substring(sep + 1);
                            if (string.Equals(name, user, StringComparison.OrdinalIgnoreCase))
                            {
                                return new UserProfile { Sid = sid, ProfilePath = Environment.ExpandEnvironmentVariables(path), Account = name };
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("读取 ProfileList 失败：" + ex.Message);
            }
            return null;
        }

        // ---------------------------------------------------------------- 权限与防火墙

        private static bool GrantDataAccess(string user, out string error)
        {
            error = null;
            try
            {
                string output;
                string account = Environment.MachineName + "\\" + user;
                int code = RunTool("icacls.exe", "\"" + Paths.DataDirectory + "\" /grant \"" + account + ":(OI)(CI)M\" /T /C /Q", out output);
                if (code != 0)
                {
                    error = "icacls 返回 " + code + "：" + Shorten(output);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ChildLink.Flatten(ex);
                return false;
            }
        }

        private static bool AddFirewallRule(string executable, out string error)
        {
            error = null;
            try
            {
                string output;
                // 先删同名规则，保证每次 install 都是同一份定义。
                RunTool("netsh.exe", "advfirewall firewall delete rule name=\"" + FirewallRuleName + "\"", out output);
                int code = RunTool("netsh.exe",
                    "advfirewall firewall add rule name=\"" + FirewallRuleName + "\" dir=in action=allow program=\""
                    + executable + "\" enable=yes profile=any", out output);
                if (code != 0)
                {
                    error = "netsh 返回 " + code + "：" + Shorten(output);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ChildLink.Flatten(ex);
                return false;
            }
        }

        private static bool RemoveFirewallRule(out string error)
        {
            error = null;
            try
            {
                string output;
                int code = RunTool("netsh.exe", "advfirewall firewall delete rule name=\"" + FirewallRuleName + "\"", out output);
                if (code != 0) error = Shorten(output);
                return code == 0;
            }
            catch (Exception ex)
            {
                error = ChildLink.Flatten(ex);
                return false;
            }
        }

        // ---------------------------------------------------------------- 杂项

        private static void WriteDword(RegistryHive hive, string path, string name, int value, InstallReport report, string label)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (RegistryKey key = baseKey.CreateSubKey(path))
                {
                    if (key == null)
                    {
                        report.Warn("打不开注册表项 " + path);
                        return;
                    }
                    key.SetValue(name, value, RegistryValueKind.DWord);
                }
                report.Add("注册表：" + label + " = " + value);
            }
            catch (Exception ex)
            {
                report.Warn("写入 " + label + " 失败：" + ChildLink.Flatten(ex));
            }
        }

        internal static int RunTool(string executable, string arguments, out string output)
        {
            ProcessStartInfo start = new ProcessStartInfo(executable, arguments);
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using (Process process = Process.Start(start))
            {
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                process.WaitForExit(30000);
                output = (stdout + " " + stderr).Trim();
                return process.HasExited ? process.ExitCode : -1;
            }
        }

        private static string XmlEscape(string text)
        {
            return (text ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        private static string Shorten(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 200 ? text : text.Substring(0, 200) + "…";
        }
    }
}