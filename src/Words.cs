// The words of spec 5.14 and 5.15 that concern automatic runs, moves and the status line, and the
// checks behind the Schedule view's fields. English only. Byte sizes and counts go through Fmt, so
// they follow the current culture's separators; clock times and dates do not.
using System;
using System.Globalization;

namespace PoolWatch
{
    internal static class Words
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const double MiB = 1024.0 * 1024.0;

        // --- moments and schedules (5.14) ----------------------------------------------------------

        // "today 15:05", "tomorrow 03:00", "27 Nov 22:05"; capital where it starts a sentence or
        // stands alone.
        public static string Moment(DateTime local, DateTime nowLocal, bool capital)
        {
            if (local == DateTime.MinValue) return Fmt.Dash;
            string time = local.ToString("HH:mm", Inv);
            int days = (local.Date - nowLocal.Date).Days;
            if (days == 0) return (capital ? "Today " : "today ") + time;
            if (days == 1) return (capital ? "Tomorrow " : "tomorrow ") + time;
            return local.ToString("d MMM", Inv) + " " + time;
        }

        public static string Schedule(AutoSettings s)
        {
            if (s.Daily) return "every day at " + TimeText(s.DailyAt);
            int m = s.EveryMinutes;
            if (m > 0 && m % 60 == 0)
            {
                int h = m / 60;
                return h == 1 ? "every hour" : "every " + Fmt.Count(h) + " hours";
            }
            return "every " + Fmt.Count(m) + " minutes";
        }

        public static string TimeText(int minutesOfDay)
        {
            int m = Math.Max(0, Math.Min(1439, minutesOfDay));
            return (m / 60).ToString("00", Inv) + ":" + (m % 60).ToString("00", Inv);
        }

        // --- the bill pane (5.15) ------------------------------------------------------------------

        // Empty when there is no run yet.
        public static string BillLastRun(RunEntry e, DateTime nowLocal)
        {
            if (e == null) return "";
            string head = "Last run " + Moment(e.Local, nowLocal, false) + ": ";
            switch (e.Result)
            {
                case RunResult.Moved:
                    if (e.ResAfter < e.ResBefore) return head + "moved " + Fmt.Bytes(e.ResBefore - e.ResAfter) + " out of RAM.";
                    return head + "nothing more to move.";
                case RunResult.Low:
                    return head + "skipped, only " + Fmt.Bytes(e.ResBefore) + " in RAM.";
                case RunResult.FullScreen:
                    return head + "skipped, something was full screen.";
                default:
                    return head + "failed (code " + Hex(e.Status) + ").";
            }
        }

        // nextLocal is DateTime.MinValue when Task Scheduler gave no next run.
        public static string BillSchedule(bool active, AutoSettings s, DateTime nextLocal, DateTime nowLocal)
        {
            if (!active) return AutoOffMsg;
            string text = "Runs by itself " + Schedule(s) + ".";
            if (nextLocal != DateTime.MinValue) text += " Next run " + Moment(nextLocal, nowLocal, false) + ".";
            return text;
        }

        // --- the Schedule view (5.15) --------------------------------------------------------------

        public static string NextRunValue(bool active, DateTime nextLocal, DateTime nowLocal)
        {
            if (!active) return "Off";
            return Moment(nextLocal, nowLocal, true);
        }

        public static string LastRunValue(RunEntry e, DateTime nowLocal)
        {
            if (e == null) return "None yet.";
            return Moment(e.Local, nowLocal, true) + ". " + RunSentence(e);
        }

        public static string RunWhen(RunEntry e, DateTime nowLocal)
        {
            return e == null ? "" : Moment(e.Local, nowLocal, true);
        }

        public static string RunKind(RunEntry e)
        {
            return e != null && e.Auto ? "Scheduled" : "By hand";
        }

        public static string RunSentence(RunEntry e)
        {
            if (e == null) return "";
            switch (e.Result)
            {
                case RunResult.Moved:
                    if (e.ResAfter < e.ResBefore)
                        return "Moved " + Fmt.Bytes(e.ResBefore - e.ResAfter) + " of paged pool out of RAM (" +
                               Fmt.Bytes(e.ResBefore) + " " + Fmt.Arrow + " " + Fmt.Bytes(e.ResAfter) + ").";
                    return "Ran, but there was nothing more to move (" + Fmt.Bytes(e.ResBefore) + " in RAM).";
                case RunResult.Low:
                    return "Skipped: only " + Fmt.Bytes(e.ResBefore) + " of paged pool was in RAM (limit " + Fmt.Bytes(e.LimitMB * MiB) + ").";
                case RunResult.FullScreen:
                    return "Skipped: something was full screen.";
                default:
                    return Refused(e.Status);
            }
        }

        public static readonly string MoveTooltip =
            "Moves memory that Windows can page out, including the paged pool, out of RAM. This is the same action as " +
            "RAMMap's \"Empty Working Sets\". Programs feel slow for up to a minute afterwards. It does not shrink the " +
            "pool: only a restart frees leaked pool memory.";

        // --- the status line (5.15) ----------------------------------------------------------------

        public static readonly string AskingPermission = "Asking Windows for permission" + Fmt.Ellipsis;
        public static readonly string Cancelled = "Cancelled. Nothing was changed.";

        // Said after every move by hand: the drop in memory in use is not RAM freed for good (spec 6).
        public const string TakeBack = "Programs take it back in minutes.";

