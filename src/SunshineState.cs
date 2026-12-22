using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CDesk
{
    /// <summary>
    /// 直接读写 Sunshine 的状态文件（sunshine_state.json）。
    ///
    /// 为什么需要：当前 Sunshine 版本（2025.924）在配对成功时会**追加**一条已配对客户端记录，
    /// 而不是替换同一证书的旧记录；同一个客户端证书出现多条时，它的校验函数会判定
    /// "同一证书命中多条 = 不可信"，返回 401 "The client is not authorized"。
    /// 所以启动前要按证书去重（保留第一条），并提供一个手动清空全部记录的命令。
    /// </summary>
    internal static class SunshineState
    {
        /// <summary>从 sunshine.conf 的 file_state 找出状态文件路径；没有就按同目录默认名。</summary>
        internal static string ResolvePath(string configuration)
        {
            try
            {
                if (string.IsNullOrEmpty(configuration)) return null;
                string directory = Path.GetDirectoryName(configuration);
                if (string.IsNullOrEmpty(directory)) return null;
                if (File.Exists(configuration))
                {
                    foreach (string line in File.ReadAllLines(configuration))
                    {
                        string text = line.Trim();
                        if (text.Length == 0 || text.StartsWith("#", StringComparison.Ordinal)) continue;
                        int eq = text.IndexOf('=');
                        if (eq <= 0) continue;
                        if (!string.Equals(text.Substring(0, eq).Trim(), "file_state", StringComparison.OrdinalIgnoreCase)) continue;
                        string value = text.Substring(eq + 1).Trim();
                        if (value.Length > 0) return value;
                    }
                }
                return Path.Combine(directory, "sunshine_state.json");
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string CertKey(object entry)
        {
            try
            {
                Dictionary<string, object> device = entry as Dictionary<string, object>;
                if (device == null || !device.ContainsKey("cert")) return null;
                string cert = device["cert"] as string;
                if (string.IsNullOrEmpty(cert)) return null;
                return cert.Replace(" ", "").Replace("\r", "").Replace("\n", "").Replace("\t", "");
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>按证书去重；返回删掉了几条。</summary>
        internal static int Dedupe(string configuration)
        {
            return Edit(configuration, false);
        }

        /// <summary>清空所有已配对客户端；返回清了几条。</summary>
        internal static int Clear(string configuration)
        {
            return Edit(configuration, true);
        }

        private static int Edit(string configuration, bool clearAll)
        {
            string path = ResolvePath(configuration);
            if (path == null || !File.Exists(path)) return 0;
            try
            {
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> root = serializer.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>;
                if (root == null) return 0;
                Dictionary<string, object> inner = root.ContainsKey("root") ? root["root"] as Dictionary<string, object> : null;
                if (inner == null) return 0;
                object[] devices = inner.ContainsKey("named_devices") ? inner["named_devices"] as object[] : null;
                if (devices == null || devices.Length == 0) return 0;

                List<object> kept = new List<object>();
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                int removed = 0;
                foreach (object device in devices)
                {
                    if (clearAll)
                    {
                        removed++;
                        continue;
                    }
                    string key = CertKey(device);
                    if (string.IsNullOrEmpty(key))
                    {
                        kept.Add(device);
                        continue;
                    }
                    if (seen.Add(key)) kept.Add(device);
                    else removed++;
                }
                if (removed == 0) return 0;
                inner["named_devices"] = kept.ToArray();
                File.WriteAllText(path, serializer.Serialize(root), new UTF8Encoding(false));
                return removed;
            }
            catch (Exception ex)
            {
                Log.Write("改动 Sunshine 状态文件失败：" + ex.Message);
                return 0;
            }
        }
    }
}
