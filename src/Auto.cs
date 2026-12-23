// Automatic runs (spec 7): the schedule settings, the run log, the task's XML, Task Scheduler
// through its COM interface, and the helper modes that the task and the window start.
// Task Scheduler is called late-bound through `dynamic`, so no interop assembly is needed. Every COM
// object is released as soon as it has been read, so a frequent poll leaves nothing behind.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PoolWatch
{
    // The schedule settings of spec 10. The elevated helper reads them too, so anything missing, of
    // the wrong type or out of range is taken as its default (7.6).
    internal sealed class AutoSettings
    {
        public const int MinMinutes = 5, MaxMinutes = 1440, DefaultMinutes = 60;
        public const int DefaultDailyAt = 180;
        public const int MaxSkipMB = 65536, DefaultSkipMB = 4096;

        public bool On;
        public bool Daily;
        public int EveryMinutes = DefaultMinutes;
        public bool ShowHours = true;
        public int DailyAt = DefaultDailyAt;
        public int SkipBelowMB = DefaultSkipMB;
        public bool SkipFullScreen = true;

        public static AutoSettings Load()
        {
            return FromValues(Settings.GetInt("AutoOn", -1), Settings.GetString("AutoMode"),
                              Settings.GetInt("AutoEveryMinutes", -1), Settings.GetString("AutoEveryUnit"),
                              Settings.GetString("AutoDailyAt"), Settings.GetInt("AutoSkipBelowMB", -1),
                              Settings.GetInt("AutoSkipFullScreen", -1));
        }

        // Pure, so the self-test can feed it junk: raw registry values (-1 or null when a value is
        // missing or of the wrong type) to settings.
        public static AutoSettings FromValues(int on, string mode, int everyMinutes, string unit, string dailyAt,
                                              int skipBelowMB, int skipFullScreen)
        {
            AutoSettings s = new AutoSettings();
            s.On = on == 1;
            s.Daily = mode == "daily";
            if (everyMinutes >= MinMinutes && everyMinutes <= MaxMinutes) s.EveryMinutes = everyMinutes;
            // An hours field cannot show a count that is not whole hours.
            s.ShowHours = unit != "m" && s.EveryMinutes % 60 == 0;
            int at;
            if (Words.ParseTime(dailyAt, out at)) s.DailyAt = at;
            if (skipBelowMB >= 0 && skipBelowMB <= MaxSkipMB) s.SkipBelowMB = skipBelowMB;
            s.SkipFullScreen = skipFullScreen != 0;
            return s;
        }

        public void Save()
        {
            Settings.SetInt("AutoOn", On ? 1 : 0);
            Settings.SetString("AutoMode", Daily ? "daily" : "every");
            Settings.SetInt("AutoEveryMinutes", EveryMinutes);
            Settings.SetString("AutoEveryUnit", ShowHours ? "h" : "m");
            Settings.SetString("AutoDailyAt", Words.TimeText(DailyAt));
            Settings.SetInt("AutoSkipBelowMB", SkipBelowMB);
            Settings.SetInt("AutoSkipFullScreen", SkipFullScreen ? 1 : 0);
        }

        public AutoSettings Clone()
        {
            return (AutoSettings)MemberwiseClone();
        }
    }

    internal enum RunResult { Moved, Low, FullScreen, Failed }

    // One line of the run log (7.5).
    internal sealed class RunEntry
    {
        public DateTime Utc;
        public bool Auto;
        public RunResult Result;
        public long ResBefore, ResAfter, UseBefore, UseAfter;
        public uint Status;
        public int LimitMB;

        const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        static readonly string[] results = { "moved", "low", "fullscreen", "failed" };

        // Null for anything that is not exactly the 7.5 format, so a damaged value can never be
        // misread as a run.
        public static RunEntry Parse(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string[] f = line.Split('|');
            if (f.Length != 9) return null;
            CultureInfo inv = CultureInfo.InvariantCulture;
            RunEntry e = new RunEntry();
            if (!DateTime.TryParseExact(f[0], TimeFormat, inv, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out e.Utc))
                return null;
            if (f[1] == "auto") e.Auto = true;
            else if (f[1] != "hand") return null;
            int r = Array.IndexOf(results, f[2]);
            if (r < 0) return null;
            e.Result = (RunResult)r;
            if (!Whole(f[3], out e.ResBefore) || !Whole(f[4], out e.ResAfter) ||
                !Whole(f[5], out e.UseBefore) || !Whole(f[6], out e.UseAfter)) return null;
            if (f[7].Length != 8 || !uint.TryParse(f[7], NumberStyles.AllowHexSpecifier, inv, out e.Status)) return null;
            if (f[8].Length == 0 || f[8].Length > 9 || !int.TryParse(f[8], NumberStyles.None, inv, out e.LimitMB)) return null;
            return e;
        }

        static bool Whole(string s, out long v)
        {
            v = 0;
            return s.Length > 0 && s.Length <= 19 && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v);
        }

        public string Format()
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            DateTime u = Utc.Kind == DateTimeKind.Local ? Utc.ToUniversalTime() : Utc;
            int r = (int)Result;
            return u.ToString(TimeFormat, inv) + "|" + (Auto ? "auto" : "hand") + "|" +
                   (r >= 0 && r < results.Length ? results[r] : "failed") + "|" +
                   Math.Max(0, ResBefore).ToString(inv) + "|" + Math.Max(0, ResAfter).ToString(inv) + "|" +
                   Math.Max(0, UseBefore).ToString(inv) + "|" + Math.Max(0, UseAfter).ToString(inv) + "|" +
                   Status.ToString("X8", inv) + "|" + Math.Max(0, LimitMB).ToString(inv);
        }

        public DateTime Local
        {
            get { return (Utc.Kind == DateTimeKind.Local ? Utc : DateTime.SpecifyKind(Utc, DateTimeKind.Utc)).ToLocalTime(); }
        }
    }

    // The registry value RunLog (7.5): newest first, at most 20. Only helpers write it, under the
    // helper lock; the window only reads.
    internal static class RunLog
    {
        public const int Cap = 20;
        const string ValueName = "RunLog";

        public static string[] ReadLines()
        {
            return Settings.GetMulti(ValueName);
        }

        public static List<RunEntry> Read()
        {
            return ParseAll(ReadLines());
        }

        // Malformed lines are dropped here rather than carried along, so they cannot take up the
        // room of real entries.
        public static string[] Prepend(string[] existing, RunEntry e)
        {
            List<string> lines = new List<string>(Cap);
            lines.Add(e.Format());
            if (existing != null)
            {
                foreach (string line in existing)
                {
                    if (lines.Count >= Cap) break;
                    if (RunEntry.Parse(line) != null) lines.Add(line);
                }
            }
            return lines.ToArray();
        }

        public static List<RunEntry> ParseAll(string[] lines)
        {
            List<RunEntry> list = new List<RunEntry>();
            if (lines == null) return list;
            foreach (string line in lines)
            {
                if (list.Count >= Cap) break;
                RunEntry e = RunEntry.Parse(line);
                if (e != null) list.Add(e);
            }
            return list;
        }

        // The newest entry of one kind among those above `known`, which was the newest line
        // before; null when there is none.
        public static RunEntry NewestSince(string[] lines, string known, bool auto)
        {
            if (lines == null) return null;
            foreach (string line in lines)
            {
                if (line == known) return null;
                RunEntry e = RunEntry.Parse(line);
                if (e != null && e.Auto == auto) return e;
            }
            return null;
        }

        public static void Add(RunEntry e)
        {
            Write(e);
        }

        public static bool Write(RunEntry e)
        {
            return Settings.SetMulti(ValueName, Prepend(ReadLines(), e));
        }
    }

    // What Task Scheduler says about the task, and the three states the window acts on (7.4).
    internal sealed class TaskState
    {
        public bool Exists, Installed, Current, Active, Enabled;
        public int Triggers, RunLevel, State;
        public string ActionPath = "";
        public DateTime NextRun = DateTime.MinValue;
        public int Error;
    }

    internal static class AutoTask
    {
        public const string RealName = "PoolWatch move out of RAM";
        public const string TestName = "PoolWatch test";
        public const int RunLevelHighest = 1;
        public const int MissingTask = unchecked((int)0x80070002);
        const int FlagValidateOnly = 1, FlagCreateOrUpdate = 6, LogonInteractiveToken = 3, ActionExec = 0;
        const int EFail = unchecked((int)0x80004005);
        const string Description = "Moves memory out of RAM on the schedule set in PoolWatch. PoolWatch changes this task itself: switch it off in PoolWatch, on the Schedule tab.";

        public static string TaskName { get { return AppMode.Test ? TestName : RealName; } }

        public static string ProtectedFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PoolWatch"); }
        }

        // Test mode has no protected copy: the task runs the exe itself (7.7).
        public static string ProtectedPath
        {
            get { return AppMode.Test ? Program.ExePath : Path.Combine(ProtectedFolder, "PoolWatch.exe"); }
        }

        public static string Arguments(bool test)
        {
            return test ? "--test-mode --task $(Arg0)" : "--task $(Arg0)";
        }

        public static string CurrentSid()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent()) return id.User.Value;
            }
            catch (Exception)
            {
                return "";
            }
        }

        // The task XML of 7.3. Times are local with no zone suffix, as Task Scheduler expects.
        public static string BuildXml(AutoSettings s, string sid, string actionPath, DateTime nowLocal, bool test)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            int minutes = Math.Max(AutoSettings.MinMinutes, Math.Min(AutoSettings.MaxMinutes, s.EveryMinutes));
            int dailyAt = Math.Max(0, Math.Min(1439, s.DailyAt));
            string triggers;
            if (!s.On)
            {
                triggers = "<Triggers />";
            }
            else if (s.Daily)
            {
                triggers = "<Triggers><CalendarTrigger><StartBoundary>" + Boundary(nowLocal.Date.AddMinutes(dailyAt)) +
                           "</StartBoundary><Enabled>true</Enabled><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger></Triggers>";
            }
            else
            {
                // The first run is N minutes after this registration, on a whole minute.
                DateTime minute = new DateTime(nowLocal.Year, nowLocal.Month, nowLocal.Day, nowLocal.Hour, nowLocal.Minute, 0);
                triggers = "<Triggers><TimeTrigger><StartBoundary>" + Boundary(minute.AddMinutes(minutes)) +
                           "</StartBoundary><Enabled>true</Enabled><Repetition><Interval>PT" + minutes.ToString(inv) +
                           "M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition></TimeTrigger></Triggers>";
            }
            StringBuilder x = new StringBuilder(2048);
            x.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n");
            x.Append("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n");
            x.Append("  <RegistrationInfo>\r\n");
            x.Append("    <Author>PoolWatch</Author>\r\n");
            x.Append("    <Description>").Append(Esc(Description)).Append("</Description>\r\n");
            x.Append("  </RegistrationInfo>\r\n");
            x.Append("  ").Append(triggers).Append("\r\n");
            x.Append("  <Principals>\r\n");
            x.Append("    <Principal id=\"Author\">\r\n");
            x.Append("      <UserId>").Append(Esc(sid)).Append("</UserId>\r\n");
            x.Append("      <LogonType>InteractiveToken</LogonType>\r\n");
            x.Append("      <RunLevel>").Append(test ? "LeastPrivilege" : "HighestAvailable").Append("</RunLevel>\r\n");
            x.Append("    </Principal>\r\n");
            x.Append("  </Principals>\r\n");
            x.Append("  <Settings>\r\n");
            x.Append("    <MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>\r\n");
            x.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n");
            x.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n");
            x.Append("    <AllowHardTerminate>true</AllowHardTerminate>\r\n");
            x.Append("    <StartWhenAvailable>").Append(s.On && s.Daily ? "true" : "false").Append("</StartWhenAvailable>\r\n");
            x.Append("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n");
            x.Append("    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>\r\n");
            x.Append("    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n");
            x.Append("    <Enabled>true</Enabled>\r\n");
            x.Append("    <Hidden>false</Hidden>\r\n");
            x.Append("    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n");
            x.Append("    <WakeToRun>false</WakeToRun>\r\n");
            x.Append("    <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>\r\n");
            x.Append("    <Priority>6</Priority>\r\n");
            x.Append("  </Settings>\r\n");
            x.Append("  <Actions Context=\"Author\">\r\n");
            x.Append("    <Exec>\r\n");
            x.Append("      <Command>\"").Append(Esc(Unquote(actionPath))).Append("\"</Command>\r\n");
            x.Append("      <Arguments>").Append(Esc(Arguments(test))).Append("</Arguments>\r\n");
            x.Append("    </Exec>\r\n");
            x.Append("  </Actions>\r\n");
            x.Append("</Task>\r\n");
            return x.ToString();
        }

        static string Boundary(DateTime local)
        {
            return local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        }

        public static string Esc(string s)
        {
            if (s == null) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        static string Unescape(string s)
        {
            return s.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&amp;", "&");
        }

        public static string Unquote(string path)
        {
            return path == null ? "" : path.Trim().Trim('"').Trim();
        }

        // Task Scheduler reports 1899-12-30 when there is no next run (3.5).
        public static DateTime NextRunFrom(DateTime reported)
        {
            return reported.Year > 1900 ? reported : DateTime.MinValue;
        }

        // Whether a next run belongs to these settings, registered at some moment from savedAt to
        // now (7.6). It tells the task as just changed from the task an earlier change left behind.
        public static bool NextRunFits(AutoSettings s, DateTime next, DateTime savedAt, DateTime now)
        {
            if (next == DateTime.MinValue) return false;
            if (s.Daily)
                return next.Hour * 60 + next.Minute == s.DailyAt && next > savedAt.AddMinutes(-1) && next <= now.AddDays(1).AddMinutes(1);
            // BuildXml: the first run is N minutes after the registration's whole minute.
            DateTime minute = new DateTime(savedAt.Year, savedAt.Month, savedAt.Day, savedAt.Hour, savedAt.Minute, 0);
            return next >= minute.AddMinutes(s.EveryMinutes) && next <= now.AddMinutes(s.EveryMinutes);
        }

        // Equal ignoring case and quotes; 8.3 short names and relative parts are resolved first, so
        // the same file reached two ways still matches.
        public static bool SamePath(string a, string b)
        {
            a = Unquote(a);
            b = Unquote(b);
            if (a.Length == 0 || b.Length == 0) return false;
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                return string.Equals(LongPath(Path.GetFullPath(a)), LongPath(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        static string LongPath(string path)
        {
            StringBuilder sb = new StringBuilder(1024);
            int n = Win.GetLongPathNameW(path, sb, sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : path;
        }

        // Installed, current and active (7.4) from what Task Scheduler reported. Pure.
        public static void Evaluate(TaskState st, string protectedPath, bool test, bool copyCurrent)
        {
            st.Installed = st.Exists && SamePath(st.ActionPath, protectedPath) && (test || st.RunLevel == RunLevelHighest);
            st.Current = st.Installed && (test || copyCurrent);
            st.Active = st.Installed && st.Enabled && st.Triggers >= 1;
        }

        // Blocking: call it off the UI thread. Never throws; Error holds the HRESULT that stopped it.
        public static TaskState Read()
        {
            TaskState st = new TaskState();
            dynamic svc = null, folder = null, task = null, def = null, triggers = null, principal = null, actions = null;
            try
            {
                svc = Connect();
                folder = svc.GetFolder("\\");
                task = folder.GetTask("\\" + TaskName);
                st.Exists = true;
                st.Enabled = (bool)task.Enabled;
                st.State = (int)task.State;
                st.NextRun = NextRunFrom((DateTime)task.NextRunTime);
                def = task.Definition;
                triggers = def.Triggers;
                st.Triggers = (int)triggers.Count;
                principal = def.Principal;
                st.RunLevel = (int)principal.RunLevel;
                actions = def.Actions;
                st.ActionPath = ExecPath(actions);
            }
            catch (Exception ex)
            {
                st.Error = HResult(ex);
            }
            finally
            {
                Release((object)actions);
                Release((object)principal);
                Release((object)triggers);
                Release((object)def);
                Release((object)task);
                Release((object)folder);
                Release((object)svc);
            }
            try
            {
                bool test = AppMode.Test;
                string protectedPath = ProtectedPath;
                bool copyCurrent = false;
                if (!test && st.Exists && st.RunLevel == RunLevelHighest && SamePath(st.ActionPath, protectedPath))
                    copyCurrent = SameFile(protectedPath, Program.ExePath);
                Evaluate(st, protectedPath, test, copyCurrent);
            }
            catch (Exception ex)
            {
                if (st.Error == 0) st.Error = HResult(ex);
            }
            return st;
        }

        // task.Run(request): 0 when Task Scheduler accepted it, else the HRESULT. Never throws.
        public static int Request(string request)
        {
            dynamic svc = null, folder = null, task = null, running = null;
            try
            {
                svc = Connect();
                folder = svc.GetFolder("\\");
                task = folder.GetTask("\\" + TaskName);
                running = task.Run(request);
                return 0;
            }
            catch (Exception ex)
            {
                return HResult(ex);
            }
            finally
            {
                Release((object)running);
                Release((object)task);
                Release((object)folder);
                Release((object)svc);
            }
        }

        // RegisterTask with flag 1 checks the XML and registers nothing, so it needs no rights (3.5).
        public static int Validate(string xml)
        {
            return RegisterXml(xml, FlagValidateOnly);
        }

        public static int Register(string xml)
        {
            return RegisterXml(xml, FlagCreateOrUpdate);
        }

        // Never pass an sddl and never set a security descriptor: unelevated, that damaged a task's
        // permissions while reporting failure (3.5).
        static int RegisterXml(string xml, int flags)
        {
            dynamic svc = null, folder = null, registered = null;
            try
            {
                svc = Connect();
                folder = svc.GetFolder("\\");
                registered = folder.RegisterTask(TaskName, xml, flags, null, null, LogonInteractiveToken, null);
                return 0;
            }
            catch (Exception ex)
            {
                return HResult(ex);
            }
            finally
            {
                Release((object)registered);
                Release((object)folder);
                Release((object)svc);
            }
        }

        // 7.5 sync: the triggers come from the settings; the action's path and the account stay what
        // the task already has, so a sync can never point the task at another program or person.
        public static int Sync(out string detail)
        {
            detail = "";
            dynamic svc = null, folder = null, task = null, def = null, actions = null, registered = null;
            try
            {
                svc = Connect();
                folder = svc.GetFolder("\\");
                task = folder.GetTask("\\" + TaskName);
                string oldXml = (string)task.Xml;
                def = task.Definition;
                actions = def.Actions;
                string path = ExecPath(actions);
                if (path.Length == 0) path = ProtectedPath;
                // The XML keeps the SID; Principal.UserId reads back as the account name.
                Match m = Regex.Match(oldXml ?? "", "<UserId>([^<]*)</UserId>");
                string user = m.Success ? Unescape(m.Groups[1].Value).Trim() : "";
                if (user.Length == 0) user = CurrentSid();
                AutoSettings s = AutoSettings.Load();
                string xml = BuildXml(s, user, path, DateTime.Now, AppMode.Test);
                registered = folder.RegisterTask(TaskName, xml, FlagCreateOrUpdate, null, null, LogonInteractiveToken, null);
                DateTime next = DateTime.MinValue;
                int count = -1;
                try
                {
                    next = NextRunFrom((DateTime)registered.NextRunTime);
                    dynamic d2 = registered.Definition;
                    dynamic t2 = d2.Triggers;
                    count = (int)t2.Count;
                    Release((object)t2);
                    Release((object)d2);
                }
                catch (Exception)
                {
                }
                detail = "registered with " + count.ToString(CultureInfo.InvariantCulture) + " trigger(s), next run " +
                         (next == DateTime.MinValue ? "none" : next.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)) +
                         ", action " + path;
                return 0;
            }
            catch (Exception ex)
            {
                int hr = HResult(ex);
                detail = "registration failed (0x" + hr.ToString("X8", CultureInfo.InvariantCulture) + ")";
                return hr;
            }
            finally
            {
                Release((object)registered);
                Release((object)actions);
                Release((object)def);
                Release((object)task);
                Release((object)folder);
                Release((object)svc);
            }
        }

        static object Connect()
        {
            dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            svc.Connect();
            return svc;
        }

        // The first Exec action's program, without quotes.
        static string ExecPath(dynamic actions)
        {
            int n = (int)actions.Count;
            for (int i = 1; i <= n; i++)
            {
                dynamic a = actions[i];
                try
                {
                    if ((int)a.Type == ActionExec) return Unquote((string)a.Path);
                }
                finally
                {
                    Release((object)a);
                }
            }
            return "";
        }

        static void Release(object o)
        {
            if (o == null || !Marshal.IsComObject(o)) return;
            try { Marshal.ReleaseComObject(o); }
            catch (Exception) { }
        }

        public static int HResult(Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
            int hr = ex.HResult;
            return hr != 0 ? hr : EFail;
        }

        // Same length and SHA-256 (7.2). Hashes are kept per path, length and write time, so the
        // window's polling reads each file once per change.
        static readonly object hashLock = new object();
        static readonly Dictionary<string, string> hashStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, byte[]> hashes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        public static bool SameFile(string a, string b)
        {
            try
            {
                FileInfo fa = new FileInfo(Unquote(a)), fb = new FileInfo(Unquote(b));
                if (!fa.Exists || !fb.Exists || fa.Length != fb.Length) return false;
                byte[] ha = Hash(fa), hb = Hash(fb);
                if (ha == null || hb == null || ha.Length != hb.Length) return false;
                for (int i = 0; i < ha.Length; i++) if (ha[i] != hb[i]) return false;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static byte[] Hash(FileInfo f)
        {
            string stamp = f.Length.ToString(CultureInfo.InvariantCulture) + "|" + f.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            lock (hashLock)
            {
                string had;
                if (hashStamps.TryGetValue(f.FullName, out had) && had == stamp) return hashes[f.FullName];
                byte[] h;
                using (FileStream fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (SHA256 sha = SHA256.Create())
                {
                    h = sha.ComputeHash(fs);
                }
                hashStamps[f.FullName] = stamp;
                hashes[f.FullName] = h;
                return h;
            }
        }

        static class Win
        {
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            public static extern int GetLongPathNameW(string shortPath, StringBuilder longPath, int size);
        }
    }

    // Serialises all helper work (7.5). Test mode uses its own name: a real helper is elevated, and
    // an unelevated test-mode helper could not open a mutex an elevated one created.
    internal sealed class HelperLock : IDisposable
    {
        public const int WaitMs = 60000;
        public const int TimedOut = unchecked((int)0x80070102);

        Mutex mutex;
        public bool Taken;

        public static string Name { get { return @"Local\PoolWatch" + AppMode.Suffix + ".Helper"; } }

        public static HelperLock Take()
        {
            HelperLock held = new HelperLock();
            try
            {
                held.mutex = new Mutex(false, Name);
                try
                {
                    held.Taken = held.mutex.WaitOne(WaitMs);
                }
                catch (AbandonedMutexException)
                {
                    // The helper that held it ended without releasing it; it is ours now.
                    held.Taken = true;
                }
            }
            catch (Exception)
            {
                held.Taken = false;
            }
            return held;
        }

        public void Dispose()
        {
            if (mutex == null) return;
            if (Taken)
            {
                try { mutex.ReleaseMutex(); }
                catch (Exception) { }
                Taken = false;
            }
            mutex.Dispose();
            mutex = null;
        }
    }

    // %LOCALAPPDATA%\PoolWatch\helper.log (7.5): one line per helper run, for finding faults.
    internal static class HelperLog
    {
        public const int Limit = 64 * 1024;

        public static string FilePath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PoolWatch",
                                    AppMode.Test ? "helper.test.log" : "helper.log");
            }
        }

        public static void Write(string mode, string what, int exitCode)
        {
            int pid = 0;
            try
            {
                using (System.Diagnostics.Process p = System.Diagnostics.Process.GetCurrentProcess()) pid = p.Id;
            }
            catch (Exception)
            {
            }
            string line = Line(DateTime.Now, pid, mode, what, exitCode);
            string path;
            try
            {
                path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
            }
            catch (Exception)
            {
                return;
            }
            bool written = false;
            for (int i = 0; i < 20 && !written; i++)
            {
                try
                {
                    if (!LogFile.Append(path, line + "\r\n", Limit)) return;
                    written = true;
                }
                catch (IOException)
                {
                    Thread.Sleep(50);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        // Pure. The mode and request come from a command line, so they are cleaned and shortened.
        public static string Line(DateTime local, int pid, string mode, string what, int exitCode)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            string code = exitCode >= 0 && exitCode <= 0xFFFF ? exitCode.ToString(inv) : "0x" + exitCode.ToString("X8", inv);
            return local.ToString("yyyy-MM-dd HH:mm:ss", inv) + " [" + pid.ToString(inv) + "] " + Clean(mode, 80) + ": " +
                   Clean(what, 400) + "; exit " + code;
        }

        static string Clean(string s, int max)
        {
            if (s == null) return "";
            StringBuilder sb = new StringBuilder(Math.Min(s.Length, max));
            foreach (char c in s)
            {
                if (sb.Length >= max) break;
                sb.Append(c < ' ' || c == (char)0x7F ? '?' : c);
            }
            return sb.ToString();
        }

        // The newer half, starting at a line.
        public static string KeepNewerHalf(string text)
        {
            if (text == null || text.Length < 2) return text ?? "";
            int from = text.Length / 2;
            int nl = text.IndexOf('\n', from);
            return nl < 0 ? text.Substring(from) : text.Substring(nl + 1);
        }

        public static string Describe(RunEntry e)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            string kind = e.Auto ? "scheduled" : "by hand";
            string sim = AppMode.Test ? " (simulated)" : "";
            switch (e.Result)
            {
                case RunResult.Moved:
                    return kind + ": moved" + sim + "; paged pool in RAM " + MB(e.ResBefore) + " -> " + MB(e.ResAfter) +
                           ", memory in use " + MB(e.UseBefore) + " -> " + MB(e.UseAfter);
                case RunResult.Low:
                    return kind + ": skipped, " + MB(e.ResBefore) + " of paged pool in RAM is below the limit of " +
                           e.LimitMB.ToString(inv) + " MB";
                case RunResult.FullScreen:
                    return kind + ": skipped, something is full screen";
                default:
                    return kind + ": Windows refused the move, status 0x" + e.Status.ToString("X8", inv) + "; paged pool in RAM " + MB(e.ResBefore);
            }
        }

        static string MB(long bytes)
        {
            return (bytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MB";
        }
    }

    internal enum HelperRequest { Scheduled, Trim, Sync, Unknown }
    internal enum RunDecision { Sync, SkipLow, SkipFullScreen, Move }

    // The command-line modes of spec 9 that belong to automatic runs. Each returns its exit code.
    // None of them shows a window or starts another program.
    internal static class AutoHelper
    {
        public const int UnknownRequest = 1;
        public const int OtherAccount = 2;
        public const int CopyFailed = 3;
        public const int RegistrationFailed = 4;
        public const string ArgLiteral = "$(Arg0)";
        const long MiB = 1024L * 1024L;

        // --trim (section 6).
        public static int Trim()
        {
            return global::PoolWatch.Trim.RunHelper();
        }

        // The literal $(Arg0) is what Task Scheduler passes when a trigger fires (3.5).
        public static HelperRequest ParseRequest(string request)
        {
            if (string.IsNullOrEmpty(request) || request == ArgLiteral) return HelperRequest.Scheduled;
            if (request == "trim") return HelperRequest.Trim;
            if (request == "sync") return HelperRequest.Sync;
            return HelperRequest.Unknown;
        }

        // How the helper log names a --task request (7.5): by what it means, so the literal $(Arg0)
        // of a scheduled run does not read like a fault.
        public static string ModeName(string request)
        {
            if (request == null) return "--task scheduled (no request)";
            if (request.Length == 0) return "--task scheduled (empty request)";
            switch (ParseRequest(request))
            {
                case HelperRequest.Scheduled: return "--task scheduled";
                case HelperRequest.Trim: return "--task trim";
                case HelperRequest.Sync: return "--task sync";
                default: return "--task " + request;
            }
        }

        // A move by hand asks first below this many MB of paged pool in RAM (spec 6): the skip
        // limit of automatic runs, or 1 GB when that is "Never skip".
        public const int AskDefaultMB = 1024;

        public static int AskLimitMB(int skipBelowMB)
        {
            return skipBelowMB > 0 ? skipBelowMB : AskDefaultMB;
        }

        // An unknown reading (NaN or negative) never asks.
        public static bool AskFirst(double residentBytes, int skipBelowMB)
        {
            if (double.IsNaN(residentBytes) || double.IsInfinity(residentBytes) || residentBytes < 0) return false;
            return residentBytes < AskLimitMB(skipBelowMB) * (double)MiB;
        }

        // The scheduled run's rules (7.5), in their order. A negative reading means "not available",
        // which never counts as little in RAM.
        public static RunDecision Decide(bool autoOn, long residentBytes, int limitMB, bool skipFullScreen, bool fullScreenNow)
        {
            if (!autoOn) return RunDecision.Sync;
            if (limitMB > 0 && residentBytes >= 0 && residentBytes < limitMB * MiB) return RunDecision.SkipLow;
            if (skipFullScreen && fullScreenNow) return RunDecision.SkipFullScreen;
            return RunDecision.Move;
        }

        // 3.4: busy, Direct3D full screen and presentation mode mean something fills the screen.
        public static bool IsFullScreenState(int state)
        {
            return state == 2 || state == 3 || state == 4;
        }

        public static bool FullScreenNow()
        {
            if (AppMode.Test)
            {
                int fake = Settings.GetInt("FakeFullScreen", -1);
                if (fake == 1) return true;
                if (fake == 0) return false;
            }
            try
            {
                int state;
                return Win.SHQueryUserNotificationState(out state) == 0 && IsFullScreenState(state);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // --task [request] (7.5).
        public static int Task(string request)
        {
            string mode = ModeName(request);
            HelperRequest r = ParseRequest(request);
            if (r == HelperRequest.Unknown)
            {
                HelperLog.Write(mode, "unknown request; nothing done", UnknownRequest);
                return UnknownRequest;
            }
            if (!AppMode.Test && !global::PoolWatch.Trim.IsElevated())
            {
                HelperLog.Write(mode, "not elevated; nothing done", global::PoolWatch.Trim.NotElevated);
                return global::PoolWatch.Trim.NotElevated;
            }
            using (HelperLock held = HelperLock.Take())
            {
                if (!held.Taken)
                {
                    HelperLog.Write(mode, "the helper lock was not free within 60 s; nothing done", HelperLock.TimedOut);
                    return HelperLock.TimedOut;
                }
                if (r == HelperRequest.Sync) return SyncAndLog(mode, "");
                AutoSettings s = AutoSettings.Load();
                if (r == HelperRequest.Trim) return MoveAndLog(mode, false, s.SkipBelowMB);

                long resident, inUse;
                Readings(out resident, out inUse);
                bool full = s.SkipFullScreen && FullScreenNow();
                switch (Decide(s.On, resident, s.SkipBelowMB, s.SkipFullScreen, full))
                {
                    case RunDecision.Sync:
                        return SyncAndLog(mode, "automatic runs are off; ");
                    case RunDecision.SkipLow:
                        return SkipAndLog(mode, RunResult.Low, resident, inUse, s.SkipBelowMB);
                    case RunDecision.SkipFullScreen:
                        return SkipAndLog(mode, RunResult.FullScreen, resident, inUse, s.SkipBelowMB);
                    default:
                        return MoveAndLog(mode, true, s.SkipBelowMB);
                }
            }
        }

        static int SyncAndLog(string mode, string why)
        {
            string detail;
            int hr = AutoTask.Sync(out detail);
            int code = hr == 0 ? 0 : RegistrationFailed;
            HelperLog.Write(mode, why + "sync: " + detail, code);
            return code;
        }

        static int SkipAndLog(string mode, RunResult result, long resident, long inUse, int limitMB)
        {
            RunEntry e = new RunEntry();
            e.Utc = Second(DateTime.UtcNow);
            e.Auto = true;
            e.Result = result;
            e.ResBefore = e.ResAfter = Math.Max(0, resident);
            e.UseBefore = e.UseAfter = Math.Max(0, inUse);
            e.Status = 0;
            e.LimitMB = limitMB;
            bool logged = RunLog.Write(e);
            HelperLog.Write(mode, HelperLog.Describe(e) + (logged ? "" : "; the run log could not be written"), 0);
            return 0;
        }

        static int MoveAndLog(string mode, bool auto, int limitMB)
        {
            RunEntry e = global::PoolWatch.Trim.Measured(auto, limitMB);
            bool logged = RunLog.Write(e);
            int code = unchecked((int)e.Status);
            HelperLog.Write(mode, HelperLog.Describe(e) + (logged ? "" : "; the run log could not be written"), code);
            return code;
        }

        // Paged pool in RAM and memory in use, in bytes; -1 for a reading that is not available.
        public static void Readings(out long resident, out long inUse)
        {
            resident = inUse = -1;
            try
            {
                using (Sampler sampler = new Sampler()) Readings(sampler, out resident, out inUse);
            }
            catch (Exception)
            {
            }
        }

        public static void Readings(Sampler sampler, out long resident, out long inUse)
        {
            resident = inUse = -1;
            try
            {
                sampler.Sample();
                resident = Bytes(sampler.Current.PagedResidentBytes);
                inUse = Bytes(sampler.Current.InUseBytes);
            }
            catch (Exception)
            {
            }
        }

        static long Bytes(double v)
        {
            return double.IsNaN(v) || double.IsInfinity(v) || v < 0 ? -1 : (long)v;
        }

        public static DateTime Second(DateTime utc)
        {
            return new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        }

        // --task-install {sid} (7.2). Test mode registers in-process with no copy and no elevation.
        public static int TaskInstall(string sid)
        {
            const string mode = "--task-install";
            if (!AppMode.Test && !global::PoolWatch.Trim.IsElevated())
            {
                HelperLog.Write(mode, "not elevated; nothing done", global::PoolWatch.Trim.NotElevated);
                return global::PoolWatch.Trim.NotElevated;
            }
            string me = AutoTask.CurrentSid();
            // Another account approved the prompt: its profile is not the owner's, so not even the
            // helper log is written there (7.2 step 2: change nothing).
            if (string.IsNullOrEmpty(sid) || me.Length == 0 || !string.Equals(sid.Trim(), me, StringComparison.OrdinalIgnoreCase))
                return OtherAccount;
            string path;
            string copied = "";
            if (AppMode.Test)
            {
                path = Program.ExePath;
            }
            else
            {
                string detail;
                if (CopyExe(AutoTask.ProtectedFolder, out detail) != 0)
                {
                    HelperLog.Write(mode, "copy failed: " + detail, CopyFailed);
                    return CopyFailed;
                }
                copied = detail + "; ";
                path = AutoTask.ProtectedPath;
            }
            AutoSettings s = AutoSettings.Load();
            int hr = AutoTask.Register(AutoTask.BuildXml(s, me, path, DateTime.Now, AppMode.Test));
            if (hr != 0)
            {
                HelperLog.Write(mode, copied + "registration failed (0x" + hr.ToString("X8", CultureInfo.InvariantCulture) + ")", RegistrationFailed);
                return RegistrationFailed;
            }
            HelperLog.Write(mode, copied + "registered " + AutoTask.TaskName + " running " + path + (s.On ? " with a trigger" : " with no triggers"), 0);
            return 0;
        }

        // Step 3 of 7.2, apart so it can be tried against a scratch folder: copies the running exe to
        // {folder}\PoolWatch.exe. 0, or 3 with the reason in detail.
        public static int CopyExe(string folder, out string detail)
        {
            try
            {
                string source = Program.ExePath;
                string dest = Path.Combine(folder, "PoolWatch.exe");
                if (AutoTask.SamePath(source, dest))
                {
                    detail = "already running from " + dest + "; not copied";
                    return 0;
                }
                Directory.CreateDirectory(folder);
                DateTime until = DateTime.UtcNow.AddSeconds(3);
                while (true)
                {
                    try
                    {
                        File.Copy(source, dest, true);
                        break;
                    }
                    catch (IOException ex)
                    {
                        // In use: a run from the old copy is in progress.
                        if (DateTime.UtcNow >= until)
                        {
                            detail = "still in use after 3 s: " + ex.Message;
                            return CopyFailed;
                        }
                        Thread.Sleep(100);
                    }
                }
                if (!AutoTask.SameFile(source, dest))
                {
                    detail = "the copy at " + dest + " does not match " + source;
                    return CopyFailed;
                }
                detail = "copied to " + dest;
                return 0;
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return CopyFailed;
            }
        }

        // --auto-status [file] (spec 9).
        public static int AutoStatus(string file)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            TaskState t = AutoTask.Read();
            AutoSettings s = AutoSettings.Load();
            List<RunEntry> log = RunLog.Read();
            StringBuilder sb = new StringBuilder(4096);
            Line(sb, "poolwatch_auto", "1");
            Line(sb, "test_mode", AppMode.Test ? "True" : "False");
            Line(sb, "task_name", AutoTask.TaskName);
            Line(sb, "exists", Bool(t.Exists));
            Line(sb, "installed", Bool(t.Installed));
            Line(sb, "current", Bool(t.Current));
            Line(sb, "active", Bool(t.Active));
            Line(sb, "enabled", Bool(t.Enabled));
            Line(sb, "triggers", t.Triggers.ToString(inv));
            Line(sb, "run_level", t.RunLevel.ToString(inv));
            Line(sb, "action_path", t.ActionPath ?? "");
            Line(sb, "next_run", t.NextRun == DateTime.MinValue ? "" : t.NextRun.ToString("yyyy-MM-dd'T'HH:mm:ss", inv));
            Line(sb, "error", t.Error == 0 ? "" : "0x" + t.Error.ToString("X8", inv));
            Line(sb, "auto_on", s.On ? "1" : "0");
            Line(sb, "mode", s.Daily ? "daily" : "every");
            Line(sb, "every_minutes", s.EveryMinutes.ToString(inv));
            Line(sb, "daily_at", Words.TimeText(s.DailyAt));
            Line(sb, "skip_below_mb", s.SkipBelowMB.ToString(inv));
            Line(sb, "skip_full_screen", s.SkipFullScreen ? "1" : "0");
            Line(sb, "log_count", log.Count.ToString(inv));
            foreach (RunEntry e in log) Line(sb, "log", e.Format());
            try
            {
                if (string.IsNullOrEmpty(file))
                {
                    Console.Out.Write(sb.ToString());
                    Console.Out.Flush();
                }
                else
                {
                    File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
                }
            }
            catch (Exception)
            {
            }
            return 0;
        }

        static void Line(StringBuilder sb, string key, string value)
        {
            sb.Append(key).Append('=').Append(value).Append("\r\n");
        }

        static string Bool(bool b)
        {
            return b ? "True" : "False";
        }

        // --auto-request trim|sync: what the window does, from the command line.
        public static int AutoRequest(string request)
        {
            HelperRequest r = ParseRequest(request);
            if (r != HelperRequest.Trim && r != HelperRequest.Sync) return 1;
            return AutoTask.Request(request) == 0 ? 0 : 1;
        }

        static class Win
        {
            [DllImport("shell32.dll")]
            public static extern int SHQueryUserNotificationState(out int state);
        }
    }
}