        public static string MovedByHand(double resBefore, double resAfter, double useBefore, double useAfter)
        {
            return "Moved out of RAM. Paged pool in RAM: " + Fmt.Bytes(resBefore) + " " + Fmt.Arrow + " " + Fmt.Bytes(resAfter) +
                   ". Memory in use: " + Fmt.Bytes(useBefore) + " " + Fmt.Arrow + " " + Fmt.Bytes(useAfter) + ". " + TakeBack;
        }

        // The question before a move by hand that would gain little (spec 6, "Asking first").
        public static string AskLittleInRam(double resident)
        {
            return "Only " + Fmt.Bytes(resident) + " of paged pool is in RAM. Moving now mostly pushes programs' memory out, " +
                   "and they take it back within minutes. Move anyway?";
        }

        // The Memory in use strip's third note (5.7), shown from 1 GB of modified memory.
        public static string Modified(double bytes)
        {
            return Fmt.Bytes(bytes) + " waiting to be written to disk";
        }

        public static string Refused(int code)
        {
            return Refused(unchecked((uint)code));
        }

        public static string Refused(uint code)
        {
            return "Windows refused the request (code " + Hex(code) + ").";
        }

        public static readonly string TaskNoAnswer = "The Windows task did not answer. Try again.";
        public static readonly string WorkaroundOn = "Workaround turned on.";
        public static readonly string WorkaroundOff = "Workaround turned off.";
        public static readonly string WorkaroundRejected = "Windows did not accept the change.";
        public static readonly string Copied = "Readings copied.";
        public static readonly string CopyBusy = "Could not copy: the clipboard is in use by another program.";

        public static string AutoOnMsg(DateTime nextLocal, DateTime nowLocal)
        {
            if (nextLocal == DateTime.MinValue) return "Automatic runs are on.";
            return "Automatic runs are on. Next run " + Moment(nextLocal, nowLocal, false) + ".";
        }

        public static readonly string AutoOffMsg = "Automatic runs are off.";
        public static readonly string Saved = "Saved.";

        public static string SavedNext(DateTime nextLocal, DateTime nowLocal)
        {
            if (nextLocal == DateTime.MinValue) return Saved;
            return "Saved. Next run " + Moment(nextLocal, nowLocal, false) + ".";
        }

        public static string SetupFailed(int code)
        {
            return "Could not set up automatic runs (code " + Hex(unchecked((uint)code)) + ").";
        }

        public static readonly string OtherAccount = "Automatic runs need the Windows account that is signed in to approve the prompt.";
        public static readonly string CopyUpdated = "The copy that runs automatically is up to date.";

        // A property rather than a field: "1,440" takes the current culture's separator.
        public static string BadMinutes
        {
            get { return "Enter a whole number of minutes from 5 to " + Fmt.Count(AutoSettings.MaxMinutes) + "."; }
        }

        public static readonly string BadHours = "Enter a whole number of hours from 1 to 24.";
        public static readonly string BadTime = "Enter a time such as 03:00.";
        public static readonly string Unexpected = "Something went wrong. Details are in error.log.";
        public static readonly string KeepOn = "PoolWatch will keep the workaround on.";
        public static readonly string KeepOff = "PoolWatch will no longer keep the workaround on.";
        public static readonly string WorkaroundOffNoKeep = "Workaround turned off. PoolWatch will no longer keep it on.";
        public static readonly string TrayHint = "PoolWatch is still running. Open it from this icon; right-click it to exit.";
        public static readonly string WorkaroundOffNotice =
            "The token-leak workaround is off, and Windows will not let PoolWatch switch it on from the background. Open PoolWatch and it will switch it on.";

        // The notification for a move started from the icon's menu while the window is hidden.
        public static string MovedNotice(double resBefore, double resAfter)
        {
            return "Moved out of RAM. Paged pool in RAM: " + Fmt.Bytes(resBefore) + " " + Fmt.Arrow + " " + Fmt.Bytes(resAfter) + ". " + TakeBack;
        }

        static string Hex(uint code)
        {
            return "0x" + code.ToString("X8", Inv);
        }

        // --- the fields (5.9) ----------------------------------------------------------------------

        // Whole numbers only, digits with optional surrounding spaces: 5 to 1,440 minutes or 1 to 24
        // hours. The result is always in minutes.
        public static bool ParseCount(string text, bool hours, out int minutes)
        {
            minutes = 0;
            int n;
            if (!Digits(text == null ? null : text.Trim(), out n)) return false;
            if (hours)
            {
                if (n < 1 || n > 24) return false;
                minutes = n * 60;
                return true;
            }
            if (n < AutoSettings.MinMinutes || n > AutoSettings.MaxMinutes) return false;
            minutes = n;
            return true;
        }

        // H:mm or HH:mm, 00:00 to 23:59.
        public static bool ParseTime(string text, out int minutesOfDay)
        {
            minutesOfDay = 0;
            if (text == null) return false;
            string t = text.Trim();
            int colon = t.IndexOf(':');
            if (colon < 1 || colon > 2 || t.Length != colon + 3) return false;
            int h, m;
            if (!Digits(t.Substring(0, colon), out h) || !Digits(t.Substring(colon + 1), out m)) return false;
            if (h > 23 || m > 59) return false;
            minutesOfDay = h * 60 + m;
            return true;
        }

        // ASCII digits only, at most six of them.
        static bool Digits(string s, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(s) || s.Length > 6) return false;
            foreach (char c in s)
            {
                if (c < '0' || c > '9') return false;
                value = value * 10 + (c - '0');
            }
            return true;
        }
    }
}
