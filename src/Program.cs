// Entry point and command-line modes (spec section 9). Only the plain launch is single-instance.
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PoolWatch
{
    internal static class Program
    {
        static string exePath;

        public static string ExePath
        {
            get
            {
                if (exePath == null) exePath = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
                return exePath;
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            // --test-mode, when present, is the first argument and may precede any mode (7.7).
            if (args.Length > 0 && string.Equals(args[0], "--test-mode", StringComparison.OrdinalIgnoreCase))
            {
                AppMode.Test = true;
                args = WithoutFirst(args);
                if (args.Length > 0 && string.Equals(args[0], "--on-screen", StringComparison.OrdinalIgnoreCase))
                {
                    AppMode.OnScreen = true;
                    args = WithoutFirst(args);
                }
            }
            // Keep it on (section 8): a window or tray start makes the direct call first of all,
            // before anything that could end this process's start-up right.
            if (FltAtStart.ForMode(args.Length == 0 ? null : args[0])) FltAtStart.Run();
            ErrorLog.Mode = args.Length == 0 ? "window" : args[0].ToLowerInvariant();
            // Any mode: an error on another thread is logged and ends the process quietly, never
            // with Windows' or .NET's error dialog (spec 5.15).
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                ErrorLog.Write("unhandled", e.ExceptionObject);
                if (shotErrorFile != null)
                {
                    try { File.WriteAllText(shotErrorFile, Convert.ToString(e.ExceptionObject)); }
                    catch (Exception) { }
                }
                Environment.Exit(ErrorLog.ExitCode);
            };
            try
            {
                return Dispatch(args);
            }
            catch (Exception ex)
            {
                ErrorLog.Write("main", ex);
                return ErrorLog.ExitCode;
            }
        }

        static string[] WithoutFirst(string[] args)
        {
            string[] rest = new string[args.Length - 1];
            Array.Copy(args, 1, rest, 0, rest.Length);
            return rest;
        }

        static string shotErrorFile;

        static int Dispatch(string[] args)
        {
            if (args.Length == 0) return RunWindow(Start.Window);
            string mode = args[0].ToLowerInvariant();
            string a1 = args.Length > 1 ? args[1] : null;
            string a2 = args.Length > 2 ? args[2] : null;
            switch (mode)
            {
                case "--background": return RunWindow(Start.Background);
                case "--tray": return RunWindow(Start.Tray);
                case "--quit": return Quit();
                case "--trim": return AutoHelper.Trim();
                case "--task": return AutoHelper.Task(a1);
                case "--task-install": return a1 == null ? 2 : AutoHelper.TaskInstall(a1);
                case "--auto-status": return AutoHelper.AutoStatus(a1);
                case "--auto-request": return a1 == null ? 1 : AutoHelper.AutoRequest(a1);
                case "--workaround": return Flt.RunCommand(a1, a2);
                case "--flt-child": return a1 == null ? 1 : Flt.RunChild(a1, a2);
                case "--logon": return Flt.RunLogon();
                case "--dump": return a1 == null ? 2 : Dump.Run(a1);
                case "--selftest": return a1 == null ? 2 : SelfTest.Run(a1);
                case "--shot": return RunShot(args);
            }
            return 2;
        }

        enum Start { Window, Background, Tray }

        // One PoolWatch at a time (section 2). A second plain launch asks the first to show its
        // window; a second launch with --background asks it to show it without activating it;
        // a second --tray start does nothing.
        static int RunWindow(Start how)
        {
            bool created;
            using (Mutex mutex = new Mutex(true, AppMode.WindowMutex, out created))
            {
                if (!created)
                {
                    if (how == Start.Window) SignalFirstInstance(AppMode.ShowEvent, true);
                    else if (how == Start.Background) SignalFirstInstance(AppMode.ShowQuietEvent, false);
                    return 0;
                }
                // Start with Windows (5.18): only a real normal-mode window or --tray start switches it
                // on the first time and keeps the Run value pointing at this exe.
                if (!AppMode.Test) StartWithWindowsAtStart();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                // An error on the window's thread is logged, shown on the status line, and the window
                // carries on.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    ErrorLog.Write("window", e.Exception);
                    MainForm f = MainForm.Instance;
                    if (f != null) f.ReportUnexpected();
                };
                using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, AppMode.ShowEvent))
                using (EventWaitHandle quiet = new EventWaitHandle(false, EventResetMode.AutoReset, AppMode.ShowQuietEvent))
                using (EventWaitHandle quit = new EventWaitHandle(false, EventResetMode.AutoReset, AppMode.QuitEvent))
                using (Sampler sampler = new Sampler())
                using (MainForm form = new MainForm(sampler, null, how == Start.Background))
                {
                    // The window's handle exists from the start, also when no window is shown
                    // (--tray): signals and background work post to it. Creating it shows nothing.
                    IntPtr handle = form.Handle;
                    GC.KeepAlive(handle);
                    form.AttachSignals(show, quiet, quit);
                    form.StartTray();
                    form.StartSampling();
                    // No separate sign-in duty: with "Keep it on" the window's watcher puts the
                    // workaround back from its first tick (section 8).
                    ApplicationContext context = new ApplicationContext();
                    form.FormClosed += delegate { context.ExitThread(); };
                    if (how != Start.Tray) form.Visible = true;
                    Application.Run(context);
                }
                GC.KeepAlive(mutex);
            }
            return 0;
        }

        static void StartWithWindowsAtStart()
        {
            if (Settings.GetInt("StartWithWindows", -1) == -1) Settings.SetInt("StartWithWindows", 1);
            if (Settings.GetInt("StartWithWindows", 0) == 1) RunKey.Apply(ExePath);
        }

        static void SignalFirstInstance(string eventName, bool foreground)
        {
            // A plain second launch lets the first window come to the front: this process was just
            // started by the user and may hand its foreground right on. A --background one does not.
            if (foreground && !AppMode.OffScreen) Native.AllowSetForegroundWindow(-1);
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    using (EventWaitHandle ev = EventWaitHandle.OpenExisting(eventName))
                    {
                        ev.Set();
                        return;
                    }
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    return;
                }
            }
        }

        static int Quit()
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(AppMode.QuitEvent)) ev.Set();
            }
            catch (WaitHandleCannotBeOpenedException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            return 0;
        }

        static int RunShot(string[] args)
        {
            ShotOptions o = new ShotOptions();
            o.Png = args.Length > 1 ? args[1] : null;
            if (string.IsNullOrEmpty(o.Png)) return 2;
            for (int i = 2; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                string next = i + 1 < args.Length ? args[i + 1] : null;
                switch (a)
                {
                    case "--theme":
                        if (next == null) return 2;
                        o.Theme = next.ToLowerInvariant() == "light" ? 2 : 1;
                        i++;
                        break;
                    case "--scale":
                        if (next == null || !float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out o.Scale) || o.Scale < 0.5f || o.Scale > 4f) return 2;
                        i++;
                        break;
                    case "--size":
                    {
                        if (next == null) return 2;
                        string[] p = next.ToLowerInvariant().Split('x');
                        if (p.Length != 2 || !int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out o.Width) ||
                            !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out o.Height)) return 2;
                        i++;
                        break;
                    }
                    case "--seconds":
                        if (next == null || !double.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out o.Seconds)) return 2;
                        i++;
                        break;
                    case "--demo":
                        o.Demo = true;
                        break;
                    case "--auto-off":
                        o.AutoOff = true;
                        break;
                    case "--hover":
                        if (next == null || !double.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out o.Hover)) return 2;
                        i++;
                        break;
                    case "--sort":
                        if (next == null) return 2;
                        o.SortGrowth = next.ToLowerInvariant() == "growth";
                        i++;
                        break;
                    case "--view":
                        if (next == null || Array.IndexOf(MainForm.ViewKeys, next.ToLowerInvariant()) < 0) return 2;
                        o.View = next.ToLowerInvariant();
                        i++;
                        break;
                    case "--signed-in-ago":
                        if (next == null || !double.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out o.SignedInAgo)) return 2;
                        i++;
                        break;
                    case "--describe":
                        if (next == null) return 2;
                        o.Describe = next;
                        i++;
                        break;
                    default:
                        return 2;
                }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // A shot never shows Windows Forms' error dialog: the error goes to a file and the
            // process ends.
            string errorFile = o.Png + ".error.txt";
            shotErrorFile = errorFile;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                ErrorLog.Write("shot", e.Exception);
                try { File.WriteAllText(errorFile, e.Exception.ToString()); }
                catch (Exception) { }
                Environment.Exit(ErrorLog.ExitCode);
            };
            using (Sampler sampler = new Sampler())
            using (MainForm form = new MainForm(sampler, o, false))
            {
                Application.Run(form);
                return form.ShotExitCode;
            }
        }
    }

    internal static class Dump
    {
        // --dump: two samples one second apart; the second is written.
        public static int Run(string file)
        {
            StringBuilder sb = new StringBuilder();
            using (Sampler s = new Sampler())
            {
                Thread.Sleep(1000);
                s.Sample();
                Sample c = s.Current;
                Line(sb, "poolwatch_dump", "1");
                Line(sb, "page_size", s.PageSize.ToString(CultureInfo.InvariantCulture));
                Line(sb, "phys_total_bytes", Fmt.Inv(s.PhysicalTotalBytes, "0"));
                Line(sb, "avail_bytes", Fmt.Inv(c.AvailableBytes, "0"));
                Line(sb, "in_use_bytes", Fmt.Inv(c.InUseBytes, "0"));
                Line(sb, "standby_bytes", Fmt.Inv(c.StandbyBytes, "0"));
                Line(sb, "modified_bytes", Fmt.Inv(c.ModifiedBytes, "0"));
                Line(sb, "free_bytes", Fmt.Inv(c.FreeBytes, "0"));
                Line(sb, "commit_bytes", Fmt.Inv(c.CommitBytes, "0"));
                Line(sb, "commit_limit_bytes", Fmt.Inv(c.CommitLimitBytes, "0"));
                Line(sb, "paged_pool_bytes", Fmt.Inv(c.PagedBytes, "0"));
                Line(sb, "paged_pool_resident_bytes", Fmt.Inv(c.PagedResidentBytes, "0"));
                Line(sb, "nonpaged_pool_bytes", Fmt.Inv(c.NonPagedBytes, "0"));
                Line(sb, "cpu_total_pct", Fmt.Inv(c.CpuTotalPct, "0.00"));
                Line(sb, "cpu_kernel_pct", Fmt.Inv(c.CpuKernelPct, "0.00"));
                Line(sb, "process_starts_per_sec", Fmt.Inv(c.ProcessStartsPerSec, "0.00"));
                Line(sb, "tokens_held", Fmt.Inv(c.TokensHeld, "0"));
                Line(sb, "tokens_leaked_per_sec", Fmt.Inv(TokenRate.Display(c.TokensLeakedReadout), "0.00"));
                uint flt;
                Line(sb, "flt_live_ms", Flt.TryGet(out flt) ? flt.ToString(CultureInfo.InvariantCulture) : "");
                Line(sb, "resident_available", s.ResidentAvailable ? "True" : "False");
                Line(sb, "file_cache_bytes", Fmt.Inv(c.FileCacheBytes, "0"));
                using (ProgramMemory pm = new ProgramMemory())
                {
                    bool ok = pm.Refresh();
                    Line(sb, "programs_private_bytes", ok ? pm.PrivateTotal.ToString(CultureInfo.InvariantCulture) : "");
                    Line(sb, "programs_status", "0x" + pm.Status.ToString("X8", CultureInfo.InvariantCulture));
                }
                int build, ubr;
                WindowsFix.Read(out build, out ubr);
                Line(sb, "windows_build", build >= 0 && ubr >= 0 ? build.ToString(CultureInfo.InvariantCulture) + "." + ubr.ToString(CultureInfo.InvariantCulture) : "");
                Line(sb, "windows_fix", WindowsFix.Word(build, ubr));
                Line(sb, "tag_count", s.TagStatus == 0 ? s.TagEntryCount.ToString(CultureInfo.InvariantCulture) : "");
                int n = s.TagStatus == 0 ? s.TagEntryCount : 0;
                for (int i = 0; i < n; i++)
                {
                    string tag = Tags.Name(s.TagKey(i));
                    uint pa = s.PagedAllocs(i), pf = s.PagedFrees(i);
                    long pu = s.PagedBytes(i);
                    if (pu != 0 || pa != 0) TagLine(sb, tag, 'P', pa, pf, pu);
                    uint na = s.NonPagedAllocs(i), nf = s.NonPagedFrees(i);
                    long nu = s.NonPagedBytes(i);
                    if (nu != 0 || na != 0) TagLine(sb, tag, 'N', na, nf, nu);
                }
            }
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            return 0;
        }

        static void Line(StringBuilder sb, string key, string value)
        {
            sb.Append(key).Append('=').Append(value).Append("\r\n");
        }

        static void TagLine(StringBuilder sb, string tag, char pool, uint allocs, uint frees, long bytes)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            sb.Append("tag=").Append(tag).Append('|').Append(pool).Append('|')
              .Append(allocs.ToString(inv)).Append('|').Append(frees.ToString(inv)).Append('|')
              .Append(Tags.Outstanding(allocs, frees).ToString(inv)).Append('|').Append(bytes.ToString(inv)).Append("\r\n");
        }
    }
}
