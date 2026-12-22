using System;
using System.IO;
using System.Text;

namespace CDesk
{
    /// <summary>
    /// 输出中继：提权后的子进程把同一份输出既写到自己的控制台，也追加到一个临时文件，
    /// 父进程边等边把文件里的新内容转发出来。
    ///
    /// 没有它的时候，`cdesk up` 提权后会弹出一个新控制台，跑完立刻关闭——
    /// 用户看到的是"命令毫无反应"，出错了也看不到任何提示。
    /// </summary>
    internal static class OutputRelay
    {
        /// <summary>把 Console.Out / Console.Error 接到中继文件上；失败时静默降级。</summary>
        internal static void Attach(string path)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                FileStream stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                StreamWriter file = new StreamWriter(stream, new UTF8Encoding(false));
                file.AutoFlush = true;

                TextWriter originalOut = Console.Out;
                TextWriter originalError = Console.Error;
                Console.SetOut(new TeeWriter(originalOut, file));
                Console.SetError(new TeeWriter(originalError, file));
            }
            catch (Exception)
            {
                // 中继失败不影响命令本身。
            }
        }
    }

    /// <summary>同时写两个目标；第二份用于给父进程转发，不参与任何业务判断。</summary>
    internal sealed class TeeWriter : TextWriter
    {
        private readonly TextWriter _primary;
        private readonly TextWriter _secondary;

        internal TeeWriter(TextWriter primary, TextWriter secondary)
        {
            _primary = primary;
            _secondary = secondary;
        }

        public override Encoding Encoding
        {
            get { return _primary.Encoding; }
        }

        public override void Write(char value)
        {
            _primary.Write(value);
            _secondary.Write(value);
        }

        public override void Write(string value)
        {
            _primary.Write(value);
            _secondary.Write(value);
        }

        public override void WriteLine(string value)
        {
            _primary.WriteLine(value);
            _secondary.WriteLine(value);
        }

        public override void Flush()
        {
            _primary.Flush();
            _secondary.Flush();
        }
    }
}