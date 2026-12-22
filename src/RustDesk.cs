using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;

namespace CDesk
{
    /// <summary>
    /// 一种"远程控制通道"的抽象。Sunshine、RustDesk 都按这套接口实现。
    /// </summary>
    internal interface IRemoteHost
    {
        string Name { get; }
        HostStatus Status(Config config);
        HostStatus Start(Config config);
        HostStatus Stop(Config config);
        bool Available { get; }
        string UnavailableReason { get; }
    }

    /// <summary>Sunshine 通道：真正在子会话里拉起 sunshine.exe 并上报状态。</summary>
    internal sealed class SunshineRemoteHost : IRemoteHost
    {
        public string Name { get { return "sunshine"; } }
        public bool Available { get { return true; } }
        public string UnavailableReason { get { return ""; } }

        public HostStatus Status(Config config)
        {
            string executable = Sunshine.Locate(config.Get(Config.KeySunshineExe));
            if (executable == null)
                return Sunshine.Inspect(null, null);
            SunshineLayout layout = SunshineLayout.Prepare(executable, config.GetInt(Config.KeySunshinePort, 47989), false);
            return Sunshine.Inspect(layout.Executable, layout.Configuration);
        }

        public HostStatus Start(Config config)
        {
            string executable = Sunshine.Locate(config.Get(Config.KeySunshineExe));
            if (executable == null)
            {
                HostStatus missing = new HostStatus();
                missing.State = HostState.Missing;
                missing.Message = "找不到 sunshine.exe。把便携版放到程序目录的 Sunshine\\ 下，或 `cdesk config set sunshine.exe <路径>`。";
                return missing;
            }
            SunshineLayout layout = SunshineLayout.Prepare(executable, config.GetInt(Config.KeySunshinePort, 47989), false);
            return Sunshine.Launch(layout.Executable, layout.Configuration, layout.Port, config.Get(Config.KeySunshineElevate, "auto"));
        }

        public HostStatus Stop(Config config)
        {
            string executable = Sunshine.Locate(config.Get(Config.KeySunshineExe));
            HostStatus status = Status(config);
            if (executable == null) return status;

            Process running = Sunshine.FindInCurrentSession(executable);
            if (running == null)
            {
                status.State = HostState.Stopped;
                status.Message = "本会话里的 Sunshine 没有在运行。";
                return status;
            }
            try
            {
                using (running)
                {
                    running.Kill();
                    running.WaitForExit(5000);
                }
                status.State = HostState.Stopped;
                status.Message = "已结束本会话里的 Sunshine。";
                Log.Write("已结束 Sunshine 进程。");
            }
            catch (Exception ex)
            {
                status.State = HostState.Error;
                status.Message = "结束 Sunshine 失败：" + ex.Message;
            }
            return status;
        }
    }

    /// <summary>RustDesk 的探测结论（doctor / 诊断用）。</summary>
    internal sealed class RustDeskReport
    {
        internal bool Installed;
        internal string Executable = "";
        internal string FileVersion = "";
        internal bool ServicePresent;
        internal string ServiceState = "";
        internal readonly List<string> Processes = new List<string>();
        internal readonly List<string> ConfigDirectories = new List<string>();
        internal readonly List<int> ListeningPorts = new List<int>();
        internal int ReservedPortBase;
        internal bool ReservedPortsFree;
        internal bool MainSessionInstance;
        internal readonly List<string> Notes = new List<string>();

        internal string Render()
        {
            List<string> lines = new List<string>();
            lines.Add("RustDesk");
            lines.Add("  安装        : " + (Installed ? Executable + (FileVersion.Length > 0 ? "  " + FileVersion : "") : "未检测到"));
            if (ServicePresent) lines.Add("  系统服务    : " + ServiceState);
            else lines.Add("  系统服务    : 未注册（便携/免安装运行）");
            lines.Add("  进程        : " + (Processes.Count == 0 ? "未运行" : string.Join("，", Processes.ToArray())));
            lines.Add("  主会话实例  : " + (MainSessionInstance ? "有（各用各的配置与端口）" : "无"));
            lines.Add("  配置目录    : " + (ConfigDirectories.Count == 0 ? "未发现" : string.Join("；", ConfigDirectories.ToArray())));
            lines.Add("  已监听端口  : " + (ListeningPorts.Count == 0 ? "21115-21119 均未监听" : string.Join(",", ListeningPorts.Select(p => p.ToString()).ToArray())));
            lines.Add("  分身端口    : " + ReservedPortBase + "（" + (ReservedPortsFree ? "当前空闲" : "已被占用") + "）");
            foreach (string note in Notes) lines.Add("  · " + note);
            return string.Join(Environment.NewLine, lines.ToArray());
        }
    }

