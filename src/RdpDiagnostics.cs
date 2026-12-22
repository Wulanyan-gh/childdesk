using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Text;

namespace CDesk
{
    /// <summary>
    /// 从系统日志里捞出 RDP 连接失败的真实原因。
    ///
    /// RDP ActiveX 只会回报一句通用的「出现了内部错误」，扩展原因还经常是 0。
    /// 真正的理由在 RemoteDesktopServices-RdpCoreTS/Operational 里，例如：
    /// <code>
    /// 'User is not granted access to this connection' in CUMRDPSecurityStreamCallback::AccessCheck
    /// 'this->AccessCheck failed!' in CUMRDPSecurityStreamCallback::AuthorizeClient
    /// 断开连接原因为 4417
    /// </code>
    /// 没有这段，用户和日志都只能看到"内部错误"，完全无法定位。
    /// </summary>
    internal static class RdpDiagnostics
    {
        private const string CoreLog = "Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational";

        /// <summary>
        /// 取最近若干分钟内与失败相关的核心日志行；没有就返回空字符串。
        /// 只挑关键行，避免把几十条常规事件全塞进错误信息。
        /// </summary>
        internal static string RecentFailure(int minutes)
        {
            List<string> lines = new List<string>();
            try
            {
                DateTime since = DateTime.Now.AddMinutes(-Math.Max(1, minutes));
                EventLogQuery query = new EventLogQuery(CoreLog, PathType.LogName,
                    "*[System[TimeCreated[@SystemTime >= '" + since.ToUniversalTime().ToString("o") + "']]]");
                using (EventLogReader reader = new EventLogReader(query))
                {
                    for (EventRecord record = reader.ReadEvent(); record != null; record = reader.ReadEvent())
                    {
                        using (record)
                        {
                            string message = record.FormatDescription() ?? "";
                            foreach (string raw in message.Split('\n'))
                            {
                                string line = raw.Trim();
                                if (line.Length == 0) continue;
                                if (line.IndexOf("AccessCheck", StringComparison.OrdinalIgnoreCase) >= 0
                                    || line.IndexOf("AuthorizeClient", StringComparison.OrdinalIgnoreCase) >= 0
                                    || line.IndexOf("断开连接原因", StringComparison.Ordinal) >= 0
                                    || line.IndexOf("disconnect reason", StringComparison.OrdinalIgnoreCase) >= 0
                                    || line.IndexOf("listener registry key", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    if (!lines.Contains(line)) lines.Add(line);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                return "";   // 日志读不到就不附诊断，不影响主流程。
            }

            if (lines.Count == 0) return "";
            // 只保留最有信息量的几条（末尾是断开原因，放最后便于阅读）
            int take = Math.Min(4, lines.Count);
            StringBuilder text = new StringBuilder();
            text.AppendLine();
            text.AppendLine("系统日志（RdpCoreTS）里的真实原因：");
            for (int i = lines.Count - take; i < lines.Count; i++)
                text.Append("  ").AppendLine(lines[i]);
            return text.ToString();
        }
    }
}