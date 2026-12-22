using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;

namespace CDesk
{
    /// <summary>串流主机的状态。Sunshine 与（未来的）RustDesk 共用这套状态词。</summary>
    internal enum HostState
    {
        Missing,
        Stopped,
        Starting,
        Running,
        Error
    }

    internal sealed class HostStatus
    {
        internal HostState State;
        internal string Message = "";
        internal int Port;
        internal string Executable = "";
        internal string Configuration = "";

        internal string StateText
        {
            get
            {
                switch (State)
                {
                    case HostState.Missing: return "未安装";
                    case HostState.Stopped: return "未启动";
                    case HostState.Starting: return "启动中";
                    case HostState.Running: return "运行中";
                    default: return "错误";
                }
            }
        }
    }

    /// <summary>
    /// 端口与占用判断。Sunshine 用的是一整段端口（基准端口上下浮动若干），
    /// 只判断单个端口会让「基准端口空闲但端口段被占」这种情况漏过去。
    /// </summary>
    internal static class Ports
    {
        /// <summary>Sunshine 端口段：base-5、base、base+1、base+21（TCP），base+9/10/11（UDP）。</summary>
        internal static int[] Family(int basePort)
        {
            return new[] { basePort - 5, basePort, basePort + 1, basePort + 21,
                           basePort + 9, basePort + 10, basePort + 11 };
        }

        internal static bool FamilyValid(int basePort)
        {
            return basePort >= 1029 && basePort <= 65514;
        }

        internal static bool Collides(int basePort, HashSet<int> occupiedTcp, HashSet<int> occupiedUdp)
        {
            int[] family = Family(basePort);
            return family.Take(4).Any(occupiedTcp.Contains) || family.Skip(4).Any(occupiedUdp.Contains);
        }

        internal static void Occupied(out HashSet<int> tcp, out HashSet<int> udp)
        {
            tcp = new HashSet<int>();
            udp = new HashSet<int>();
            try
            {
                IPGlobalProperties properties = IPGlobalProperties.GetIPGlobalProperties();
                foreach (IPEndPoint endpoint in properties.GetActiveTcpListeners())
                    tcp.Add(endpoint.Port);
                foreach (IPEndPoint endpoint in properties.GetActiveUdpListeners())
                    udp.Add(endpoint.Port);
            }
            catch (Exception ex)
            {
                Log.Write("读取端口占用失败：" + ex.Message);
            }
        }

        /// <summary>从 first 开始找一段空闲端口；都占用时返回 0。</summary>
        internal static int FindFree(int first, int last)
        {
            HashSet<int> tcp;
            HashSet<int> udp;
            Occupied(out tcp, out udp);
            for (int port = first; port <= last; port++)
            {
                if (FamilyValid(port) && !Collides(port, tcp, udp)) return port;
            }
            return 0;
        }