    /// <summary>
    /// RustDesk 通道：在子会话里跑第二份实例，直连端口与主会话错开。
    ///
    /// 依据 RustDesk 1.5.5 源码：
    ///  · 直连端口取自配置项 `direct-access-port`，缺省 = RENDEZVOUS_PORT + 2 = 21118
    ///    （src/rendezvous_mediator.rs:get_direct_port）；
    ///  · 配置按用户存放：`%APPDATA%\RustDesk\config\RustDesk.toml`；
    ///  · 命令行**没有**指定配置目录的开关（`--config` 是自定义服务器授权串）。
    ///
    /// 由于配置和端口都按用户走，**跨账户**的子会话天然就有独立的配置目录和 ID，
    /// 只要把 `direct-access-port` 改成 21120，就不会和主会话（55488，21118）打架。
    /// 同账户场景（子会话与控制台同一账户）两者共用一份配置，无法这样隔离。
    /// </summary>
    internal sealed class RustDeskRemoteHost : IRemoteHost
    {
        private static readonly int[] KnownPorts = { 21115, 21116, 21117, 21118, 21119 };

        public string Name { get { return "rustdesk"; } }
        public bool Available { get { return true; } }
        public string UnavailableReason { get { return ""; } }

        public HostStatus Status(Config config)
        {
            string executable = Locate(config);
            HostStatus status = new HostStatus();
            status.Executable = executable ?? "";
            status.Port = config.GetInt(Config.KeyRustDeskPort, 21120);

            if (executable == null)
            {
                status.State = HostState.Missing;
                status.Message = "找不到 rustdesk.exe。用 `cdesk config set rd.exe <路径>` 指定。";
                return status;
            }

            Process running = FindInCurrentSession(executable);
            bool listening = Ports.Listening(status.Port);

            if (running != null && listening)
            {
                status.State = HostState.Running;
                status.Message = "RustDesk 正在桌面分身中运行，直连端口 " + status.Port + "（主会话用 21118，互不影响）。";
            }
            else if (running != null)
            {
                status.State = HostState.Starting;
                status.Message = "RustDesk 进程在，但端口 " + status.Port + " 还没起来（配置可能没生效，需要重启这个实例）。";
            }
            else if (listening)
            {
                status.State = HostState.Running;
                status.Message = "端口 " + status.Port + " 在监听，但本会话里没找到 RustDesk 进程（可能是别的程序占用了这个端口）。";
            }
            else
            {
                status.State = HostState.Stopped;
                status.Message = "本会话里的 RustDesk 没有运行。用 `cdesk rd start` 拉起。";
            }
            return status;
        }

