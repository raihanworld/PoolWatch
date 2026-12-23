// Self-test checks for automatic runs (spec 12): the task XML against Task Scheduler's validate-only
// check, request parsing, the scheduled-run decision, the run log, every sentence of 5.15 and the
// field checks. Nothing here writes the registry or registers a task: RegisterTask is only ever
// called with flag 1, and the run log is exercised through its pure functions.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace PoolWatch
{
    internal static class AutoTests
    {
        const long MB = 1024L * 1024L, GB = 1024L * MB;

        public static void Run()
        {
            CultureInfo was = Thread.CurrentThread.CurrentCulture;
            try
            {
                // Fixed expectations such as "2.31 GB" and "1,440".
                Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                Guard("auto_xml_checks", XmlChecks);
                Guard("auto_request_checks", RequestChecks);
                Guard("auto_decide_checks", DecideChecks);
                Guard("auto_runlog_checks", RunLogChecks);
                Guard("auto_settings_checks", SettingsChecks);
                Guard("auto_task_state_checks", TaskStateChecks);
                Guard("auto_helper_log_checks", HelperLogChecks);
                Guard("auto_moment_checks", MomentChecks);
                Guard("auto_sentence_checks", SentenceChecks);
                Guard("auto_status_line_checks", StatusLineChecks);
                Guard("auto_schedule_word_checks", ScheduleWordChecks);
                Guard("auto_field_checks", FieldChecks);
                Guard("v21_mode_name_checks", ModeNameChecks);
                Guard("v21_ask_checks", AskChecks);
                Guard("v21_in_use_checks", InUseChecks);
                Guard("v21_windows_fix_checks", WindowsFixChecks);
                Guard("v21_memory_parts_checks", MemoryPartsChecks);
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = was;
            }
        }

        static void Guard(string name, Action a)
        {
            try { a(); }
            catch (Exception ex) { SelfTest.Check(name, false, ex.GetType().Name + ": " + ex.Message); }
        }

        static void Eq(string name, string got, string want)
        {
            SelfTest.Check(name, got == want, "got <" + got + ">, want <" + want + ">");
        }

        static string Hr(int hr)
        {
            return "0x" + hr.ToString("X8", CultureInfo.InvariantCulture);
        }

        // --- task XML (7.3) ------------------------------------------------------------------------

        static AutoSettings Every(int minutes)
        {
            AutoSettings s = new AutoSettings();
            s.On = true;
            s.EveryMinutes = minutes;
            return s;
        }

        static AutoSettings Daily(int at)
        {
            AutoSettings s = new AutoSettings();
            s.On = true;
            s.Daily = true;
            s.DailyAt = at;
            return s;
        }

        // The first part the XML lacks, or null.
        static string Missing(string xml, params string[] parts)
        {
            foreach (string p in parts) if (xml.IndexOf(p, StringComparison.Ordinal) < 0) return p;
            return null;
        }

        static void HasAll(string name, string xml, params string[] parts)
        {
            string m = Missing(xml, parts);
            SelfTest.Check(name, m == null, "missing " + m);
        }

        static void XmlChecks()
        {
            string sid = AutoTask.CurrentSid();
            SelfTest.Check("auto_current_sid", sid.StartsWith("S-1-", StringComparison.Ordinal), "sid <" + sid + ">");
            string realPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PoolWatch", "PoolWatch.exe");
            Eq("auto_protected_folder", AutoTask.ProtectedFolder,
               Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PoolWatch"));
            Eq("auto_task_name_for_mode", AutoTask.TaskName, AppMode.Test ? "PoolWatch test" : "PoolWatch move out of RAM");

            // Validate-only on this PC, with the clock as it is now (what a helper would register).
            DateTime now = DateTime.Now;
            string[] kinds = { "every", "daily", "off" };
            AutoSettings[] settings = { Every(60), Daily(180), new AutoSettings() };
            for (int t = 0; t < 2; t++)
            {
                bool test = t == 1;
                string path = test ? Program.ExePath : realPath;
                for (int k = 0; k < kinds.Length; k++)
                {
                    int hr = AutoTask.Validate(AutoTask.BuildXml(settings[k], sid, path, now, test));
                    SelfTest.Check("auto_xml_" + (test ? "test" : "real") + "_" + kinds[k] + "_validates", hr == 0, "RegisterTask flag 1: " + Hr(hr));
                }
            }
            int every5 = AutoTask.Validate(AutoTask.BuildXml(Every(5), sid, realPath, now, false));
            SelfTest.Check("auto_xml_every_5_minutes_validates", every5 == 0, Hr(every5));
            int every24h = AutoTask.Validate(AutoTask.BuildXml(Every(1440), sid, realPath, now, false));
            SelfTest.Check("auto_xml_every_24_hours_validates", every24h == 0, Hr(every24h));
            string good = AutoTask.BuildXml(Every(60), sid, realPath, now, false);
            int bad = AutoTask.Validate(good.Substring(0, good.Length / 2));
            SelfTest.Check("auto_xml_malformed_fails", bad != 0, "a truncated XML was accepted");
            int bad2 = AutoTask.Validate(good.Replace("<Interval>PT60M</Interval>", "<Interval>sixty</Interval>"));
            SelfTest.Check("auto_xml_bad_interval_fails", bad2 != 0, "an interval of \"sixty\" was accepted");
            string odd = @"C:\Temp\A&B <x>\it's.exe";
            string oddXml = AutoTask.BuildXml(Every(60), sid, odd, now, false);
            int oddHr = AutoTask.Validate(oddXml);
            SelfTest.Check("auto_xml_escapes_text", oddHr == 0 && oddXml.Contains(@"<Command>""C:\Temp\A&amp;B &lt;x&gt;\it&apos;s.exe""</Command>"),
                           Hr(oddHr) + " " + oddXml.Substring(oddXml.IndexOf("<Command>", StringComparison.Ordinal), 60));

            // Content, with a fixed clock.
            DateTime at = new DateTime(2026, 11, 28, 14, 30, 27);
            string x = AutoTask.BuildXml(Every(60), "S-1-5-21-1-2-3-1001", realPath, at, false);
            HasAll("auto_xml_every_content", x,
                   "<?xml version=\"1.0\" encoding=\"UTF-16\"?>",
                   "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">",
                   "<Author>PoolWatch</Author>",
                   "<Description>Moves memory out of RAM on the schedule set in PoolWatch. PoolWatch changes this task itself: switch it off in PoolWatch, on the Schedule tab.</Description>",
                   "<Triggers><TimeTrigger><StartBoundary>2026-11-28T15:30:00</StartBoundary><Enabled>true</Enabled><Repetition><Interval>PT60M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition></TimeTrigger></Triggers>",
                   "<UserId>S-1-5-21-1-2-3-1001</UserId>", "<LogonType>InteractiveToken</LogonType>", "<RunLevel>HighestAvailable</RunLevel>",
                   "<MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>", "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>",
                   "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", "<AllowHardTerminate>true</AllowHardTerminate>",
                   "<StartWhenAvailable>false</StartWhenAvailable>", "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>",
                   "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>",
                   "<AllowStartOnDemand>true</AllowStartOnDemand>", "<Enabled>true</Enabled>", "<Hidden>false</Hidden>",
                   "<RunOnlyIfIdle>false</RunOnlyIfIdle>", "<WakeToRun>false</WakeToRun>", "<ExecutionTimeLimit>PT5M</ExecutionTimeLimit>",
                   "<Priority>6</Priority>", "<Actions Context=\"Author\">",
                   "<Command>\"" + realPath + "\"</Command>", "<Arguments>--task $(Arg0)</Arguments>");
            string late = AutoTask.BuildXml(Every(5), "S-1-5-21-1-2-3-1001", realPath, new DateTime(2026, 11, 28, 23, 58, 59), false);
            HasAll("auto_xml_every_first_run_crosses_midnight", late, "<StartBoundary>2026-11-29T00:03:00</StartBoundary>", "<Interval>PT5M</Interval>");
            string d = AutoTask.BuildXml(Daily(180), "S-1-5-21-1-2-3-1001", realPath, at, false);
            HasAll("auto_xml_daily_content", d,
                   "<Triggers><CalendarTrigger><StartBoundary>2026-11-28T03:00:00</StartBoundary><Enabled>true</Enabled><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger></Triggers>",
                   "<StartWhenAvailable>true</StartWhenAvailable>");
            string o = AutoTask.BuildXml(new AutoSettings(), "S-1-5-21-1-2-3-1001", realPath, at, false);
            SelfTest.Check("auto_xml_off_content", o.Contains("<Triggers />") && !o.Contains("Trigger>") && o.Contains("<StartWhenAvailable>false</StartWhenAvailable>"), o);
            AutoSettings dailyOff = Daily(180);
            dailyOff.On = false;
            string o2 = AutoTask.BuildXml(dailyOff, "S-1-5-21-1-2-3-1001", realPath, at, false);
            SelfTest.Check("auto_xml_off_daily_content", o2.Contains("<Triggers />") && o2.Contains("<StartWhenAvailable>false</StartWhenAvailable>"), "");
            string tx = AutoTask.BuildXml(Every(60), "S-1-5-21-1-2-3-1001", @"C:\x\PoolWatch.exe", at, true);
            HasAll("auto_xml_test_content", tx, "<RunLevel>LeastPrivilege</RunLevel>", "<Arguments>--test-mode --task $(Arg0)</Arguments>",
                   "<Command>\"C:\\x\\PoolWatch.exe\"</Command>");
            SelfTest.Check("auto_xml_test_has_no_highest", !tx.Contains("HighestAvailable"), "");
            string quoted = AutoTask.BuildXml(Every(60), "S-1-5-21-1-2-3-1001", "\"" + realPath + "\"", at, false);
            HasAll("auto_xml_path_quoted_once", quoted, "<Command>\"" + realPath + "\"</Command>");
        }

        // --- request parsing (7.5) -----------------------------------------------------------------

        static void Req(string name, string request, HelperRequest want)
        {
            HelperRequest got = AutoHelper.ParseRequest(request);
            SelfTest.Check(name, got == want, "got " + got + ", want " + want);
        }

        static void RequestChecks()
        {
            Req("auto_request_missing", null, HelperRequest.Scheduled);
            Req("auto_request_empty", "", HelperRequest.Scheduled);
            Req("auto_request_arg0_literal", "$(Arg0)", HelperRequest.Scheduled);
            Req("auto_request_trim", "trim", HelperRequest.Trim);
            Req("auto_request_sync", "sync", HelperRequest.Sync);
            string[] junk = { "nonsense", "TRIM", "Sync", " trim", "trim ", "$(Arg1)", "$(arg0)", "sync;trim", "--trim", "0" };
            StringBuilder wrong = new StringBuilder();
            foreach (string j in junk) if (AutoHelper.ParseRequest(j) != HelperRequest.Unknown) wrong.Append(" <").Append(j).Append('>');
            SelfTest.Check("auto_request_junk", wrong.Length == 0, "taken as a request:" + wrong);
        }

        // --- the scheduled-run decision (7.5) ------------------------------------------------------

        static void Dec(string name, RunDecision got, RunDecision want)
        {
            SelfTest.Check(name, got == want, "got " + got + ", want " + want);
        }

        static void DecideChecks()
        {
            Dec("auto_decide_off_syncs", AutoHelper.Decide(false, 10 * GB, 4096, true, true), RunDecision.Sync);
            Dec("auto_decide_off_syncs_even_when_low", AutoHelper.Decide(false, 1 * GB, 4096, false, false), RunDecision.Sync);
            Dec("auto_decide_below_limit_skips_low", AutoHelper.Decide(true, 3 * GB, 4096, false, false), RunDecision.SkipLow);
            Dec("auto_decide_one_byte_below_limit_skips_low", AutoHelper.Decide(true, 8192 * MB - 1, 8192, false, false), RunDecision.SkipLow);
            Dec("auto_decide_at_limit_moves", AutoHelper.Decide(true, 4096 * MB, 4096, false, false), RunDecision.Move);
            Dec("auto_decide_limit_zero_never_skips", AutoHelper.Decide(true, 0, 0, false, false), RunDecision.Move);
            Dec("auto_decide_low_comes_before_full_screen", AutoHelper.Decide(true, 3 * GB, 4096, true, true), RunDecision.SkipLow);
            Dec("auto_decide_full_screen_skips_when_switch_on", AutoHelper.Decide(true, 10 * GB, 4096, true, true), RunDecision.SkipFullScreen);
            Dec("auto_decide_full_screen_with_limit_zero", AutoHelper.Decide(true, 0, 0, true, true), RunDecision.SkipFullScreen);
            Dec("auto_decide_full_screen_ignored_when_switch_off", AutoHelper.Decide(true, 10 * GB, 4096, false, true), RunDecision.Move);
            Dec("auto_decide_switch_on_nothing_full_screen_moves", AutoHelper.Decide(true, 10 * GB, 4096, true, false), RunDecision.Move);
            Dec("auto_decide_unknown_reading_is_not_low", AutoHelper.Decide(true, -1, 4096, false, false), RunDecision.Move);
            StringBuilder wrong = new StringBuilder();
            for (int state = 0; state <= 8; state++)
            {
                bool want = state == 2 || state == 3 || state == 4;
                if (AutoHelper.IsFullScreenState(state) != want) wrong.Append(' ').Append(state);
            }
            SelfTest.Check("auto_full_screen_states", wrong.Length == 0, "wrong for state" + wrong);
        }

        // --- the run log (7.5) ---------------------------------------------------------------------

        static RunEntry Entry(DateTime utc, bool auto, RunResult r, long resBefore, long resAfter, long useBefore, long useAfter, uint status, int limitMB)
        {
            RunEntry e = new RunEntry();
            e.Utc = utc;
            e.Auto = auto;
            e.Result = r;
            e.ResBefore = resBefore;
            e.ResAfter = resAfter;
            e.UseBefore = useBefore;
            e.UseAfter = useAfter;
            e.Status = status;
            e.LimitMB = limitMB;
            return e;
        }

        static bool Same(RunEntry a, RunEntry b)
        {
            return a != null && b != null && a.Utc == b.Utc && a.Utc.Kind == DateTimeKind.Utc && a.Auto == b.Auto && a.Result == b.Result &&
                   a.ResBefore == b.ResBefore && a.ResAfter == b.ResAfter && a.UseBefore == b.UseBefore && a.UseAfter == b.UseAfter &&
                   a.Status == b.Status && a.LimitMB == b.LimitMB;
        }

        static DateTime Utc(int y, int mo, int d, int h, int mi, int s)
        {
            return new DateTime(y, mo, d, h, mi, s, DateTimeKind.Utc);
        }

        static void RunLogChecks()
        {
            RunEntry moved = Entry(Utc(2026, 11, 28, 8, 35, 7), true, RunResult.Moved, 3758096384, 1342177280, 21474836480, 19864223744, 0, 4096);
            Eq("auto_runlog_format_moved", moved.Format(), "2026-11-28T08:35:07Z|auto|moved|3758096384|1342177280|21474836480|19864223744|00000000|4096");
            RunEntry failed = Entry(Utc(2026, 1, 2, 3, 4, 5), false, RunResult.Failed, 5 * GB, 5 * GB, 9 * GB, 9 * GB, 0xC0000061, 0);
            Eq("auto_runlog_format_failed", failed.Format(), "2026-01-02T03:04:05Z|hand|failed|5368709120|5368709120|9663676416|9663676416|C0000061|0");
            RunEntry low = Entry(Utc(2026, 11, 27, 21, 5, 0), true, RunResult.Low, 1610612736, 1610612736, 8 * GB, 8 * GB, 0, 8192);
            Eq("auto_runlog_format_low", low.Format(), "2026-11-27T21:05:00Z|auto|low|1610612736|1610612736|8589934592|8589934592|00000000|8192");
            RunEntry full = Entry(Utc(2026, 11, 28, 9, 0, 59), true, RunResult.FullScreen, 6 * GB, 6 * GB, 7 * GB, 7 * GB, 0, 2048);
            Eq("auto_runlog_format_fullscreen", full.Format(), "2026-11-28T09:00:59Z|auto|fullscreen|6442450944|6442450944|7516192768|7516192768|00000000|2048");
            RunEntry[] all = { moved, failed, low, full };
            bool round = true;
            foreach (RunEntry e in all)
            {
                RunEntry parsedBack = RunEntry.Parse(e.Format());
                if (!Same(parsedBack, e) || parsedBack.Format() != e.Format()) round = false;
            }
            SelfTest.Check("auto_runlog_format_parse_round_trip", round, "an entry changed on the way through Format and Parse");
            RunEntry local = Entry(new DateTime(2026, 11, 28, 14, 5, 0, DateTimeKind.Local), false, RunResult.Moved, 2, 1, 2, 1, 0, 0);
            RunEntry localBack = RunEntry.Parse(local.Format());
            SelfTest.Check("auto_runlog_local_time_written_as_utc", localBack != null && localBack.Local == local.Utc,
                           local.Format());
            RunEntry lower = RunEntry.Parse("2026-11-28T08:35:07Z|hand|failed|1|1|1|1|c0000061|0");
            SelfTest.Check("auto_runlog_status_hex_either_case", lower != null && lower.Status == 0xC0000061, "");

            string ok = moved.Format();
            string[] bad =
            {
                null, "", "garbage", "|||||||||",
                "2026-11-28T08:35:07Z|auto|moved|1|1|1|1|00000000",
                "2026-11-28T08:35:07Z|auto|moved|1|1|1|1|00000000|4096|extra",
                "2026-11-28 08:35:07Z|auto|moved|1|1|1|1|00000000|4096",
                "2026-11-28T08:35:07|auto|moved|1|1|1|1|00000000|4096",
                "2026-13-28T08:35:07Z|auto|moved|1|1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|Auto|moved|1|1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|auto|skipped|1|1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|auto|moved|-1|1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|auto|moved|+1|1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|auto|moved| 1|1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|auto|moved|1.5|1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|auto|moved||1|1|1|00000000|4096",
                "2026-11-28T08:35:07Z|auto|moved|1|1|1|1|0000000|4096",
                "2026-11-28T08:35:07Z|auto|moved|1|1|1|1|0000000G|4096",
                "2026-11-28T08:35:07Z|auto|moved|1|1|1|1|0x000000|4096",
                "2026-11-28T08:35:07Z|auto|moved|1|1|1|1|00000000|",
                "2026-11-28T08:35:07Z|auto|moved|1|1|1|1|00000000|4k",
                "2026-11-28T08:35:07Z|auto|moved|99999999999999999999|1|1|1|00000000|4096"
            };
            StringBuilder accepted = new StringBuilder();
            foreach (string b in bad) if (RunEntry.Parse(b) != null) accepted.Append(" <").Append(b).Append('>');
            SelfTest.Check("auto_runlog_malformed_lines_rejected", accepted.Length == 0, "accepted:" + accepted);

            List<RunEntry> parsed = RunLog.ParseAll(new string[] { "junk", ok, "", null, failed.Format(), "a|b" });
            SelfTest.Check("auto_runlog_parseall_ignores_malformed", parsed.Count == 2 && Same(parsed[0], moved) && Same(parsed[1], failed),
                           parsed.Count + " entries");
            SelfTest.Check("auto_runlog_parseall_null", RunLog.ParseAll(null).Count == 0, "");

            // Write 25 runs one after another: the newest 20 remain, newest first.
            string[] lines = new string[0];
            DateTime t0 = Utc(2026, 11, 28, 0, 0, 0);
            for (int i = 0; i < 25; i++)
                lines = RunLog.Prepend(lines, Entry(t0.AddMinutes(i), i % 2 == 0, RunResult.Moved, (i + 2) * GB, GB, 10 * GB, 9 * GB, 0, 4096));
            List<RunEntry> back = RunLog.ParseAll(lines);
            bool newestFirst = back.Count == 20;
            for (int i = 0; i < back.Count && newestFirst; i++) newestFirst = back[i].Utc == t0.AddMinutes(24 - i);
            SelfTest.Check("auto_runlog_cap_20", lines.Length == 20 && back.Count == 20, lines.Length + " lines");
            SelfTest.Check("auto_runlog_newest_first", newestFirst, back.Count > 0 ? "first " + back[0].Format() : "empty");
            string[] withJunk = RunLog.Prepend(new string[] { ok, "junk", "", failed.Format() }, low);
            SelfTest.Check("auto_runlog_prepend_drops_malformed", withJunk.Length == 3 && withJunk[0] == low.Format() && withJunk[1] == ok &&
                           withJunk[2] == failed.Format(), string.Join(" / ", withJunk));
            string[] first = RunLog.Prepend(null, moved);
            SelfTest.Check("auto_runlog_prepend_to_nothing", first.Length == 1 && first[0] == ok, "");
            string[] many = new string[30];
            for (int i = 0; i < many.Length; i++) many[i] = ok;
            SelfTest.Check("auto_runlog_parseall_cap_20", RunLog.ParseAll(many).Count == 20, "");

            // The entry that answers a move by hand (spec 6, step 3).
            string hand = failed.Format(), auto = low.Format();
            if (failed.Auto || !low.Auto || !moved.Auto) throw new InvalidOperationException("the fixed entries changed kind");
            Eq("runlog_since_nothing_new", Since(new string[] { ok }, ok, false), "none");
            Eq("runlog_since_hand_on_top", Since(new string[] { hand, ok }, ok, false), hand);
            Eq("runlog_since_hand_under_a_scheduled_run", Since(new string[] { auto, hand, ok }, ok, false), hand);
            Eq("runlog_since_not_an_older_hand", Since(new string[] { auto, ok, hand }, ok, false), "none");
            Eq("runlog_since_first_entry_ever", Since(new string[] { hand }, "", false), hand);
            Eq("runlog_since_scheduled_run", Since(new string[] { hand, auto, ok }, ok, true), auto);
        }

        static string Since(string[] lines, string known, bool auto)
        {
            RunEntry e = RunLog.NewestSince(lines, known, auto);
            return e == null ? "none" : e.Format();
        }

        // --- settings (10, 7.6) --------------------------------------------------------------------

        static string Show(AutoSettings s)
        {
            return (s.On ? "on" : "off") + " " + (s.Daily ? "daily" : "every") + " " + s.EveryMinutes + (s.ShowHours ? "h" : "m") + " at " +
                   s.DailyAt + " below " + s.SkipBelowMB + " full " + (s.SkipFullScreen ? 1 : 0);
        }

        static void SettingsChecks()
        {
            Eq("auto_settings_defaults", Show(AutoSettings.FromValues(-1, null, -1, null, null, -1, -1)), "off every 60h at 180 below 4096 full 1");
            Eq("auto_settings_new_object_is_default", Show(new AutoSettings()), "off every 60h at 180 below 4096 full 1");
            Eq("auto_settings_values_kept", Show(AutoSettings.FromValues(1, "daily", 90, "m", "22:15", 0, 0)), "on daily 90m at 1335 below 0 full 0");
            Eq("auto_settings_edges_kept", Show(AutoSettings.FromValues(1, "every", 1440, "h", "00:00", 65536, 1)), "on every 1440h at 0 below 65536 full 1");
            Eq("auto_settings_low_edges_kept", Show(AutoSettings.FromValues(0, "every", 5, "m", "23:59", 2048, 1)), "off every 5m at 1439 below 2048 full 1");
            Eq("auto_settings_out_of_range_is_default", Show(AutoSettings.FromValues(2, "weekly", 4, "x", "24:00", 65537, 5)), "off every 60h at 180 below 4096 full 1");
            Eq("auto_settings_out_of_range_is_default_2", Show(AutoSettings.FromValues(1, "Daily", 1441, "h", "3:0", -5, 0)), "on every 60h at 180 below 4096 full 0");
            Eq("auto_settings_junk_time_is_default", Show(AutoSettings.FromValues(1, "daily", 60, "h", "soon", 4096, 1)), "on daily 60h at 180 below 4096 full 1");
            Eq("auto_settings_hours_need_whole_hours", Show(AutoSettings.FromValues(1, "every", 90, "h", "03:00", 4096, 1)), "on every 90m at 180 below 4096 full 1");
            AutoSettings a = AutoSettings.FromValues(1, "every", 120, "h", "03:00", 4096, 1);
            AutoSettings c = a.Clone();
            c.EveryMinutes = 5;
            c.On = false;
            SelfTest.Check("auto_settings_clone_is_separate", a.EveryMinutes == 120 && a.On && c.EveryMinutes == 5 && !c.On, "");
        }

        // --- the task's state (7.4) ----------------------------------------------------------------

        static TaskState State(bool exists, string path, int runLevel, bool enabled, int triggers)
        {
            TaskState st = new TaskState();
            st.Exists = exists;
            st.ActionPath = path;
            st.RunLevel = runLevel;
            st.Enabled = enabled;
            st.Triggers = triggers;
            return st;
        }

        static string Flags(TaskState st)
        {
            return (st.Installed ? "I" : "-") + (st.Current ? "C" : "-") + (st.Active ? "A" : "-");
        }

        static void TaskStateChecks()
        {
            string p = @"C:\Program Files\PoolWatch\PoolWatch.exe";
            TaskState st = State(true, "\"C:\\PROGRAM FILES\\PoolWatch\\poolwatch.exe\"", 1, true, 1);
            AutoTask.Evaluate(st, p, false, true);
            Eq("auto_state_installed_current_active", Flags(st), "ICA");
            st = State(true, p, 1, true, 1);
            AutoTask.Evaluate(st, p, false, false);
            Eq("auto_state_old_copy_not_current", Flags(st), "I-A");
            st = State(true, p, 0, true, 1);
            AutoTask.Evaluate(st, p, false, true);
            Eq("auto_state_needs_highest_run_level", Flags(st), "---");
            st = State(true, p, 0, true, 1);
            AutoTask.Evaluate(st, p, true, false);
            Eq("auto_state_test_mode_ignores_run_level_and_copy", Flags(st), "ICA");
            st = State(true, @"C:\Users\x\PoolWatch.exe", 1, true, 1);
            AutoTask.Evaluate(st, p, false, true);
            Eq("auto_state_other_program_not_installed", Flags(st), "---");
            st = State(false, "", 0, false, 0);
            AutoTask.Evaluate(st, p, false, true);
            Eq("auto_state_missing_task", Flags(st), "---");
            st = State(true, p, 1, false, 1);
            AutoTask.Evaluate(st, p, false, true);
            Eq("auto_state_disabled_not_active", Flags(st), "IC-");
            st = State(true, p, 1, true, 0);
            AutoTask.Evaluate(st, p, false, true);
            Eq("auto_state_no_triggers_not_active", Flags(st), "IC-");
            SelfTest.Check("auto_next_run_none_before_1900", AutoTask.NextRunFrom(new DateTime(1899, 12, 30)) == DateTime.MinValue, "");
            DateTime next = new DateTime(2026, 11, 28, 15, 5, 0);
            SelfTest.Check("auto_next_run_kept", AutoTask.NextRunFrom(next) == next, "");
            NextRunFitsChecks();
            SelfTest.Check("auto_same_path_ignores_quotes_and_case", AutoTask.SamePath("\"" + p.ToUpperInvariant() + "\"", p) && !AutoTask.SamePath("", p) &&
                           !AutoTask.SamePath(null, p) && !AutoTask.SamePath(p + "x", p), "");
            string exe = Program.ExePath;
            SelfTest.Check("auto_same_file_compares_contents", AutoTask.SameFile(exe, exe) && !AutoTask.SameFile(exe, typeof(object).Assembly.Location) &&
                           !AutoTask.SameFile(exe, exe + ".missing"), exe);
            Eq("auto_task_arguments", AutoTask.Arguments(false) + " | " + AutoTask.Arguments(true), "--task $(Arg0) | --test-mode --task $(Arg0)");
        }

        // --- the helper log (7.5) ------------------------------------------------------------------

        // After a schedule change the window waits for a next run that fits the new settings, so the
        // task as an earlier change left it is not taken for the result (7.6).
        static void NextRunFitsChecks()
        {
            DateTime saved = new DateTime(2026, 12, 23, 17, 5, 40), now = saved.AddSeconds(3);
            AutoSettings s = new AutoSettings();
            s.Daily = true;
            s.DailyAt = 180;
            SelfTest.Check("next_run_fits_daily", AutoTask.NextRunFits(s, new DateTime(2026, 12, 24, 3, 0, 0), saved, now), "");
            SelfTest.Check("next_run_daily_refuses_another_time", !AutoTask.NextRunFits(s, new DateTime(2026, 12, 23, 22, 5, 0), saved, now), "");
            SelfTest.Check("next_run_daily_refuses_two_days_ahead", !AutoTask.NextRunFits(s, new DateTime(2026, 12, 25, 3, 0, 0), saved, now), "");
            SelfTest.Check("next_run_fits_refuses_none", !AutoTask.NextRunFits(s, DateTime.MinValue, saved, now), "");
            s.Daily = false;
            s.EveryMinutes = 120;
            SelfTest.Check("next_run_fits_every", AutoTask.NextRunFits(s, new DateTime(2026, 12, 23, 19, 5, 0), saved, now), "");
            SelfTest.Check("next_run_fits_every_across_a_minute", AutoTask.NextRunFits(s, new DateTime(2026, 12, 23, 19, 6, 0), saved, saved.AddSeconds(25)), "");
            SelfTest.Check("next_run_every_refuses_the_shorter_one_before", !AutoTask.NextRunFits(s, new DateTime(2026, 12, 23, 17, 10, 0), saved, now), "");
            s.EveryMinutes = 5;
            SelfTest.Check("next_run_every_refuses_the_longer_one_before", !AutoTask.NextRunFits(s, new DateTime(2026, 12, 23, 19, 5, 0), saved, now), "");
        }

        static void HelperLogChecks()
        {
            DateTime t = new DateTime(2026, 11, 28, 14, 5, 7);
            Eq("auto_helper_log_line", HelperLog.Line(t, 1234, AutoHelper.ModeName("$(Arg0)"), "scheduled: moved", 0),
               "2026-11-28 14:05:07 [1234] --task scheduled: scheduled: moved; exit 0");
            Eq("auto_helper_log_line_cleans_control_characters", HelperLog.Line(t, 1, "--task a\r\nb", "x\ty", 740), "2026-11-28 14:05:07 [1] --task a??b: x?y; exit 740");
            Eq("auto_helper_log_line_status_in_hex", HelperLog.Line(t, 1, "--trim", "failed", unchecked((int)0xC0000061)), "2026-11-28 14:05:07 [1] --trim: failed; exit 0xC0000061");
            StringBuilder sb = new StringBuilder();
            int n = 0;
            while (sb.Length <= HelperLog.Limit + 100) sb.Append("line ").Append((++n).ToString("00000", CultureInfo.InvariantCulture)).Append(" of the helper log\r\n");
            string text = sb.ToString();
            string kept = HelperLog.KeepNewerHalf(text);
            string last = "line " + n.ToString("00000", CultureInfo.InvariantCulture) + " of the helper log\r\n";
            SelfTest.Check("auto_helper_log_keeps_newer_half", kept.Length <= text.Length / 2 + 40 && kept.Length >= text.Length / 2 - 40 &&
                           kept.StartsWith("line ", StringComparison.Ordinal) && kept.EndsWith(last, StringComparison.Ordinal),
                           kept.Length + " of " + text.Length + " chars kept");

            // Where an open log really is (7.6).
            const string asked = @"C:\Users\A\AppData\Local\PoolWatch\helper.log";
            SelfTest.Check("log_in_place", LogFile.SamePlace(@"\\?\C:\Users\A\AppData\Local\PoolWatch\helper.log", asked) &&
                           LogFile.SamePlace(@"\\?\D:\Profiles\A\Local\poolwatch\HELPER.LOG", asked) &&
                           LogFile.SamePlace(@"\\?\UNC\server\share\A\PoolWatch\helper.log", asked), "");
            SelfTest.Check("log_led_elsewhere", !LogFile.SamePlace(@"\\?\C:\Windows\System32\helper.log", asked) &&
                           !LogFile.SamePlace(@"\\?\C:\Windows\PoolWatch\other.log", asked) &&
                           !LogFile.SamePlace(@"\\?\C:\Windows\NotPoolWatch\helper.log", asked) && !LogFile.SamePlace("", asked), "");

            // A real file, always the same one, so runs leave nothing new behind.
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PoolWatch.selftest", "PoolWatch", "log.txt");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            System.IO.File.WriteAllText(path, "");
            bool added = LogFile.Append(path, "one\r\n", 1000) && LogFile.Append(path, "two \u2192\r\n", 1000);
            Eq("log_append", added + " " + System.IO.File.ReadAllText(path), "True one\r\ntwo \u2192\r\n");
            LogFile.Append(path, text, HelperLog.Limit);
            string halved = System.IO.File.ReadAllText(path);
            SelfTest.Check("log_append_past_the_limit_keeps_the_newer_half", halved.Length <= text.Length / 2 + 40 && halved.Length > text.Length / 3 &&
                           halved.StartsWith("line ", StringComparison.Ordinal) && halved.EndsWith(last, StringComparison.Ordinal), halved.Length + " chars");
        }

        // --- words (5.14, 5.15) --------------------------------------------------------------------

        static readonly DateTime Now = new DateTime(2026, 11, 28, 14, 30, 0, DateTimeKind.Local);

        static DateTime L(int month, int day, int hour, int minute)
        {
            return new DateTime(2026, month, day, hour, minute, 0, DateTimeKind.Local);
        }

        static RunEntry At(DateTime local, bool auto, RunResult r, long resBefore, long resAfter, long useBefore, long useAfter, uint status, int limitMB)
        {
            return Entry(local.ToUniversalTime(), auto, r, resBefore, resAfter, useBefore, useAfter, status, limitMB);
        }

        static void MomentChecks()
        {
            Eq("auto_moment_today", Words.Moment(L(11, 28, 15, 5), Now, false), "today 15:05");
            Eq("auto_moment_today_capital", Words.Moment(L(11, 28, 15, 5), Now, true), "Today 15:05");
            Eq("auto_moment_today_midnight", Words.Moment(L(11, 28, 0, 0), Now, false), "today 00:00");
            Eq("auto_moment_tomorrow", Words.Moment(L(11, 29, 3, 0), Now, false), "tomorrow 03:00");
            Eq("auto_moment_tomorrow_capital", Words.Moment(L(11, 29, 3, 0), Now, true), "Tomorrow 03:00");
            Eq("auto_moment_another_day", Words.Moment(L(11, 27, 22, 5), Now, false), "27 Nov 22:05");
            Eq("auto_moment_another_day_capital", Words.Moment(L(11, 27, 22, 5), Now, true), "27 Nov 22:05");
            Eq("auto_moment_two_days_ahead", Words.Moment(L(11, 30, 3, 0), Now, false), "30 Nov 03:00");
            Eq("auto_moment_single_digit_day", Words.Moment(L(12, 5, 9, 7), Now, false), "5 Dec 09:07");
            Eq("auto_moment_next_year", Words.Moment(new DateTime(2027, 1, 2, 3, 0, 0), Now, false), "2 Jan 03:00");
            Eq("auto_moment_none", Words.Moment(DateTime.MinValue, Now, true), Fmt.Dash);
            Eq("auto_time_text", Words.TimeText(0) + " " + Words.TimeText(180) + " " + Words.TimeText(905) + " " + Words.TimeText(1439), "00:00 03:00 15:05 23:59");
        }

        static void SentenceChecks()
        {
            string ar = Fmt.Arrow;
            RunEntry moved = At(L(11, 28, 14, 5), true, RunResult.Moved, 3758096384, 1342177280, 20 * GB, 19864223744, 0, 4096);
            RunEntry nothing = At(L(11, 28, 13, 5), false, RunResult.Moved, 2 * GB, 2 * GB + 4096, 20 * GB, 20 * GB, 0, 4096);
            RunEntry low = At(L(11, 27, 22, 5), true, RunResult.Low, 1610612736, 1610612736, 9 * GB, 9 * GB, 0, 4096);
            RunEntry full = At(L(11, 28, 9, 0), true, RunResult.FullScreen, 6 * GB, 6 * GB, 9 * GB, 9 * GB, 0, 2048);
            RunEntry failed = At(L(11, 28, 14, 20), false, RunResult.Failed, 5 * GB, 5 * GB, 9 * GB, 9 * GB, 0xC0000061, 0);
            RunEntry low8 = At(L(11, 26, 3, 0), true, RunResult.Low, 7 * GB, 7 * GB, 9 * GB, 9 * GB, 0, 8192);

            Eq("auto_bill_last_run_moved_today", Words.BillLastRun(moved, Now), "Last run today 14:05: moved 2.25 GB out of RAM.");
            Eq("auto_bill_last_run_nothing_more", Words.BillLastRun(nothing, Now), "Last run today 13:05: nothing more to move.");
            Eq("auto_bill_last_run_low_another_day", Words.BillLastRun(low, Now), "Last run 27 Nov 22:05: skipped, only 1.50 GB in RAM.");
            Eq("auto_bill_last_run_full_screen", Words.BillLastRun(full, Now), "Last run today 09:00: skipped, something was full screen.");
            Eq("auto_bill_last_run_failed", Words.BillLastRun(failed, Now), "Last run today 14:20: failed (code 0xC0000061).");
            Eq("auto_bill_last_run_none", Words.BillLastRun(null, Now), "");

            AutoSettings hourly = Every(60);
            AutoSettings daily = Daily(180);
            Eq("auto_bill_schedule_every_today", Words.BillSchedule(true, hourly, L(11, 28, 15, 5), Now), "Runs by itself every hour. Next run today 15:05.");
            Eq("auto_bill_schedule_daily_tomorrow", Words.BillSchedule(true, daily, L(11, 29, 3, 0), Now), "Runs by itself every day at 03:00. Next run tomorrow 03:00.");
            Eq("auto_bill_schedule_another_day", Words.BillSchedule(true, Every(1440), L(11, 30, 3, 0), Now), "Runs by itself every 24 hours. Next run 30 Nov 03:00.");
            Eq("auto_bill_schedule_off", Words.BillSchedule(false, hourly, L(11, 28, 15, 5), Now), "Automatic runs are off.");
            Eq("auto_bill_schedule_no_next_run", Words.BillSchedule(true, hourly, DateTime.MinValue, Now), "Runs by itself every hour.");

            Eq("auto_next_run_value_today", Words.NextRunValue(true, L(11, 28, 15, 5), Now), "Today 15:05");
            Eq("auto_next_run_value_tomorrow", Words.NextRunValue(true, L(11, 29, 3, 0), Now), "Tomorrow 03:00");
            Eq("auto_next_run_value_another_day", Words.NextRunValue(true, L(12, 1, 3, 0), Now), "1 Dec 03:00");
            Eq("auto_next_run_value_off", Words.NextRunValue(false, L(11, 28, 15, 5), Now), "Off");

            Eq("auto_run_sentence_moved", Words.RunSentence(moved), "Moved 2.25 GB of paged pool out of RAM (3.50 GB " + ar + " 1.25 GB).");
            Eq("auto_run_sentence_nothing_more", Words.RunSentence(nothing), "Ran, but there was nothing more to move (2.00 GB in RAM).");
            Eq("auto_run_sentence_low", Words.RunSentence(low), "Skipped: only 1.50 GB of paged pool was in RAM (limit 4.00 GB).");
            Eq("auto_run_sentence_low_8gb", Words.RunSentence(low8), "Skipped: only 7.00 GB of paged pool was in RAM (limit 8.00 GB).");
            Eq("auto_run_sentence_full_screen", Words.RunSentence(full), "Skipped: something was full screen.");
            Eq("auto_run_sentence_failed", Words.RunSentence(failed), "Windows refused the request (code 0xC0000061).");

            Eq("auto_last_run_value_today", Words.LastRunValue(moved, Now), "Today 14:05. Moved 2.25 GB of paged pool out of RAM (3.50 GB " + ar + " 1.25 GB).");
            Eq("auto_last_run_value_another_day", Words.LastRunValue(low, Now), "27 Nov 22:05. Skipped: only 1.50 GB of paged pool was in RAM (limit 4.00 GB).");
            Eq("auto_last_run_value_failed", Words.LastRunValue(failed, Now), "Today 14:20. Windows refused the request (code 0xC0000061).");
            Eq("auto_last_run_value_none", Words.LastRunValue(null, Now), "None yet.");

            Eq("auto_run_when_today", Words.RunWhen(moved, Now), "Today 14:05");
            Eq("auto_run_when_another_day", Words.RunWhen(low, Now), "27 Nov 22:05");
            Eq("auto_run_kind_scheduled", Words.RunKind(moved), "Scheduled");
            Eq("auto_run_kind_by_hand", Words.RunKind(nothing), "By hand");

            RunEntry fromLog = RunEntry.Parse(moved.Format());
            Eq("auto_run_when_from_the_log_is_local", Words.RunWhen(fromLog, Now), "Today 14:05");

            Eq("auto_move_tooltip", Words.MoveTooltip,
               "Moves memory that Windows can page out, including the paged pool, out of RAM. This is the same action as RAMMap's \"Empty Working Sets\". Programs feel slow for up to a minute afterwards. It does not shrink the pool: only a restart frees leaked pool memory.");
        }

        static void StatusLineChecks()
        {
            string ar = Fmt.Arrow;
            Eq("auto_status_asking_permission", Words.AskingPermission, "Asking Windows for permission" + Fmt.Ellipsis);
            Eq("auto_status_cancelled", Words.Cancelled, "Cancelled. Nothing was changed.");
            Eq("auto_status_moved_by_hand", Words.MovedByHand(3758096384, 1342177280, 20 * GB, 19864223744),
               "Moved out of RAM. Paged pool in RAM: 3.50 GB " + ar + " 1.25 GB. Memory in use: 20.0 GB " + ar + " 18.5 GB. " +
               "Programs take it back in minutes.");
            Eq("auto_notice_moved_from_the_menu", Words.MovedNotice(5551245721, 2104533975),
               "Moved out of RAM. Paged pool in RAM: 5.17 GB " + ar + " 1.96 GB. Programs take it back in minutes.");
            Eq("v21_status_ask_little_in_ram", Words.AskLittleInRam(1288490188),
               "Only 1.20 GB of paged pool is in RAM. Moving now mostly pushes programs' memory out, and they take it back within minutes. Move anyway?");
            Eq("v21_note_modified", Words.Modified(12777527705), "11.9 GB waiting to be written to disk");
            Eq("auto_status_refused", Words.Refused(unchecked((int)0xC0000061)), "Windows refused the request (code 0xC0000061).");
            Eq("auto_status_refused_small_code", Words.Refused(5), "Windows refused the request (code 0x00000005).");
            Eq("auto_status_task_no_answer", Words.TaskNoAnswer, "The Windows task did not answer. Try again.");
            Eq("auto_status_workaround_on", Words.WorkaroundOn, "Workaround turned on.");
            Eq("auto_status_workaround_off", Words.WorkaroundOff, "Workaround turned off.");
            Eq("auto_status_workaround_rejected", Words.WorkaroundRejected, "Windows did not accept the change.");
            Eq("auto_status_keep_it_on", Words.KeepOn, "PoolWatch will keep the workaround on.");
            Eq("auto_status_keep_it_off", Words.KeepOff, "PoolWatch will no longer keep the workaround on.");
            Eq("auto_status_workaround_off_keep_off", Words.WorkaroundOffNoKeep, "Workaround turned off. PoolWatch will no longer keep it on.");
            Eq("auto_status_copied", Words.Copied, "Readings copied.");
            Eq("auto_status_copy_busy", Words.CopyBusy, "Could not copy: the clipboard is in use by another program.");
            Eq("auto_status_auto_on", Words.AutoOnMsg(L(11, 28, 15, 5), Now), "Automatic runs are on. Next run today 15:05.");
            Eq("auto_status_auto_on_tomorrow", Words.AutoOnMsg(L(11, 29, 3, 0), Now), "Automatic runs are on. Next run tomorrow 03:00.");
            Eq("auto_status_auto_off", Words.AutoOffMsg, "Automatic runs are off.");
            Eq("auto_status_saved", Words.Saved, "Saved.");
            Eq("auto_status_saved_next", Words.SavedNext(L(11, 29, 3, 0), Now), "Saved. Next run tomorrow 03:00.");
            Eq("auto_status_saved_next_another_day", Words.SavedNext(L(11, 27, 22, 5), Now), "Saved. Next run 27 Nov 22:05.");
            Eq("auto_status_setup_failed", Words.SetupFailed(unchecked((int)0x80070005)), "Could not set up automatic runs (code 0x80070005).");
            Eq("auto_status_other_account", Words.OtherAccount, "Automatic runs need the Windows account that is signed in to approve the prompt.");
            Eq("auto_status_copy_updated", Words.CopyUpdated, "The copy that runs automatically is up to date.");
            Eq("auto_status_bad_minutes", Words.BadMinutes, "Enter a whole number of minutes from 5 to 1,440.");
            Eq("auto_status_bad_hours", Words.BadHours, "Enter a whole number of hours from 1 to 24.");
            Eq("auto_status_bad_time", Words.BadTime, "Enter a time such as 03:00.");
        }

        static void ScheduleWordChecks()
        {
            Eq("auto_schedule_every_hour", Words.Schedule(Every(60)), "every hour");
            Eq("auto_schedule_every_3_hours", Words.Schedule(Every(180)), "every 3 hours");
            Eq("auto_schedule_every_90_minutes", Words.Schedule(Every(90)), "every 90 minutes");
            Eq("auto_schedule_every_day_at", Words.Schedule(Daily(180)), "every day at 03:00");
            Eq("auto_schedule_every_day_at_evening", Words.Schedule(Daily(22 * 60 + 5)), "every day at 22:05");
            Eq("auto_schedule_every_5_minutes", Words.Schedule(Every(5)), "every 5 minutes");
            Eq("auto_schedule_every_24_hours", Words.Schedule(Every(1440)), "every 24 hours");
            Eq("auto_schedule_every_1439_minutes", Words.Schedule(Every(1439)), "every 1,439 minutes");
            AutoSettings shownInMinutes = Every(120);
            shownInMinutes.ShowHours = false;
            Eq("auto_schedule_hours_whatever_the_unit", Words.Schedule(shownInMinutes), "every 2 hours");
        }

        // --- the fields (5.9) ----------------------------------------------------------------------

        static void Count(string name, string text, bool hours, bool wantOk, int wantMinutes)
        {
            int m;
            bool ok = Words.ParseCount(text, hours, out m);
            SelfTest.Check(name, ok == wantOk && (!ok || m == wantMinutes),
                           "<" + text + "> " + (hours ? "hours" : "minutes") + ": got " + ok + " " + m + ", want " + wantOk + " " + wantMinutes);
        }

        static void Time(string name, string text, bool wantOk, int wantMinutes)
        {
            int m;
            bool ok = Words.ParseTime(text, out m);
            SelfTest.Check(name, ok == wantOk && (!ok || m == wantMinutes), "<" + text + ">: got " + ok + " " + m + ", want " + wantOk + " " + wantMinutes);
        }

        static void FieldChecks()
        {
            Count("auto_field_minutes_4_refused", "4", false, false, 0);
            Count("auto_field_minutes_5", "5", false, true, 5);
            Count("auto_field_minutes_1440", "1440", false, true, 1440);
            Count("auto_field_minutes_1441_refused", "1441", false, false, 0);
            Count("auto_field_minutes_0_refused", "0", false, false, 0);
            Count("auto_field_minutes_empty_refused", "", false, false, 0);
            Count("auto_field_minutes_null_refused", null, false, false, 0);
            Count("auto_field_minutes_spaces_trimmed", " 60 ", false, true, 60);
            Count("auto_field_minutes_6o_refused", "6o", false, false, 0);
            Count("auto_field_minutes_negative_refused", "-5", false, false, 0);
            Count("auto_field_minutes_plus_refused", "+5", false, false, 0);
            Count("auto_field_minutes_decimal_refused", "5.0", false, false, 0);
            Count("auto_field_minutes_huge_refused", "99999999999", false, false, 0);
            Count("auto_field_minutes_word_refused", "soon", false, false, 0);
            Count("auto_field_hours_0_refused", "0", true, false, 0);
            Count("auto_field_hours_1", "1", true, true, 60);
            Count("auto_field_hours_2", "2", true, true, 120);
            Count("auto_field_hours_24", "24", true, true, 1440);
            Count("auto_field_hours_25_refused", "25", true, false, 0);
            Count("auto_field_hours_empty_refused", "", true, false, 0);
            Count("auto_field_hours_fraction_refused", "1.5", true, false, 0);
            Time("auto_field_time_3_00", "3:00", true, 180);
            Time("auto_field_time_03_00", "03:00", true, 180);
            Time("auto_field_time_23_59", "23:59", true, 1439);
            Time("auto_field_time_00_00", "00:00", true, 0);
            Time("auto_field_time_0_00", "0:00", true, 0);
            Time("auto_field_time_spaces_trimmed", " 03:00 ", true, 180);
            Time("auto_field_time_24_00_refused", "24:00", false, 0);
            Time("auto_field_time_25_00_refused", "25:00", false, 0);
            Time("auto_field_time_3_0_refused", "3:0", false, 0);
            Time("auto_field_time_12_60_refused", "12:60", false, 0);
            Time("auto_field_time_empty_refused", "", false, 0);
            Time("auto_field_time_null_refused", null, false, 0);
            Time("auto_field_time_003_00_refused", "003:00", false, 0);
            Time("auto_field_time_3_000_refused", "3:000", false, 0);
            Time("auto_field_time_no_hour_refused", ":30", false, 0);
            Time("auto_field_time_dot_refused", "3.00", false, 0);
            Time("auto_field_time_letters_refused", "ab:cd", false, 0);
            Time("auto_field_time_number_only_refused", "300", false, 0);
        }

        // --- 2.1 ---------------------------------------------------------------------------------

        // 7.5: the helper log names a request by what it means.
        static void ModeNameChecks()
        {
            Eq("v21_mode_name_arg0_literal", AutoHelper.ModeName("$(Arg0)"), "--task scheduled");
            Eq("v21_mode_name_missing", AutoHelper.ModeName(null), "--task scheduled (no request)");
            Eq("v21_mode_name_empty", AutoHelper.ModeName(""), "--task scheduled (empty request)");
            Eq("v21_mode_name_trim", AutoHelper.ModeName("trim"), "--task trim");
            Eq("v21_mode_name_sync", AutoHelper.ModeName("sync"), "--task sync");
            Eq("v21_mode_name_junk_as_given", AutoHelper.ModeName("$(arg0)"), "--task $(arg0)");
            Eq("v21_task_xml_keeps_the_literal", AutoTask.Arguments(false), "--task $(Arg0)");
        }

        // Section 6, "Asking first": below the skip limit, or 1 GB when that is 0; never on an
        // unknown reading.
        static void AskChecks()
        {
            SelfTest.Check("v21_ask_below_limit", AutoHelper.AskFirst(3 * GB, 4096), "");
            SelfTest.Check("v21_ask_not_at_limit", !AutoHelper.AskFirst(4 * GB, 4096), "");
            SelfTest.Check("v21_ask_not_above_limit", !AutoHelper.AskFirst(5 * GB, 4096), "");
            SelfTest.Check("v21_ask_limit_2_gb", AutoHelper.AskFirst(2 * GB - 1, 2048) && !AutoHelper.AskFirst(2 * GB, 2048), "");
            SelfTest.Check("v21_ask_never_skip_means_1_gb", AutoHelper.AskFirst(1 * GB - 1, 0) && !AutoHelper.AskFirst(1 * GB, 0) && AutoHelper.AskLimitMB(0) == 1024, "");
            SelfTest.Check("v21_ask_not_on_unknown", !AutoHelper.AskFirst(double.NaN, 4096) && !AutoHelper.AskFirst(-1, 4096), "");
            SelfTest.Check("v21_ask_zero_in_ram", AutoHelper.AskFirst(0, 4096), "");
        }

        // Section 4: total - available - modified; without a modified count, the 2.0 formula.
        static void InUseChecks()
        {
            SelfTest.Check("v21_in_use_leaves_out_modified", Sampler.InUsePages(1000, 300, 200) == 500, "got " + Sampler.InUsePages(1000, 300, 200));
            SelfTest.Check("v21_in_use_without_class80", Sampler.InUsePages(1000, 300, -1) == 700, "got " + Sampler.InUsePages(1000, 300, -1));
            SelfTest.Check("v21_in_use_never_negative", Sampler.InUsePages(1000, 900, 300) == 0, "got " + Sampler.InUsePages(1000, 900, 300));
            SelfTest.Check("v21_in_use_unknown", double.IsNaN(Sampler.InUsePages(0, 300, 10)) && double.IsNaN(Sampler.InUsePages(1000, -1, 10)), "");
            // The reading of 2026-12-03 in MB: Task Manager's In use 29,050, Modified 197, Standby
            // 33,769 and Free 17 make 63,033 of 63,032 (rounding).
            long mb = 1024 * 1024 / 4096;
            double inUse = Sampler.InUsePages(63032 * mb, (33769 + 17) * mb, 197 * mb) / mb;
            SelfTest.Check("v21_in_use_task_manager_example", Math.Abs(inUse - 29049) < 0.5, "got " + inUse + " MB");
        }

        // Section 8, Microsoft's fix: every row of the table.
        static void WindowsFixChecks()
        {
            Eq("v21_fix_26200_8655", WindowsFix.Line(26200, 8655),
               "Microsoft fixed this leak in Windows build 26200.10075 (KB5132057). This PC has 26200.8655.");
            Eq("v21_fix_26100_10074", WindowsFix.Line(26100, 10074),
               "Microsoft fixed this leak in Windows build 26100.10075 (KB5132057). This PC has 26100.10074.");
            Eq("v21_fix_26200_10075", WindowsFix.Line(26200, 10075), "Windows has Microsoft's fix (build 26200.10075). The workaround is no longer needed.");
            Eq("v21_fix_26100_12000", WindowsFix.Line(26100, 12000), "Windows has Microsoft's fix (build 26100.12000). The workaround is no longer needed.");
            Eq("v21_fix_26300_10000", WindowsFix.Line(26300, 10000), "Microsoft fixed this leak in Windows build 26300.10075 (KB5132057). This PC has 26300.10000.");
            Eq("v21_fix_26300_10075", WindowsFix.Line(26300, 10075), "Windows has Microsoft's fix (build 26300.10075). The workaround is no longer needed.");
            Eq("v21_fix_above_26300", WindowsFix.Line(26400, 1), "Windows has Microsoft's fix (build 26400.1). The workaround is no longer needed.");
            Eq("v21_fix_not_judged_22631", WindowsFix.Line(22631, 4460), "");
            Eq("v21_fix_not_judged_26150", WindowsFix.Line(26150, 20000), "");
            Eq("v21_fix_not_judged_unreadable", WindowsFix.Line(26200, -1) + WindowsFix.Line(-1, 10075), "");
            Eq("v21_fix_words", WindowsFix.Word(26200, 8655) + " " + WindowsFix.Word(26200, 10075) + " " + WindowsFix.Word(-1, -1), "no yes unknown");
        }

        // 5.7 part 7: grouping, names, the top three and Other, as pure functions.
        static void MemoryPartsChecks()
        {
            Eq("v21_program_name_exe", ProgramMemory.Display("Code.exe"), "Code");
            Eq("v21_program_name_exe_upper", ProgramMemory.Display("SETUP.EXE"), "SETUP");
            Eq("v21_program_name_wsl", ProgramMemory.Display("vmmemWSL"), "WSL and Docker");
            Eq("v21_program_name_compression", ProgramMemory.Display("Memory Compression"), "Compressed memory");
            Eq("v21_program_name_plain", ProgramMemory.Display("System"), "System");

            using (ProgramMemory pm = new ProgramMemory())
            {
                pm.Begin();
                pm.Add("Code.exe", 100 * MB);
                pm.Add("code.EXE", 50 * MB);
                pm.Add("vmmemWSL", 120 * MB);
                pm.Add("Memory Compression", 30 * MB);
                pm.Add("chrome.exe", 10 * MB);
                pm.Add("chrome.exe", 15 * MB);
                pm.Add("System", 0);
                pm.Finish();
                string got = pm.TopName(0) + "=" + pm.TopBytes(0) / MB + ", " + pm.TopName(1) + "=" + pm.TopBytes(1) / MB + ", " +
                             pm.TopName(2) + "=" + pm.TopBytes(2) / MB + ", others=" + pm.OthersBytes / MB + ", total=" + pm.PrivateTotal / MB;
                Eq("v21_program_grouping_top_three", got, "Code=150, WSL and Docker=120, Compressed memory=30, others=25, total=325");
                int made = pm.NamesMade;
                pm.Begin();
                pm.Add("chrome.exe", 400 * MB);
                pm.Add("CODE.exe", 1 * MB);
                pm.Finish();
                got = pm.TopName(0) + "=" + pm.TopBytes(0) / MB + ", " + pm.TopName(1) + "=" + pm.TopBytes(1) / MB + ", " +
                      (pm.TopName(2) ?? "none") + ", others=" + pm.OthersBytes / MB;
                Eq("v21_program_grouping_second_pass", got, "chrome=400, Code=1, none, others=0");
                SelfTest.Check("v21_program_names_reused", pm.NamesMade == made, "made " + (pm.NamesMade - made) + " new names for known programs");
            }

            MemoryParts parts = new MemoryParts();
            string[] abc = { "a", "b", "c" };
            double[] amounts = { 5 * GB, 3 * GB, 2 * GB };
            parts.Set(20 * GB, true, abc, amounts, 4 * GB, 1 * GB, 1.5 * GB, 0.5 * GB);
            SelfTest.Check("v21_parts_other_is_the_rest", Math.Abs(parts.Amounts[7] - 3 * GB) < 1, "other " + parts.Amounts[7] / GB + " GB");
            parts.Set(10 * GB, true, abc, amounts, 4 * GB, 1 * GB, 1.5 * GB, 0.5 * GB);
            SelfTest.Check("v21_parts_other_never_negative", parts.Amounts[7] == 0, "other " + parts.Amounts[7]);
            parts.Set(20 * GB, false, abc, amounts, 4 * GB, 1 * GB, 1.5 * GB, 0.5 * GB);
            SelfTest.Check("v21_parts_class5_failed_dashes", double.IsNaN(parts.Amounts[0]) && double.IsNaN(parts.Amounts[3]) && double.IsNaN(parts.Amounts[7]) &&
                           parts.Amounts[4] == 1 * GB && parts.Label(0) == "", "");
            parts.Set(20 * GB, true, new string[] { "a", "b", null }, amounts, 4 * GB, 1 * GB, 1.5 * GB, 0.5 * GB);
            SelfTest.Check("v21_parts_two_programs_only", double.IsNaN(parts.Amounts[2]) && Math.Abs(parts.Amounts[7] - 5 * GB) < 1, "other " + parts.Amounts[7] / GB + " GB");
            Eq("v21_parts_labels", string.Join("|", MemoryParts.FixedLabels), "All other programs|Paged pool in RAM|Non-paged pool|File cache|Other");
        }
    }
}