        internal static bool Listening(int port)
        {
            try
            {
                return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    /// <summary>Sunshine 配置文件的读写。每个实例一份独立配置，绝不碰主桌面已有的那份。</summary>
    internal sealed class SunshineLayout
    {
        internal string Executable = "";
        internal string Configuration = "";
        internal string DataDirectory = "";
        internal int Port;

        /// <summary>
        /// 在 data\sunshine\&lt;可执行路径指纹&gt;\ 下准备一份独立配置：
        /// 自己的端口、自己的密钥/证书/状态/日志路径，因此与主桌面上的 Sunshine 完全互不影响。
        ///
        /// create=false 用于只读查询（status / doctor）：只推算路径与端口，不落盘。
        /// </summary>
        internal static SunshineLayout Prepare(string executable, int desiredPort, bool create = true)
        {
            if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
                throw new FileNotFoundException("找不到 sunshine.exe。请先安装 Sunshine，或用 `cdesk config set sunshine.exe <路径>` 指定。");

            string directory = Path.Combine(Paths.SunshineRoot, Paths.ShortDigest(Path.GetFullPath(executable)));

            SunshineLayout layout = new SunshineLayout();
            layout.Executable = Path.GetFullPath(executable);
            layout.DataDirectory = directory;
            layout.Configuration = Path.Combine(directory, "sunshine.conf");

            if (File.Exists(layout.Configuration))
            {
                layout.Port = ReadPort(layout.Configuration);
                return layout;
            }

            int port = desiredPort > 0 ? desiredPort : 0;
            if (port == 0 || !Ports.FamilyValid(port)) port = Ports.FindFree(47989, 65514);
            if (port == 0)
            {
                if (!create) return layout;
                throw new IOException("找不到可用的串流端口段，请先关闭占用 47989 附近的程序。");
            }
            layout.Port = port;
            if (!create) return layout;

            Directory.CreateDirectory(directory);
            File.WriteAllText(layout.Configuration, BuildConfiguration(directory, port), new UTF8Encoding(false));
            string apps = Path.Combine(directory, "apps.json");
            if (!File.Exists(apps))
                File.WriteAllText(apps, "{\"env\":{},\"apps\":[{\"name\":\"Desktop\",\"image-path\":\"desktop.png\",\"prep-cmd\":[]}]}", new UTF8Encoding(false));
            Log.Write("已创建独立串流配置：" + layout.Configuration + "（基准端口 " + port + "）");
            return layout;
        }

        private static string BuildConfiguration(string directory, int port)
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("# cdesk 桌面分身专用 Sunshine 配置，与主桌面的 Sunshine 互不影响。");
            text.AppendLine("sunshine_name = " + Environment.MachineName + " cdesk");
            text.AppendLine("port = " + port.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("capture = " + CaptureBackend());
            text.AppendLine("dd_configuration_option = disabled");
            text.AppendLine("isolated_virtual_display_option = disabled");
            text.AppendLine("install_steam_audio_drivers = disabled");
            text.AppendLine("upnp = disabled");
            // 网页端需要从别的机器访问（浏览器在控制台，Sunshine 在分身里，跨机就是跨源），
            // 而 Sunshine 默认只放行 127.0.0.1/localhost 这些同源地址，跨机 POST 会报
            // "The request was blocked by CSRF protection"。把本机所有地址都列进去。
            // 注册账号不必走网页端（`cdesk sun creds`），但配对时要在这里填 PIN。
            text.AppendLine("origin_web_ui_allowed = lan");
            // 必须是**一行列表**的写法。实测重复写多行同名键只认最后一行
            // （写满 5 个地址，日志照样报 "CSRF protection blocked request from origin"）。
            StringBuilder origins = new StringBuilder("csrf_allowed_origins = [");
            bool first = true;
            foreach (string origin in WebOrigins(port))
            {
                if (!first) origins.Append(", ");
                origins.Append("\"https://").Append(origin).Append(':')
                       .Append((port + 1).ToString(CultureInfo.InvariantCulture)).Append('"');
                first = false;
            }
            origins.Append(']');
            text.AppendLine(origins.ToString());
            string[] keys = { "file_state", "credentials_file", "pkey", "cert", "file_apps", "log_path" };
            string[] files = { "sunshine_state.json", "credentials.json", "private-key.pem", "certificate.pem", "apps.json", "sunshine.log" };
            for (int i = 0; i < keys.Length; i++)
                text.AppendLine(keys[i] + " = " + Path.Combine(directory, files[i]));
            return text.ToString();
        }

        /// <summary>
        /// 给用户点的网页端地址。端口会随占用情况自动避让，所以不能让人记数字——
        /// 每次都在输出里给出完整 URL（用一个局域网 IP，方便从别的机器打开）。
        /// </summary>
        internal static string WebUrl(int basePort)
        {
            return "https://" + PreferredAddress() + ":" + (basePort + 1).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 选一个"给别人用"的本机地址。规则（按用户要求）：
        ///   1) 站点本地地址（192.168/16、10/8、172.16/12）最优先；
        ///   2) 其次是**接在默认网关上的**网卡（VPN 虚拟网卡通常没有默认网关）；
        ///   3) 最后才考虑其他地址。
        ///
        /// 背景：165 上第一次非回环地址取到的是 VPN 网卡 10.8.0.1，打印出来的网页端地址
        /// 根本连不上。所以这里按"网卡类型 + 有没有网关 + 是不是私网"打分，而不是取第一个。
        /// </summary>
        internal static string PreferredAddress()
        {
            string best = null;
            int bestScore = int.MinValue;
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface nic
                         in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;

                    System.Net.NetworkInformation.IPInterfaceProperties properties = nic.GetIPProperties();
                    bool hasGateway = false;
                    foreach (System.Net.NetworkInformation.GatewayIPAddressInformation gateway in properties.GatewayAddresses)
                    {
                        if (gateway.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                            && !gateway.Address.Equals(IPAddress.Any))
                        {
                            hasGateway = true;
                            break;
                        }
                    }

                    string nicName = (nic.Name ?? "").ToLowerInvariant();
                    // 虚拟网卡/隧道（ZeroTier、Tailscale、OpenVPN、WireGuard、Hyper-V…）虽然也常带
                    // 10/8 这种"站点本地"地址，但那是别人用不了的地址——必须给它们扣分，
                    // 否则 180 / 101 打印出来的都是 ZeroTier 地址（实测过）。
                    bool looksVirtual = nicName.Contains("vpn") || nicName.Contains("tap") || nicName.Contains("tun")
                                        || nicName.Contains("wintun") || nicName.Contains("vethernet")
                                        || nicName.Contains("zerotier") || nicName.Contains("tailscale")
                                        || nicName.Contains("wireguard") || nicName.Contains("openvpn")
                                        || nicName.Contains("hamachi") || nicName.Contains("radmin")
                                        || nicName.Contains("hyper-v") || nicName.Contains("vmware")
                                        || nicName.Contains("virtualbox") || nicName.Contains("docker")
                                        || nicName.Contains("bluetooth")
                                        || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel
                                        || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ppp;

                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation address in properties.UnicastAddresses)
                    {
                        if (address.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(address.Address)) continue;
                        string text = address.Address.ToString();
                        if (text.StartsWith("169.254.", StringComparison.Ordinal)) continue;   // 自动专用地址

                        int score = 0;
                        if (IsSiteLocal(address.Address)) score += 100;
                        if (hasGateway) score += 50;
                        if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet
                            || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) score += 30;
                        if (looksVirtual) score -= 80;

                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = text;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 取不到就用回环地址。
            }
            return best ?? "127.0.0.1";
        }

        private static bool IsSiteLocal(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            if (bytes.Length != 4) return false;
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            return false;
        }
        /// <summary>
        /// 网页端可能被用到的本机地址：回环、本机名、所有 IPv4。
        /// 用于生成 csrf_allowed_origins，免得从别的机器打开时被 CSRF 挡下。
        /// </summary>
        private static IEnumerable<string> WebOrigins(int port)
        {
            List<string> origins = new List<string> { "127.0.0.1", "localhost", Environment.MachineName };
            try
            {
                foreach (IPAddress address in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(address)) continue;
                    string text = address.ToString();
                    if (!origins.Contains(text)) origins.Add(text);
                }
            }
            catch (Exception)
            {
                // 解析本机地址失败就只保留回环，不影响其它配置。
            }
            return origins;
        }

        /// <summary>
        /// 选捕获后端，两个系统上能用的不是同一个：
        ///
        /// * Windows 10（build &lt; 22000）的 RDP 子会话里 WGC 不被支持
        ///   （`failed to acquire display: [0x80070005]`，启动即失败），只能用 DXGI 桌面复制（ddx）；
        /// * Windows 11 反过来：ddx 启动探测能过，但 Moonlight 一连就 503
        ///   （`Failed to initialize video capture/encoding. Is a display connected and turned on?`），
        ///   而 WGC 可用 —— Annex 在 Win11 上用的一直是 wgc。
        ///
        /// 所以按系统版本选，并且允许用 `cdesk config set sunshine.capture wgc|ddx` 覆盖。
        /// </summary>
        private static string CaptureBackend()
        {
            string configured = Config.Load().Get(Config.KeySunshineCapture, "");
            if (!string.IsNullOrEmpty(configured)) return configured;
            return Native.OsBuild() >= 22000 ? "wgc" : "ddx";
        }

        internal static int ReadPort(string configuration)
        {
            foreach (string raw in File.ReadAllLines(configuration, Encoding.UTF8))
            {
                string line = raw;
                int comment = line.IndexOf('#');
                if (comment >= 0) line = line.Substring(0, comment);
                line = line.Trim();
                int sep = line.IndexOf('=');
                if (sep <= 0) continue;
                if (!string.Equals(line.Substring(0, sep).Trim(), "port", StringComparison.OrdinalIgnoreCase)) continue;
                int port;
                if (int.TryParse(line.Substring(sep + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
                    && Ports.FamilyValid(port)) return port;
            }
            return 47989;
        }
    }

    /// <summary>
    /// Sunshine 进程的查找、启动与状态判断。
    ///
    /// 这段逻辑同时被两边调用：守护进程（主会话）用来查询，子会话助手用真实启动。
    /// 所有「是不是同一个进程」的判断都同时校验 会话号 + 完整路径，
    /// 否则主桌面上那台 Sunshine 会被误认为分身的串流端，导致「看起来在跑其实没起来」。
    /// </summary>
    internal static class Sunshine
    {
        internal static readonly string[] CandidateNames =
        {
            "sunshine.exe"
        };

        /// <summary>按「显式配置 → 程序目录 → 常见安装位置」的顺序找 sunshine.exe。</summary>
        internal static string Locate(string configured)
        {
            List<string> candidates = new List<string>();
            if (!string.IsNullOrEmpty(configured)) candidates.Add(configured);
            candidates.Add(Path.Combine(Paths.InstallRoot, "Sunshine", "sunshine.exe"));
            candidates.Add(Path.Combine(Paths.InstallRoot, "Sunshine", "Sunshine", "sunshine.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sunshine", "sunshine.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LizardByte", "Sunshine", "sunshine.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Sunshine", "sunshine.exe"));

            foreach (string candidate in candidates)
            {
                try
                {
                    if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch (Exception)
                {
                    // 路径非法就跳过，继续看下一个。
                }
            }
            return null;
        }

        internal static IEnumerable<Process> Processes()
        {
            return Process.GetProcessesByName("sunshine");
        }

        /// <summary>
        /// 当前进程所在会话里、指定路径的 Sunshine 进程。返回 null 表示没跑。
        /// </summary>
        internal static Process FindInCurrentSession(string executable)
        {
            int session = Native.CurrentSessionId;
            foreach (Process process in Processes())
            {
                bool ours = false;
                try
                {
                    if (process.SessionId != session) continue;
                    string path = Native.ProcessPath((uint)process.Id);
                    ours = path != null && string.Equals(path, executable, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception)
                {
                    // 进程刚退出或无权查询，跳过。
                }
                if (ours) return process;
                process.Dispose();
            }
            return null;
        }

        /// <summary>判断本会话里的 Sunshine 状态；只看本会话，避免与主桌面的实例混淆。</summary>
        internal static HostStatus Inspect(string executable, string configuration)
        {
            HostStatus status = new HostStatus();
            status.Executable = executable ?? "";
            status.Configuration = configuration ?? "";

            if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
            {
                status.State = HostState.Missing;
                status.Message = "此处未安装 Sunshine。把便携版解压到程序目录的 Sunshine\\ 下，或安装官方版。";
                return status;
            }

            int port;
            try
            {
                port = string.IsNullOrEmpty(configuration) || !File.Exists(configuration)
                    ? 47989
                    : SunshineLayout.ReadPort(configuration);
            }
            catch (Exception ex)
            {
                status.State = HostState.Error;
                status.Message = "读取串流配置失败：" + ex.Message;
                return status;
            }
            status.Port = port;

            Process running = FindInCurrentSession(executable);
            if (running != null)
            {
                running.Dispose();
                if (Ports.Listening(port + 1))
                {
                    // 进程活着、网页端也开着，不代表能出画面：RDP 子会话里抓屏可能整个失败，
                    // 那种情况下 Moonlight 一连就是 503。这里读它自己的日志来判断。
                    string failure = CaptureFailure(configuration);
                    if (failure != null)
                    {
                        status.State = HostState.Error;
                        status.Message = "Sunshine 在跑但抓不到画面（Moonlight 会报 503）：" + failure;
                        return status;
                    }
                    status.State = HostState.Running;
                    status.Message = "Sunshine 正在桌面分身中运行，网页端与配对已就绪。";
                }
                else
                {
                    status.State = HostState.Starting;
                    status.Message = "Sunshine 进程已起来，编码器还在探测（约半分钟），网页端暂时打不开。";
                }
                return status;
            }

            status.State = HostState.Stopped;
            status.Message = "桌面分身中的 Sunshine 未启动。用 `cdesk sun start` 拉起。";
            return status;
        }

        /// <summary>
        /// 看 Sunshine 自己的日志，判断这次启动是否"抓屏失败"。
        /// 进程活着、网页端能开，但只要它拿不到显示输出，Moonlight 连接就会 503，
        /// 光看进程状态会被骗过去。
        /// </summary>
        private static string CaptureFailure(string configuration)
        {
            try
            {
                if (string.IsNullOrEmpty(configuration)) return null;
                string directory = Path.GetDirectoryName(configuration);
                if (directory == null) return null;
                string log = Path.Combine(directory, "sunshine.log");
                if (!File.Exists(log)) return null;

                // 只读尾部：日志可能很大，而且我们只关心最近一次启动的结果。
                List<string> lines = new List<string>();
                using (FileStream stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long start = Math.Max(0, stream.Length - 64 * 1024);
                    stream.Seek(start, SeekOrigin.Begin);
                    using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null) lines.Add(line);
                    }
                }

                bool noDisplay = false;
                bool noEncoder = false;
                string evidence = null;
                foreach (string line in lines)
                {
                    if (line.IndexOf("Unable to find display or encoder", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        noDisplay = true;
                        evidence = "日志：Unable to find display or encoder";
                    }
                    else if (line.IndexOf("DuplicateOutput() test failed", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        noEncoder = true;
                        evidence = evidence ?? "日志：DuplicateOutput() test failed（DXGI 桌面复制不可用）";
                    }
                    else if (line.IndexOf("failed to acquire display", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        noEncoder = true;
                        evidence = evidence ?? "日志：failed to acquire display（WGC 取不到显示）";
                    }
                }
                if (noDisplay || noEncoder) return evidence;
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 启动 Sunshine。elevate 三态：
        /// auto = 当前已提权就直接起、否则尝试普通启动；
        /// always = 强制 runas（子会话里无人点 UAC 时会失败，需要系统已配置静默提权）；
        /// never = 绝不提权。
        /// </summary>
        internal static HostStatus Launch(string executable, string configuration, int port, string elevate)
        {
            HostStatus status = Inspect(executable, configuration);
            if (status.State == HostState.Running || status.State == HostState.Starting) return status;
            if (status.State == HostState.Missing)
            {
                status.Message = "找不到 sunshine.exe，无法启动。";
                return status;
            }

            bool useElevation;
            if (string.Equals(elevate, "always", StringComparison.OrdinalIgnoreCase)) useElevation = true;
            else if (string.Equals(elevate, "never", StringComparison.OrdinalIgnoreCase)) useElevation = false;
            else useElevation = false;

            ProcessStartInfo start = new ProcessStartInfo(executable, "\"" + configuration + "\"");
            start.WorkingDirectory = Path.GetDirectoryName(executable);
            start.UseShellExecute = useElevation;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            if (useElevation) start.Verb = "runas";

            try
            {
                using (Process process = Process.Start(start))
                {
                    if (process == null)
                    {
                        status.State = HostState.Error;
                        status.Message = "Windows 没有返回 Sunshine 进程。";
                        return status;
                    }
                    if (process.WaitForExit(1500))
                    {
                        status.State = HostState.Error;
                        status.Message = "Sunshine 启动后立刻退出（退出码 " + process.ExitCode + "），请查看 sunshine.log。";
                        return status;
                    }
                }
                Log.Write("已启动 Sunshine：" + executable + " 配置 " + configuration);
                status.State = HostState.Starting;
                status.Message = "Sunshine 已启动，编码器探测约需半分钟。";
                return status;
            }
            catch (Win32Exception ex)
            {
                status.State = HostState.Error;
                status.Message = ex.NativeErrorCode == Native.ErrorCancelled
                    ? "启动 Sunshine 的提权请求被取消（子会话中无人确认 UAC）。可把 sunshine.elevate 设为 never，或让助手以管理员身份运行。"
                    : "启动 Sunshine 失败：" + ex.Message;
                Log.Write(status.Message);
                return status;
            }
            catch (Exception ex)
            {
                status.State = HostState.Error;
                status.Message = "启动 Sunshine 失败：" + ChildLink.Flatten(ex);
                Log.Write(status.Message);
                return status;
            }
        }
    }
}