using System;
using System.Collections.Generic;
using System.IO;
using System.ServiceProcess;
using Microsoft.Win32;

namespace CDesk
{
    /// <summary>
    /// 环境问题的自动修复（对应 `cdesk doctor --fix`）。
    ///
    /// 这些项的判断在 <see cref="Doctor"/> 里（只读），这里只负责改，两边分开便于单独审查——
    /// 这个划分是照 BetterGI 的 ChildSessionEnvironmentChecker / EnvironmentFixer 学的：
    /// BGI 那边同样是「查」与「修」两套代码，共 10 个检查项、其中 9 个可自动修。
    ///
    /// 本项目只覆盖真正会挡住子会话的几项：
    ///   * TermService 被禁用 / 没运行；
    ///   * 远程桌面主机被关（fDenyTSConnections=1）；
    ///   * ServiceDll 被第三方补丁改写或类型损坏；
    ///   * SeTcbPrivilege 没有授予 NETWORK SERVICE（终端服务建监听器要用）。
    ///
    /// 刻意不做的：
    ///   * 不替换 termsrv.dll —— 那是系统文件，只能由 sfc 处理（见 scripts\restore-termsrv.ps1）；
    ///   * 不删第三方工具的残留自启 —— 先打印出来让用户确认，避免误删自己的东西。
    /// </summary>
    internal static class Repair
    {
        private const string TerminalServerKey = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
        private const string TermServiceKey = @"SYSTEM\CurrentControlSet\Services\TermService";
        private const string TermServiceParametersKey = @"SYSTEM\CurrentControlSet\Services\TermService\Parameters";
        private const string NativeServiceDll = @"%SystemRoot%\System32\termsrv.dll";

        /// <summary>执行一轮修复，返回给用户看的记录。</summary>
        internal static List<string> RunAll()
        {
            List<string> notes = new List<string>();
            bool needReboot = false;

            // 1) 服务启动类型：被设为「禁用」时改回「手动」。Start=4 是禁用，3 是手动。
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(TermServiceKey, true))
                {
                    if (key != null)
                    {
                        object start = key.GetValue("Start");
                        int value = start == null ? -1 : Convert.ToInt32(start);
                        if (value == 4)
                        {
                            key.SetValue("Start", 3, RegistryValueKind.DWord);
                            notes.Add("TermService 启动类型：禁用 → 手动");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add("改 TermService 启动类型失败：" + ex.Message);
            }

            // 2) 确保服务在跑。
            try
            {
                using (ServiceController service = new ServiceController("TermService"))
                {
                    if (service.Status != ServiceControllerStatus.Running)
                    {
                        service.Start();
                        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                        notes.Add("TermService：已启动");
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add("启动 TermService 失败：" + ex.Message);
            }

            // 3) 远程桌面主机开关。
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(TerminalServerKey, true))
                {
                    if (key != null)
                    {
                        object deny = key.GetValue("fDenyTSConnections");
                        if (deny != null && Convert.ToInt32(deny) != 0)
                        {
                            key.SetValue("fDenyTSConnections", 0, RegistryValueKind.DWord);
                            notes.Add("fDenyTSConnections：已改回 0（允许远程桌面）");
                            needReboot = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add("改 fDenyTSConnections 失败：" + ex.Message);
            }

            // 4) ServiceDll：被第三方补丁接管或类型损坏时写回系统原值。
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(TermServiceParametersKey, true))
                {
                    if (key != null)
                    {
                        object dll = key.GetValue("ServiceDll");
                        RegistryValueKind kind = key.GetValueKind("ServiceDll");
                        string text = dll == null ? "" : dll.ToString();
                        bool foreign = !string.IsNullOrEmpty(text)
                                       && text.IndexOf("termsrv.dll", StringComparison.OrdinalIgnoreCase) < 0;
                        if (dll == null || foreign || kind != RegistryValueKind.ExpandString)
                        {
                            key.SetValue("ServiceDll", NativeServiceDll, RegistryValueKind.ExpandString);
                            notes.Add("ServiceDll：已写回 " + NativeServiceDll
                                      + (foreign ? "（原来是 " + text + "）" : ""));
                            needReboot = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add("修复 ServiceDll 失败：" + ex.Message);
            }

            // 5) SeTcbPrivilege：终端服务建 RDP 监听器要靠它。
            try
            {
                string current = Privileges.ReadSeTcb();
                if (!Privileges.SeTcbIncludesNetworkService(current))
                {
                    string before, after;
                    if (Privileges.RestoreSeTcb(out before, out after))
                    {
                        notes.Add("SeTcbPrivilege：已授予 NETWORK SERVICE（现在是 " + after + "）");
                        needReboot = true;
                    }
                    else
                    {
                        notes.Add("SeTcbPrivilege：补回失败（原值 " + before + "）");
                    }
                }
            }
            catch (Exception ex)
            {
                notes.Add("处理 SeTcbPrivilege 失败：" + ex.Message);
            }

            // 6) 残留的第三方工具自启项：只报告，不删。
            try
            {
                foreach (string task in FindSuspiciousTasks())
                    notes.Add("发现可疑的破解工具自启项（未删除，请自行确认）：计划任务 " + task);
            }
            catch (Exception)
            {
                // 读计划任务需要管理员，读不到就不提。
            }

            if (needReboot)
                notes.Add("有一部分改动要重启电脑才会生效（承载 TermService 的 svchost 要重新登录拿权限）。");
            return notes;
        }

        /// <summary>
        /// 把 UAC 调成"管理员程序静默提权"。
        ///
        /// 这是本项目**默认**采用的策略：子会话里的 UAC 同意框跑在安全桌面，
        /// 串流只抓交互桌面（看不到），而 consent.exe 又拒绝合成输入（点了没用），
        /// 所以默认不让它出现——否则用户每次按双击都会被"卡住"。
        /// 想恢复系统默认（会弹同意框）：`cdesk uac default`。
        /// </summary>
        internal static bool SetUacSilent(out string error)
        {
            error = null;
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                           @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", true))
                {
                    if (key == null)
                    {
                        error = "打不开 UAC 策略注册表项";
                        return false;
                    }
                    key.SetValue("ConsentPromptBehaviorAdmin", 0, RegistryValueKind.DWord);
                    key.SetValue("PromptOnSecureDesktop", 0, RegistryValueKind.DWord);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
        /// <summary>列出名字里带 rdpwrap / superrdp 这类关键词的计划任务。</summary>
        private static IEnumerable<string> FindSuspiciousTasks()
        {
            List<string> found = new List<string>();
            string[] keywords = { "rdpwrap", "rdp wrapper", "superrdp", "rdpcheck", "rdpconf" };
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"..\System32\Tasks");
                if (!Directory.Exists(folder)) return found;
                foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    foreach (string keyword in keywords)
                        if (name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            found.Add(name);
                            break;
                        }
                }
            }
            catch (Exception)
            {
                // 权限不足时返回已找到的部分。
            }
            return found;
        }
    }
}