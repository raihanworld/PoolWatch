// "Keep it on" (spec section 8): while PoolWatch runs, it puts the token-leak workaround back
// whenever a sample tick finds it off, and logs every change of the live value it sees (with the
// program in front at that moment), so the program that switches it off can be found.
// Also the sign-in time behind the "Starting up" grace of 5.7.
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PoolWatch
{
    // Attempt: a full attempt on a worker thread (direct call, then the debugged child).
    // DirectTry: while waiting, the direct call alone, inline on the tick.
    internal enum KeepAction { None, Attempt, DirectTry }

    // The watcher's state between ticks. Step is a pure function of it and the tick's reading, so
    // the self-test can drive it with value sequences.
    internal sealed class KeepState
    {
        public const int AttemptsBeforeWaiting = 6;
        // While waiting, seconds from one full attempt to the next: 10 after the sixth failed
        // attempt, then 20, then 40, then 60 from then on.
        public static readonly double[] WaitDelays = { 10, 20, 40, 60 };

        public int FailedInRow;
        public bool Waiting;            // Windows refuses the change for now (seen for seconds while a program comes to the front)
        public int WaitAttempts;        // full attempts made while waiting
        public double LastAttemptAt;    // when the last full attempt started
        public double NextAttemptAt;    // while waiting, when the next full attempt is due
        public bool Checking;           // an attempt finished; this tick tells whether it held
        public bool Busy;               // an attempt is running
        public bool SaidWaiting;        // "waiting" logged for this stretch

        // One tick: keepOn = the switch, known = the value could be read, live = the value.
        // Returns Attempt when PoolWatch should make a full attempt now, DirectTry when it should
        // only try the direct call; startedWaiting is true on the tick that starts the waiting (log
        // "waiting" once).
        public KeepAction Step(bool keepOn, bool known, uint live, double now, out bool startedWaiting)
        {
            startedWaiting = false;
            if (!keepOn)
            {
                Reset();
                Checking = false;
                return KeepAction.None;
            }
            if (Busy || !known) return KeepAction.None;
            if (Checking)
            {
                Checking = false;
                if (live != 0)
                {
                    FailedInRow++;
                    if (FailedInRow >= AttemptsBeforeWaiting && !Waiting)
                    {
                        Waiting = true;
                        WaitAttempts = 0;
                        NextAttemptAt = LastAttemptAt + WaitDelays[0];
                        if (!SaidWaiting)
                        {
                            SaidWaiting = true;
                            startedWaiting = true;
                        }
                    }
                }
            }
            if (live == 0)
            {
                // On, by whoever: nothing is holding it off any more.
                Reset();
                return KeepAction.None;
            }
            if (Waiting)
            {
                if (now < NextAttemptAt) return KeepAction.DirectTry;
                WaitAttempts++;
                NextAttemptAt = now + WaitDelays[Math.Min(WaitAttempts, WaitDelays.Length - 1)];
            }
            LastAttemptAt = now;
            Busy = true;
            return KeepAction.Attempt;
        }

        void Reset()
        {
            FailedInRow = 0;
            Waiting = false;
            WaitAttempts = 0;
            SaidWaiting = false;
            RefusalsSeen = 0;
        }

        // Refused full attempts in the log: the first six of a stretch, then at most one every 10
        // minutes, so a long game does not fill the log with "not accepted".
        public const int RefusalsAlwaysLogged = 6;
        public const double RefusalLogEvery = 600;
        public int RefusalsSeen;
        public double LastRefusalLogAt;

        public bool LogRefusal(double now)
        {
            RefusalsSeen++;
            if (RefusalsSeen > RefusalsAlwaysLogged && now - LastRefusalLogAt < RefusalLogEvery) return false;
            LastRefusalLogAt = now;
            return true;
        }

        // The attempt's thread has finished: the next tick checks whether it held.
        public void AttemptDone()
        {
            Busy = false;
            Checking = true;
        }
    }

    // One full attempt to set 0, on a thread of its own: the direct call, then at most one plain
    // child and, only if that fails, one debugged child (Flt.Apply). The switch can be turned off
    // while it runs, so it is checked before each step.
    internal sealed class KeepAttempt
    {
        public uint Before = uint.MaxValue, After = uint.MaxValue;
        public string Method = "";      // the step that set 0: "direct", "child", "debugged-child"; "" if none did
        public bool FoundThere;         // 0 was found already set (by somebody else) before a step
        public volatile bool Cancelled;

        public void Run()
        {
            uint v;
            Before = Flt.TryGet(out v) ? v : uint.MaxValue;
            After = Before;
            if (Cancelled || Before == uint.MaxValue) return;
            if (Before == 0)
            {
                FoundThere = true;
                return;
            }
            Flt.RememberPrevious(Before);
            FltResult r = Flt.Apply(0, Flt.StepDirect, Flt.StepDebuggedChild, delegate { return Cancelled; });
            Method = r.Method;
            FoundThere = r.FoundThere;
            if (r.After != uint.MaxValue) After = r.After;
        }
    }

    // One notification per stretch of waiting (5.18): when the workaround is still off 30 s after the
    // waiting began. A stretch ends when the value is found 0 or Keep it on is switched off.
    internal sealed class OffNotice
    {
        public const double AfterSeconds = 30;
        public double Since = -1;   // when this stretch of waiting began; -1 while not waiting
        public bool Sent;

        public bool Step(bool waiting, bool off, double now)
        {
            if (!waiting)
            {
                Since = -1;
                Sent = false;
                return false;
            }
            if (Since < 0) Since = now;
            if (Sent || !off || now - Since < AfterSeconds) return false;
            Sent = true;
            return true;
        }
    }

    // Section 8, at start: a start that will run the window or the tray makes the direct call
    // before anything else, while this process may still make it. Windows lets a just-started
    // process make the call when whoever started it could, until the person's next key or click
    // or until its window shows; a program settled in the background cannot, nor can its children.
    internal static class FltAtStart
    {
        public static bool Tried;           // the call was made
        public static bool Credited;        // and it changed the value
        public static uint After = uint.MaxValue;

        // null: the plain start.
        public static bool ForMode(string firstArg)
        {
            if (firstArg == null) return true;
            string m = firstArg.ToLowerInvariant();
            return m == "--background" || m == "--tray";
        }

        public static bool ShouldTry(bool keepOn, bool known, uint live, bool otherRunning)
        {
            return keepOn && known && live != 0 && !otherRunning;
        }

        public static void Run()
        {
            try
            {
                uint live;
                bool known = Flt.TryGet(out live);
                if (!known || live == 0) return;
                bool keepOn = Settings.GetInt("ApplyAtSignIn", 0) == 1;
                if (!ShouldTry(keepOn, known, live, OtherRunning())) return;
                FltResult r = Flt.Apply(0, Flt.StepDirect, Flt.StepDirect, null);
                Tried = true;
                Credited = r.Method.Length > 0;
                After = r.After;
                Flt.RememberPrevious(live);
                if (Credited) WorkaroundLog.Write("set by PoolWatch (direct, at start)", live, r.After);
                else if (r.FoundThere) WorkaroundLog.Write("found on", live, r.After);
                else WorkaroundLog.Write("not accepted (at start)", live, r.After);
            }
            catch (Exception)
            {
            }
        }

        // A second launch does nothing here: the running PoolWatch keeps it on.
        static bool OtherRunning()
        {
            try
            {
                Mutex m;
                if (!Mutex.TryOpenExisting(AppMode.WindowMutex, out m)) return false;
                m.Dispose();
                return true;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }

    internal static class WorkaroundLog
    {
        public const int Limit = 64 * 1024;
        static readonly object gate = new object();

        public static string FilePath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoolWatch",
                                    AppMode.Test ? "workaround.test.log" : "workaround.log");
            }
        }

        // `{local time} {what}; live {before} -> {after}; foreground: {process}`
        public static string Line(DateTime local, string what, string before, string after, string foreground)
        {
            return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + what + "; live " + before + " -> " +
                   after + "; foreground: " + foreground;
        }

        public static string Value(uint v)
        {
            return v == uint.MaxValue ? "unknown" : v.ToString(CultureInfo.InvariantCulture);
        }

        public static void Write(string what, uint before, uint after)
        {
            Write(what, Value(before), Value(after));
        }

        public static void Write(string what, string before, string after)
        {
            try
            {
                string line = Line(DateTime.Now, what, before, after, Foreground.Name());
                lock (gate)
                {
                    string path = FilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (File.Exists(path) && new FileInfo(path).Length > Limit)
                        File.WriteAllText(path, Bound(File.ReadAllText(path)), new UTF8Encoding(false));
                    File.AppendAllText(path, line + "\r\n", new UTF8Encoding(false));
                }
            }
            catch (Exception)
            {
            }
        }

        // Keeps the newer half once the log passes the limit (as the helper log does).
        public static string Bound(string text)
        {
            return text != null && text.Length > Limit ? HelperLog.KeepNewerHalf(text) : (text ?? "");
        }
    }

    // The program whose window is in front, by name (or by process id when the name cannot be read,
    // as for protected processes). Only asked when a log line is written.
    internal static class Foreground
    {
        const uint QueryLimitedInformation = 0x1000;

        public static string Name()
        {
            try
            {
                IntPtr w = GetForegroundWindow();
                if (w == IntPtr.Zero) return "none";
                uint pid;
                GetWindowThreadProcessId(w, out pid);
                IntPtr h = OpenProcess(QueryLimitedInformation, false, pid);
                if (h == IntPtr.Zero) return "pid " + pid;
                try
                {
                    StringBuilder sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    if (!QueryFullProcessImageNameW(h, 0, sb, ref size)) return "pid " + pid;
                    return Path.GetFileName(sb.ToString()) + " (pid " + pid + ")";
                }
                finally
                {
                    CloseHandle(h);
                }
            }
            catch (Exception)
            {
                return "unknown";
            }
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    }

    // When the owner signed in (5.7): for ten minutes after that the token readout is not judged.
    internal static class SignIn
    {
        public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

        public static bool StartingUp(DateTime signedIn, DateTime now)
        {
            return now - signedIn < Grace;
        }

        // WTSQuerySessionInformationW(current session, WTSSessionInfo).LogonTime; if that fails,
        // the time Windows started.
        public static DateTime Time()
        {
            try
            {
                IntPtr buffer;
                int bytes;
                if (WTSQuerySessionInformationW(IntPtr.Zero, -1, WtsSessionInfo, out buffer, out bytes) && buffer != IntPtr.Zero)
                {
                    try
                    {
                        if (bytes >= LogonTimeOffset + 8)
                        {
                            long ft = Marshal.ReadInt64(buffer, LogonTimeOffset);
                            if (ft > 0) return DateTime.FromFileTimeUtc(ft).ToLocalTime();
                        }
                    }
                    finally
                    {
                        WTSFreeMemory(buffer);
                    }
                }
            }
            catch (Exception)
            {
            }
            return BootTime();
        }

        public static DateTime BootTime()
        {
            return DateTime.Now - TimeSpan.FromMilliseconds(GetTickCount64());
        }

        // WTSINFOW: State, SessionId, six byte/frame counters (4 bytes each), WinStationName[32],
        // Domain[17], UserName[21] (UTF-16), then ConnectTime, DisconnectTime, LastInputTime,
        // LogonTime, CurrentTime as 8-byte FILETIMEs aligned to 8.
        public const int LogonTimeOffset = 200, CurrentTimeOffset = 208;
        const int WtsSessionInfo = 24;

        // The session's own clock from the same structure, for the self-test's layout check.
        public static DateTime SessionCurrentTime()
        {
            IntPtr buffer;
            int bytes;
            if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, WtsSessionInfo, out buffer, out bytes) || buffer == IntPtr.Zero)
                return DateTime.MinValue;
            try
            {
                if (bytes < CurrentTimeOffset + 8) return DateTime.MinValue;
                return DateTime.FromFileTimeUtc(Marshal.ReadInt64(buffer, CurrentTimeOffset)).ToLocalTime();
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr memory);

        [DllImport("kernel32.dll")]
        static extern ulong GetTickCount64();
    }
}