        public HostStatus Start(Config config)
        {
            string executable = Locate(config);
            if (executable == null)
            {
                HostStatus missing = new HostStatus();
                missing.State = HostState.Missing;
                missing.Message = "找不到 rustdesk.exe。用 `cdesk config set rd.exe <路径>` 指定。";
                return missing;
            }

            int port = config.GetInt(Config.KeyRustDeskPort, 21120);
            string configPath = ConfigPath();
            string error;
            bool changed;
            if (!EnsureDirectPort(configPath, port, out changed, out error))
            {
                HostStatus failed = Status(config);
                failed.State = HostState.Error;
                failed.Message = "改写 RustDesk 配置失败：" + error;
                return failed;
            }

            // 已经在跑但配置刚改过 → 需要重启才生效。
            Process running = FindInCurrentSession(executable);
            if (running != null && changed)
            {
                try { using (running) { running.Kill(); running.WaitForExit(5000); } }
                catch (Exception ex) { Log.Write("重启 RustDesk 失败：" + ex.Message); }
                System.Threading.Thread.Sleep(1500);
                running = null;
            }

            if (running == null)
            {
                try
                {
                    ProcessStartInfo start = new ProcessStartInfo(executable);
                    start.UseShellExecute = false;
                    start.WorkingDirectory = Path.GetDirectoryName(executable);
                    Process process = Process.Start(start);
                    if (process == null) throw new IOException("Windows 没有返回进程。");
                    Log.Write("已在子会话里启动 RustDesk（直连端口 " + port + "）");
                }
                catch (Exception ex)
                {
                    HostStatus failed = Status(config);
                    failed.State = HostState.Error;
                    failed.Message = "启动 RustDesk 失败：" + ex.Message;
                    return failed;
                }
            }

            // 给它几秒绑定端口。
            for (int i = 0; i < 20; i++)
            {
                System.Threading.Thread.Sleep(500);
                if (Ports.Listening(port)) break;
            }

            HostStatus status = Status(config);
            if (changed)
                status.Message = status.Message + Environment.NewLine
                    + "（已把 direct-access-port 设为 " + port + "，配置文件 " + configPath + "）";
            return status;
        }

        public HostStatus Stop(Config config)
        {
            string executable = Locate(config);
            HostStatus status = Status(config);
            if (executable == null) return status;

            Process running = FindInCurrentSession(executable);
            if (running == null)
            {
                status.State = HostState.Stopped;
                status.Message = "本会话里的 RustDesk 没有在运行。";
                return status;
            }
            try
            {
                using (running) { running.Kill(); running.WaitForExit(5000); }
                status.State = HostState.Stopped;
                status.Message = "已结束本会话里的 RustDesk。";
            }
            catch (Exception ex)
            {
                status.State = HostState.Error;
                status.Message = "结束 RustDesk 失败：" + ex.Message;
            }
            return status;
        }

        // ---------------------------------------------------------------- 工具

