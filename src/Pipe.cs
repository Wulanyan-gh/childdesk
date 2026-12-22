using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;

namespace CDesk
{
    /// <summary>
    /// 命令行与守护进程、守护进程与子会话助手之间的消息。
    ///
    /// 报文用「行」表示：第一行是命令字，第二行是 ok/err，之后每行一个 key=value（值做百分号转义）。
    /// 这样既能传多行文本（错误详情），又不用引入 JSON 依赖。
    /// </summary>
    internal sealed class Message
    {
        private const string EscapedPercent = "%25";
        private const string EscapedNewline = "%0A";
        private const string EscapedCarriageReturn = "%0D";
        private const string EscapedEquals = "%3D";

        internal string Command = "";
        internal bool Ok = true;
        internal string Error = "";
        internal readonly Dictionary<string, string> Fields =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        internal Message() { }

        internal Message(string command)
        {
            Command = command ?? "";
        }

        internal string Get(string key)
        {
            string value;
            return Fields.TryGetValue(key, out value) ? value : null;
        }

        internal string Get(string key, string fallback)
        {
            string value = Get(key);
            return value == null ? fallback : value;
        }

        internal int GetInt(string key, int fallback)
        {
            int value;
            return int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        internal bool GetBool(string key)
        {
            string value = Get(key);
            return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        internal Message Set(string key, string value)
        {
            Fields[key] = value ?? "";
            return this;
        }

        internal Message Set(string key, int value)
        {
            Fields[key] = value.ToString(CultureInfo.InvariantCulture);
            return this;
        }

        internal Message Set(string key, bool value)
        {
            Fields[key] = value ? "1" : "0";
            return this;
        }

        internal static Message Fail(string command, string error)
        {
            Message message = new Message(command);
            message.Ok = false;
            message.Error = error ?? "";
            return message;
        }

        internal byte[] Encode()
        {
            StringBuilder text = new StringBuilder();
            text.Append(Command).Append('\n');
            text.Append(Ok ? "ok" : "err").Append('\n');
            if (!Ok) text.Append("error=").Append(Escape(Error)).Append('\n');
            foreach (KeyValuePair<string, string> pair in Fields)
                text.Append(pair.Key).Append('=').Append(Escape(pair.Value)).Append('\n');
            return new UTF8Encoding(false).GetBytes(text.ToString());
        }

        internal static Message Decode(byte[] payload)
        {
            string text = new UTF8Encoding(false, true).GetString(payload);
            string[] lines = text.Split('\n');
            if (lines.Length < 2) throw new InvalidDataException("报文格式不正确。");
            Message message = new Message(lines[0].Trim());
            message.Ok = lines[1].Trim() == "ok";
            for (int i = 2; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                int sep = line.IndexOf('=');
                if (sep <= 0) continue;
                string key = line.Substring(0, sep);
                string value = Unescape(line.Substring(sep + 1));
                if (string.Equals(key, "error", StringComparison.OrdinalIgnoreCase)) message.Error = value;
                else message.Fields[key] = value;
            }
            return message;
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace("%", EscapedPercent)
                        .Replace("\r", EscapedCarriageReturn)
                        .Replace("\n", EscapedNewline)
                        .Replace("=", EscapedEquals);
        }

        private static string Unescape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Replace(EscapedCarriageReturn, "\r")
                        .Replace(EscapedNewline, "\n")
                        .Replace(EscapedEquals, "=")
                        .Replace(EscapedPercent, "%");
        }
    }

    /// <summary>
    /// 命名管道上的定长帧：4 字节小端长度 + UTF-8 正文。
    /// 每一帧都必须有长度上限，否则对端异常时会把内存读爆。
    /// </summary>
    internal static class Frame
    {
        internal const int MaxBytes = 64 * 1024;

        internal static void Write(Stream stream, Message message, int timeoutMs)
        {
            byte[] body = message.Encode();
            if (body.Length > MaxBytes) throw new InvalidDataException("报文太大。");
            byte[] packet = new byte[body.Length + 4];
            Buffer.BlockCopy(BitConverter.GetBytes(body.Length), 0, packet, 0, 4);
            Buffer.BlockCopy(body, 0, packet, 4, body.Length);
            Task write = stream.WriteAsync(packet, 0, packet.Length);
            if (!write.Wait(timeoutMs)) throw new TimeoutException("写管道超时。");
        }

