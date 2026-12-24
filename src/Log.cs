using System;
using System.IO;
using System.Text;

namespace PadHop
{
    /// <summary>%LOCALAPPDATA%\PadHop\padhop.log. 256KB를 넘으면 한 번만 넘겨 둔다. 누른 키와 글자는 남기지 않는다.</summary>
    internal static class Log
    {
        private static readonly object Gate = new object();
        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PadHop");
        public static readonly string FilePath = Path.Combine(Dir, "padhop.log");

        public static void Write(string text)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Dir);
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 256 * 1024)
                    {
                        File.Copy(FilePath, FilePath + ".1", true);
                        File.WriteAllText(FilePath, "");
                    }
                    File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {text}{Environment.NewLine}", Encoding.UTF8);
                }
            }
            catch { }
        }
    }
}
