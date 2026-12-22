using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace CDesk
{
    /// <summary>
    /// 极简日志：追加到 data\cdesk.log，超过 2 MB 就把旧文件改名保留一份。
    /// 守护进程、子会话助手、命令行都写同一个文件，排查时按时间戳看即可。
    /// </summary>
    internal static class Log
    {
        private static readonly object Gate = new object();
        private const long MaxBytes = 2 * 1024 * 1024;

        internal static string Path { get { return Paths.LogFile; } }

        internal static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Paths.DataDirectory);
                    FileInfo file = new FileInfo(Path);
                    if (file.Exists && file.Length > MaxBytes)
                    {
                        string old = Path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(Path, old);
                    }
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                                  + " [" + System.Diagnostics.Process.GetCurrentProcess().Id + ":" + Native.CurrentSessionId + "] "
                                  + message + Environment.NewLine;
                    File.AppendAllText(Path, line, new UTF8Encoding(false));
                }
            }
            catch (Exception)
            {
                // 日志失败不能影响主流程。
            }
        }
    }

    /// <summary>
    /// 所有落盘位置。数据目录固定在程序目录下的 data\，这样主桌面与子会话两个账户
    /// 看到的是同一份文件；跨账户读取靠 install 时授予的目录权限。
    /// </summary>
    internal static class Paths
    {
        private static readonly string Root =
            AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        internal static string InstallRoot { get { return Root; } }
        internal static string Executable { get { return Path.Combine(Root, "cdesk.exe"); } }
        internal static string DataDirectory { get { return Path.Combine(Root, "data"); } }
        internal static string LogFile { get { return Path.Combine(DataDirectory, "cdesk.log"); } }
        internal static string ConfigFile { get { return Path.Combine(DataDirectory, "config.txt"); } }
        /// <summary>守护进程周期性写下的状态快照；命令行连不上管道时读它。</summary>
        internal static string StatusFile { get { return Path.Combine(DataDirectory, "status.txt"); } }
        internal static string CredentialFile { get { return Path.Combine(DataDirectory, "cred.bin"); } }
        internal static string SunshineRoot { get { return Path.Combine(DataDirectory, "sunshine"); } }

        /// <summary>
        /// 管道名里的目录指纹：归一化为大写全路径后取 SHA256 前 20 个十六进制字符。
        /// 同一份程序放在不同目录时，各自的主桌面与子会话仍然各自配对。
        /// </summary>
        internal static string RootDigest
        {
            get
            {
                string normalized = Path.GetFullPath(Root).ToUpperInvariant();
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
                    return BitConverter.ToString(hash).Replace("-", "").Substring(0, 20);
                }
            }
        }

        /// <summary>
        /// 清理旧版本残留（部署时会把旧 exe 改名成 cdesk-old-*.exe，越堆越多）。
        /// 只保留最新的 keep 个，其余删掉；失败静默（可能被占用/没权限）。
        /// </summary>
        internal static void PruneOldBinaries(int keep)
        {
            try
            {
                string[] files = Directory.GetFiles(Root, "cdesk-old*.exe");
                if (files.Length <= keep) return;
                Array.Sort(files, delegate(string a, string b)
                {
                    return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
                });
                for (int i = keep; i < files.Length; i++)
                {
                    try { File.Delete(files[i]); } catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        internal static string ShortDigest(string text)
        {
            using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToUpperInvariant()));
                return BitConverter.ToString(hash).Replace("-", "").Substring(0, 12).ToLowerInvariant();
            }
        }
    }
}