        internal static Message Read(Stream stream, int timeoutMs)
        {
            byte[] header = ReadExact(stream, 4, timeoutMs);
            int length = BitConverter.ToInt32(header, 0);
            if (length <= 0 || length > MaxBytes) throw new InvalidDataException("报文长度不合法。");
            return Message.Decode(ReadExact(stream, length, timeoutMs));
        }

        private static byte[] ReadExact(Stream stream, int count, int timeoutMs)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                Task<int> read = stream.ReadAsync(buffer, offset, count - offset);
                if (!read.Wait(timeoutMs)) throw new TimeoutException("读管道超时。");
                int got = read.Result;
                if (got <= 0) throw new EndOfStreamException("对端已关闭管道。");
                offset += got;
            }
            return buffer;
        }
    }

    /// <summary>
    /// 管道命名与创建。
    ///
    /// 主桌面进程与子会话进程属于不同 Windows 会话（跨账户时还属于不同用户），
    /// 双方必须在不通信的前提下算出同一个管道名，因此名字由三样东西决定：
    /// 程序目录指纹、目标账户 SID、会话号。这样两份 cdesk 副本互不干扰。
    /// </summary>
    internal static class Pipes
    {
        internal static string ControlName()
        {
            return "cdesk.ctl." + Native.CurrentUserSid + "." + Paths.RootDigest;
        }

        internal static string AgentName(string sid, uint sessionId)
        {
            return "cdesk.agent." + sid + "." + sessionId.ToString(CultureInfo.InvariantCulture) + "." + Paths.RootDigest;
        }

        /// <summary>
        /// 控制管道只给"本机已登录用户"：命令行与守护进程永远是同一个账户
        /// （UAC 提权不换用户），但两者的**完整性级别**不同——守护进程是管理员权限，
        /// 命令行常常是普通权限。
        ///
        /// 这里除了给用户 SID 完全控制，还额外放行 Authenticated Users 与 INTERACTIVE，
        /// 这样即使两边的令牌在某个 SID 上对不上（例如 Microsoft 账户、受限令牌），
        /// 同机同用户也不会被挡在门外；网络侧仍然显式拒绝。
        /// </summary>
        internal static PipeSecurity ControlSecurity()
        {
            PipeSecurity security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
            security.SetOwner(user);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.Read | PipeAccessRights.Write | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                PipeAccessRights.Read | PipeAccessRights.Write | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
            return security;
        }

        /// <summary>
        /// 助手管道：所有者是子会话账户自己；主桌面账户可能是另一个用户，
        /// 因此额外放行「本地交互」这个已知 SID（只读/写/新建实例）。远程与网络仍然拒绝。
        /// </summary>
        internal static PipeSecurity AgentSecurity(SecurityIdentifier owner)
        {
            PipeSecurity security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(owner);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                PipeAccessRights.Read | PipeAccessRights.Write | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
            return security;
        }

        /// <summary>连一次管道并收发一条消息；连不上就抛异常，由调用方给出人话提示。</summary>
        internal static Message Call(string pipeName, Message request, int connectMs, int timeoutMs)
        {
            using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName,
                       PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                pipe.Connect(connectMs);
                Frame.Write(pipe, request, timeoutMs);
                return Frame.Read(pipe, timeoutMs);
            }
        }

        /// <summary>
        /// 管道是否有人监听（不真正收发），用于判断守护进程/助手是否在跑。
        ///
        /// 这里必须先查命名空间再连接：<c>NamedPipeClientStream.Connect(timeout)</c> 在等待
        /// 超时后抛的是 TimeoutException，**管道根本不存在时也一样**，
        /// 于是"没在跑"和"在跑但卡住"会被判成同一件事。
        /// 枚举 \\.\pipe\ 才能把两者分开。
        /// </summary>
        internal static bool Exists(string pipeName, int connectMs)
        {
            string error;
            return Exists(pipeName, connectMs, out error);
        }

        internal static bool Exists(string pipeName, int connectMs, out string error)
        {
            error = null;
            if (!PipeNamed(pipeName)) return false;   // 连名字都没有：确实没在跑

            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName,
                           PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(connectMs);
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ChildLink.Flatten(ex);
                return false;
            }
        }

        /// <summary>命名空间里是否存在这个名字的管道。</summary>
        private static bool PipeNamed(string pipeName)
        {
            try
            {
                foreach (string path in System.IO.Directory.GetFiles(@"\\.\pipe\"))
                {
                    if (string.Equals(System.IO.Path.GetFileName(path), pipeName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            catch (Exception)
            {
                // 枚举失败（权限等）时不要武断地说"没在跑"，交给后面的连接去判断。
                return true;
            }
        }
    }
}