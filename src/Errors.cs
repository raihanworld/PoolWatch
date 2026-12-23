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
                    LogFile.Append(path, sb.ToString(), Limit);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    // Appending to the logs an elevated helper writes too (helper.log, error.log). They lie in a
    // folder every program of the user can change, so before writing, the open file itself must
    // still be {folder}\{name} as asked: a link or junction would have led somewhere else (7.6).
    internal static class LogFile
    {
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        // False when the file is not where it should be; nothing is written then. Past `limit` bytes
        // the older half is dropped. Input and output errors are the caller's.
        public static bool Append(string path, string text, int limit)
        {
            using (FileStream f = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                if (!InPlace(f, path)) return false;
                byte[] add = Utf8.GetBytes(text);
                f.Seek(0, SeekOrigin.End);
                f.Write(add, 0, add.Length);
                if (f.Length <= limit) return true;
                byte[] all = new byte[f.Length];
                f.Seek(0, SeekOrigin.Begin);
                int n = 0;
                while (n < all.Length)
                {
                    int got = f.Read(all, n, all.Length - n);
                    if (got == 0) break;
                    n += got;
                }
                byte[] newer = Utf8.GetBytes(HelperLog.KeepNewerHalf(Utf8.GetString(all, 0, n)));
                f.Seek(0, SeekOrigin.Begin);
                f.Write(newer, 0, newer.Length);
                f.SetLength(newer.Length);
                return true;
            }
        }

        static bool InPlace(FileStream f, string path)
        {
            StringBuilder real = new StringBuilder(1024);
            uint n = Native.GetFinalPathNameByHandleW(f.SafeFileHandle, real, (uint)real.Capacity, 0);
            if (n == 0 || n >= real.Capacity) return false;
            return SamePlace(real.ToString(), path);
        }

        // Pure. The last folder and the name must match; what comes before may differ, because a
        // whole profile can legitimately live behind a junction or on a network share.
        public static bool SamePlace(string real, string asked)
        {
            string tail = "\\" + Path.GetFileName(Path.GetDirectoryName(asked)) + "\\" + Path.GetFileName(asked);
            return real.EndsWith(tail, StringComparison.OrdinalIgnoreCase);
        }
    }
}
