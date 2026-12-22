using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CDesk
{
    /// <summary>
    /// 键值配置，落在 data\config.txt。故意不做强类型序列化：这里只有十来项，
    /// 文本文件便于人眼检查与故障排查，也不会因为多一个字段就整体读不出来。
    /// </summary>
    internal sealed class Config
    {
        internal const string KeyUser = "user";
        internal const string KeyKeepAwake = "keepAwake";
        internal const string KeyAutoStream = "autoStream";
        internal const string KeySize = "size";
        internal const string KeyTimeout = "timeout";
        internal const string KeySunshineExe = "sunshine.exe";
        internal const string KeySunshinePort = "sunshine.port";
        internal const string KeySunshineElevate = "sunshine.elevate";
        internal const string KeySunshinePin = "sunshine.pin";
        internal const string KeySunshineCapture = "sunshine.capture";
        internal const string KeyRustDeskPort = "rd.port";
        internal const string KeyAudioMode = "audio.mode";
        internal const string KeyRustDeskExe = "rd.exe";

        private readonly Dictionary<string, string> _values =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal static Config Load()
        {
            Config config = new Config();
            try
            {
                if (File.Exists(Paths.ConfigFile))
                {
                    foreach (string raw in File.ReadAllLines(Paths.ConfigFile, Encoding.UTF8))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line[0] == '#') continue;
                        int sep = line.IndexOf('=');
                        if (sep <= 0) continue;
                        config._values[line.Substring(0, sep).Trim()] = line.Substring(sep + 1).Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("读取配置失败，使用默认值：" + ex.Message);
            }
            return config;
        }

        internal void Save()
        {
            try
            {
                Directory.CreateDirectory(Paths.DataDirectory);
                StringBuilder text = new StringBuilder();
                text.AppendLine("# cdesk 配置。install 时写入默认值，之后可直接编辑或用 `cdesk config set` 修改。");
                foreach (KeyValuePair<string, string> pair in _values)
                    text.AppendLine(pair.Key + " = " + pair.Value);
                File.WriteAllText(Paths.ConfigFile, text.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Write("写配置失败：" + ex.Message);
                throw;
            }
        }

        internal string Get(string key)
        {
            string value;
            return _values.TryGetValue(key, out value) ? value : null;
        }

        internal string Get(string key, string fallback)
        {
            string value = Get(key);
            return string.IsNullOrEmpty(value) ? fallback : value;
        }

        internal int GetInt(string key, int fallback)
        {
            int value;
            return int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        internal void Set(string key, string value)
        {
            if (value == null) _values.Remove(key);
            else _values[key] = value;
        }

        /// <summary>桌面分辨率。写成 WxH，非法值回落到 2560x1440。</summary>
        internal void GetSize(out int width, out int height)
        {
            width = 2560;
            height = 1440;
            string text = Get(KeySize);
            if (string.IsNullOrEmpty(text)) return;
            string[] parts = text.ToLowerInvariant().Split('x');
            int w, h;
            if (parts.Length == 2
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out w)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out h)
                && w >= 640 && w <= 8192 && h >= 480 && h <= 8192)
            {
                width = w;
                height = h;
            }
        }

        internal void SetSize(int width, int height)
        {
            Set(KeySize, width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// 目标账户：配置为空表示当前账户（与主桌面同一账户）。支持 "wu2" 或 "机器名\wu2"。
        /// </summary>
        internal string TargetUser
        {
            get
            {
                string user = Get(KeyUser);
                if (string.IsNullOrEmpty(user)) return Environment.UserName;
                int sep = user.LastIndexOfAny(new[] { '\\', '/' });
                return sep >= 0 ? user.Substring(sep + 1) : user;
            }
        }

        /// <summary>写成 "机器名\账户" 形式，RDP 控件的 UserName 需要它。</summary>
        internal string TargetAccount
        {
            get { return Environment.MachineName + "\\" + TargetUser; }
        }

        internal bool CrossAccount
        {
            get { return !string.Equals(TargetUser, Environment.UserName, StringComparison.OrdinalIgnoreCase); }
        }

        /// <summary>把常用项补齐（install 与首次运行时调用），不覆盖已有值。</summary>
        internal void EnsureDefaults()
        {
            if (Get(KeySize) == null) Set(KeySize, "2560x1440");
            if (Get(KeyTimeout) == null) Set(KeyTimeout, "90");
            if (Get(KeySunshinePort) == null) Set(KeySunshinePort, "47989");
            if (Get(KeySunshineElevate) == null) Set(KeySunshineElevate, "auto");
            if (Get(KeySunshinePin) == null) Set(KeySunshinePin, "stdin");
            if (Get(KeyRustDeskPort) == null) Set(KeyRustDeskPort, "21120");
        // 静音是本项目的默认项（BGI 的桌面分身静音），代价见文档：串流也会没有声音。
        if (Get(KeyAudioMode) == null) Set(KeyAudioMode, "stream");
        if (Get(KeyKeepAwake) == null) Set(KeyKeepAwake, "system");
        if (Get(KeyAutoStream) == null) Set(KeyAutoStream, "on");
        }
    }

    /// <summary>
    /// 登录密码保管。用 DPAPI（CurrentUser）加密后写 data\cred.bin，
    /// 因此只有本机本账户能解开；换机或换账户会自动失效并重新询问。
    /// </summary>
    internal static class CredentialStore
    {
        /// <summary>读取已保存的密码；没有或解不开时返回 null。</summary>
        internal static string Load(string user)
        {
            try
            {
                if (!File.Exists(Paths.CredentialFile)) return null;
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(Paths.CredentialFile), null, DataProtectionScope.CurrentUser);
                string text = Encoding.UTF8.GetString(plain);
                string[] lines = text.Split(new[] { '\n' }, 2);
                if (lines.Length != 2) return null;
                // 换了目标账户就不能再拿旧密码去试，避免把账户试锁。
                if (!string.Equals(lines[0].Trim(), user, StringComparison.OrdinalIgnoreCase)) return null;
                return lines[1];
            }
            catch (Exception ex)
            {
                Log.Write("读取已保存密码失败：" + ex.Message);
                return null;
            }
        }

        internal static void Save(string user, string password)
        {
            try
            {
                Directory.CreateDirectory(Paths.DataDirectory);
                byte[] plain = Encoding.UTF8.GetBytes(user + "\n" + password);
                File.WriteAllBytes(Paths.CredentialFile, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
                Log.Write("已保存 " + user + " 的登录密码（DPAPI 加密）");
            }
            catch (Exception ex)
            {
                Log.Write("保存密码失败：" + ex.Message);
            }
        }

        internal static bool Clear()
        {
            try
            {
                File.Delete(Paths.CredentialFile);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("删除已保存密码失败：" + ex.Message);
                return false;
            }
        }
    }
}