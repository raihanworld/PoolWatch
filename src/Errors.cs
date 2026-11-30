// Unexpected errors (spec 5.15): never a dialog, in any mode. They are appended to
// %LOCALAPPDATA%\PoolWatch\error.log (error.test.log in test mode); the window says so on its
// status line and carries on, a helper mode exits with a non-zero code.
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace PoolWatch
{
    internal static class ErrorLog
    {
        public const int ExitCode = 3;
        const int Limit = 256 * 1024;
        static readonly object gate = new object();
        static string lastKey;
        static DateTime lastTime;

        public static string Mode = "window";

        public static string FilePath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoolWatch",
                                    AppMode.Test ? "error.test.log" : "error.log");
            }
        }

        // Appends one entry. The same error repeating within a minute is written once, so an error
        // in a paint cannot fill the disk.
        public static void Write(string where, object error)
        {
            try
            {
                Exception ex = error as Exception;
                string text = ex != null ? ex.ToString() : (error == null ? "(no details)" : error.ToString());
                string key = where + "|" + (ex != null ? ex.GetType().FullName + ex.Message : text);
                lock (gate)
                {
                    DateTime now = DateTime.Now;
                    if (key == lastKey && (now - lastTime).TotalSeconds < 60) return;
                    lastKey = key;
                    lastTime = now;
                    int pid;
                    using (Process p = Process.GetCurrentProcess()) pid = p.Id;
                    string path = FilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    StringBuilder sb = new StringBuilder();
                    sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture))
                      .Append(" [").Append(pid).Append("] ").Append(Mode).Append(", ").Append(where).Append(": ")
                      .Append(text.Replace("\r\n", "\n").Replace("\n", "\r\n    ")).Append("\r\n");
                    if (File.Exists(path) && new FileInfo(path).Length > Limit)
                        File.WriteAllText(path, HelperLog.KeepNewerHalf(File.ReadAllText(path)), new UTF8Encoding(false));
                    File.AppendAllText(path, sb.ToString(), new UTF8Encoding(false));
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