        /// <summary>
        /// 选项文件。RustDesk 把「身份」放在 RustDesk.toml、把「选项」放在 RustDesk2.toml 的
        /// [options] 段里；直连端口属于后者，改错文件会被它在下次启动时整份重写覆盖掉（实测踩过）。
        /// </summary>
        internal static string ConfigPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                "RustDesk", "config", "RustDesk2.toml");
        }

        internal static string Locate(Config config)
        {
            string configured = config.Get(Config.KeyRustDeskExe);
            if (!string.IsNullOrEmpty(configured))
            {
                if (File.Exists(configured)) return Path.GetFullPath(configured);
                // 允许只给目录
                string joined = Path.Combine(configured, "rustdesk.exe");
                if (File.Exists(joined)) return Path.GetFullPath(joined);
            }
            foreach (string candidate in Candidates())
                if (File.Exists(candidate)) return candidate;
            return null;
        }

        internal static Process FindInCurrentSession(string executable)
        {
            int current = Native.CurrentSessionId;
            foreach (Process process in Process.GetProcessesByName("rustdesk"))
            {
                try
                {
                    if (process.SessionId == current) return process;
                }
                catch (Exception) { }
                process.Dispose();
            }
            return null;
        }

        /// <summary>
        /// 保证配置里 direct-access-port 是本通道要用的端口。
        ///
        /// 这个文件是 RustDesk 自己的 TOML（形如 `key = 'value'`），只做行级替换，
        /// 不重新序列化——它有加密字段（key_pair 等），重排会破坏它。
        /// </summary>
        internal static bool EnsureDirectPort(string path, int port, out bool changed, out string error)
        {
            changed = false;
            error = null;
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);

                List<string> lines = File.Exists(path)
                    ? new List<string>(File.ReadAllLines(path, Encoding.UTF8))
                    : new List<string>();

                bool foundPort = false;
                bool foundServer = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    string trimmed = lines[i].TrimStart();
                    if (trimmed.StartsWith("direct-access-port", StringComparison.Ordinal))
                    {
                        foundPort = true;
                        if (trimmed != "direct-access-port = '" + port + "'")
                        {
                            lines[i] = "direct-access-port = '" + port + "'";
                            changed = true;
                        }
                    }
                    else if (trimmed.StartsWith("direct-server", StringComparison.Ordinal))
                    {
                        foundServer = true;
                        if (trimmed != "direct-server = 'Y'")
                        {
                            lines[i] = "direct-server = 'Y'";
                            changed = true;
                        }
                    }
                }

                if (!foundPort)
                {
                    lines.Add("direct-access-port = '" + port + "'");
                    changed = true;
                }
                if (!foundServer)
                {
                    lines.Add("direct-server = 'Y'");
                    changed = true;
                }
                if (!changed) return true;

                if (File.Exists(path))
                {
                    try { File.Copy(path, path + ".cdesk.bak", true); }
                    catch (Exception) { }
                }
                File.WriteAllLines(path, lines.ToArray(), new UTF8Encoding(false));
                Log.Write("RustDesk 直连端口已设为 " + port + "（" + path + "）");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        internal static RustDeskReport Probe(Config config)
        {
            RustDeskReport report = new RustDeskReport();

            string located = Locate(config);
            if (located != null)
            {
                report.Installed = true;
                report.Executable = located;
                try { report.FileVersion = FileVersionInfo.GetVersionInfo(located).FileVersion; }
                catch (Exception) { }
            }

            try
            {
                ServiceController service = new ServiceController("RustDesk");
                report.ServicePresent = true;
                report.ServiceState = service.Status.ToString();
                service.Dispose();
            }
            catch (Exception)
            {
                report.ServicePresent = false;
            }

            int current = Native.CurrentSessionId;
            uint console = Native.WTSGetActiveConsoleSessionId();
            Process[] found = Process.GetProcessesByName("rustdesk");
            foreach (Process process in found)
            {
                try
                {
                    string path = Native.ProcessPath((uint)process.Id);
                    report.Processes.Add("pid " + process.Id + " / 会话 " + process.SessionId
                                         + (path == null ? "" : " / " + Path.GetFileName(path)));
                    if (process.SessionId != current && ((uint)process.SessionId == console || process.SessionId == 0))
                        report.MainSessionInstance = true;
                }
                catch (Exception ex)
                {
                    Log.Write("RustDesk 进程 " + process.Id + " 读取失败：" + ex.GetType().Name + " " + ex.Message);
                }
                finally
                {
                    process.Dispose();
                }
            }

            string[] directories =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RustDesk", "config"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RustDesk", "config")
            };
            foreach (string directory in directories)
            {
                try
                {
                    if (!Directory.Exists(directory)) continue;
                    string[] files = Directory.GetFiles(directory);
                    report.ConfigDirectories.Add(directory + "（" + files.Length + " 个文件）");
                }
                catch (Exception) { }
            }

            foreach (int port in KnownPorts)
                if (Ports.Listening(port)) report.ListeningPorts.Add(port);

            report.ReservedPortBase = config.GetInt(Config.KeyRustDeskPort, 21120);
            HashSet<int> tcp;
            HashSet<int> udp;
            Ports.Occupied(out tcp, out udp);
            report.ReservedPortsFree = !tcp.Contains(report.ReservedPortBase) && !udp.Contains(report.ReservedPortBase);

            if (report.MainSessionInstance)
                report.Notes.Add("主会话已有一个 RustDesk 实例：它用自己的账户配置（21118），分身这份用另一个账户的配置（"
                                 + report.ReservedPortBase + "），互不影响。");
            report.Notes.Add("RustDesk 的配置按用户存放（%APPDATA%\\RustDesk\\config），跨账户天然隔离；"
                             + "同账户下两份实例会共用同一份配置，无法各自指定端口。");
            return report;
        }

        private static IEnumerable<string> Candidates()
        {
            List<string> list = new List<string>();
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            list.Add(Path.Combine(programFiles, "RustDesk", "rustdesk.exe"));
            list.Add(Path.Combine(programFilesX86, "RustDesk", "rustdesk.exe"));
            list.Add(Path.Combine(localAppData, "Programs", "RustDesk", "rustdesk.exe"));
            list.Add(Path.Combine(localAppData, "RustDesk", "rustdesk.exe"));
            // 便携/手工部署常见位置
            list.Add(@"C:\RustDesk\rustdesk.exe");
            list.Add(Path.Combine(Paths.InstallRoot, "RustDesk", "rustdesk.exe"));
            return list;
        }
    }
}