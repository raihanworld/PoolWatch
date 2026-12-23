// The window (spec 5): top bar, four views, the sample timer, and everything the owner can do.
// Task Scheduler and elevated helpers are only ever touched off the UI thread (7.4).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class ShotOptions
    {
        public string Png;
        public int Theme;          // 0 system, 1 dark, 2 light
        public float Scale;        // 0 = the monitor's
        public int Width = 1180, Height = 860;
        public double Seconds = 3;
        public bool Demo;
        public double Hover = -1;
        public bool SortGrowth;
        public string View = "monitor";
        public bool AutoOff;
        public string Describe;
        public double SignedInAgo = -1;    // minutes; with --demo, the sign-in time (5.7)
    }

    internal sealed class MainForm : Form
    {
        const int WmDpiChanged = 0x02E0, WmSettingChange = 0x001A;
        const int WsExNoActivate = 0x08000000, WsExToolWindow = 0x00000080, WsExTopMost = 0x00000008, WsExAppWindow = 0x00040000;
        const int WmActivate = 0x0006;
        public static readonly string[] ViewKeys = { "monitor", "tags", "schedule", "settings" };

        readonly AppState app = new AppState();
        readonly Sampler sampler;
        readonly TopBar bar;
        readonly MonitorView monitor;
        readonly TagsView tags;
        readonly ScheduleView schedule;
        readonly SettingsView settings;
        readonly ViewBase[] views;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly ToolTip tip = new ToolTip();
        readonly ShotOptions shot;
        bool background;              // the window is shown (or will be) without activation and gated
        readonly bool offScreen;      // test mode: outside every display, never activated (7.7)
        bool gatedEver;               // the focus gate was closed at least once (Describe)
        Tray tray;
        bool exiting;                 // a real exit: Exit, --quit, the end of the session
        bool everShown;
        bool moveFromMenu;
        DateTime lastErrorNotice = DateTime.MinValue;

        // Keep it on (section 8).
        KeepState keep = new KeepState();
        OffNotice offNotice = new OffNotice();
        KeepAttempt keepAttempt;
        uint lastSeen;
        bool seenAny;

        // For the timing harness only: treat the never-shown window as shown.
        static bool assumeShown;
        public static bool AssumeShown { get { return assumeShown; } set { assumeShown = value; } }
        readonly int describeMsg;
        bool restoredBounds, restoredSize;
        Size shotClient;

        float scale = 1f;
        bool dark;
        int current;
        bool firstTick = true;
        long tickCount;
        double lastTable = -1e9, lastTray = -1e9, shotStart;

        // Move out of RAM (section 6).
        bool askFromMenu;                     // the question was opened by the icon's menu
        ProgramMemory programs;               // the bill pane's Memory in use part (5.7), made on first use
        double lastParts = -1e9;
        Process trimProcess;
        double moveStarted;
        double moveBeforeResident, moveBeforeInUse;
        string moveLogTop;                    // run log top line when a task request was made
        int reportCountdown;

        // Automatic runs (7.4).
        bool taskReading;
        double taskWatchUntil = -1;
        Func<TaskState, bool> taskExpect;
        Action<TaskState> taskExpected;
        string logTop = "";
        DateTime passedRun = DateTime.MinValue;
        DateTime scheduleSaved = DateTime.MinValue;     // the last schedule change
        double passedRead = -1e9;

        RegisteredWaitHandle showWait, quietWait, quitWait;

        public int ShotExitCode = 1;

        // The window, for the error handler of Program (null in shots and helpers).
        public static MainForm Instance;

        public MainForm(Sampler sampler, ShotOptions shot, bool background)
        {
            if (shot == null) Instance = this;
            offScreen = shot == null && AppMode.OffScreen;
            if (offScreen) background = true;
            // --background: no control may take the focus until the person activates the window.
            if (background)
            {
                FocusGate.Set(false, null);
                gatedEver = true;
            }
            this.sampler = sampler;
            this.shot = shot;
            this.background = background;
            AutoScaleMode = AutoScaleMode.None;
            Text = AppMode.Title;
            KeyPreview = true;
            try { Icon = Icon.ExtractAssociatedIcon(Program.ExePath); }
            catch (Exception) { }
            describeMsg = Native.RegisterWindowMessageW("PoolWatch.Describe");

            app.PhysTotalBytes = sampler.PhysicalTotalBytes;
            app.ResidentAvailable = sampler.ResidentAvailable;
            int build, ubr;
            WindowsFix.Read(out build, out ubr);
            app.FixLine = WindowsFix.Line(build, ubr);
            if (shot != null)
            {
                app.SortGrowth = shot.SortGrowth;
                current = Math.Max(0, Array.IndexOf(ViewKeys, shot.View));
                app.Skin.Anim.Enabled = false;
            }
            else
            {
                LoadSettings();
            }
            dark = DarkWanted();
            app.Skin.Ui = new Ui(1f, dark);
            app.Skin.Anim.Paused = delegate { return WindowState == FormWindowState.Minimized || !Visible; };
            if (shot == null) app.Skin.Anim.Enabled = Native.AnimationsWanted();
            BackColor = app.Skin.Ui.P.Rule;

            bar = new TopBar(app);
            monitor = new MonitorView(app);
            tags = new TagsView(app);
            schedule = new ScheduleView(app);
            settings = new SettingsView(app);
            views = new ViewBase[] { monitor, tags, schedule, settings };
            Controls.Add(bar);
            foreach (ViewBase v in views)
            {
                v.Visible = false;
                Controls.Add(v);
            }
            WireEvents();
            tip.OwnerDraw = true;
            tip.Draw += DrawTip;
            tip.Popup += SizeTip;
            tip.AutoPopDelay = 30000;
            tip.InitialDelay = 600;
            tip.SetToolTip(monitor.GutterMove, Words.MoveTooltip);
            tip.SetToolTip(monitor.BillMove, Words.MoveTooltip);
            tip.SetToolTip(schedule.MoveNow, Words.MoveTooltip);

            ReadFlt();
            if (shot == null)
            {
                // Start with Windows shows on when its setting is 1 and the Run value points at this exe
                // (with either command).
                bool here = !AppMode.Test && RunKey.PointsHere(Program.ExePath);
                // Keep it on shows on when ApplyAtSignIn is 1 (the test key in test mode).
                app.SignInChecked = Settings.GetInt("ApplyAtSignIn", 0) == 1;
                // The call made at the very start of this process (section 8) is already logged.
                if (FltAtStart.Tried && FltAtStart.After != uint.MaxValue)
                {
                    lastSeen = FltAtStart.After;
                    seenAny = true;
                    if (FltAtStart.Credited) app.FltSetByUs++;
                }
                app.SignInTime = SignIn.Time();
                app.StartWithWindows = here && Settings.GetInt("StartWithWindows", 0) == 1;
                app.RunLog = RunLog.Read();
                logTop = TopLine();
            }
            timer.Tick += OnTick;

            if (shot != null)
            {
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                Location = BeyondDisplays;
                FormBorderStyle = FormBorderStyle.None;
            }
            else
            {
                // No AutoScroll (5.4): every view's layout is a function of the client size.
                restoredBounds = RestoreWindow();
                if (!restoredBounds) StartPosition = FormStartPosition.WindowsDefaultLocation;
                if (offScreen)
                {
                    StartPosition = FormStartPosition.Manual;
                    Location = BeyondDisplays;
                }
            }
            ShowView(current, false);
            SyncAll();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                if (shot != null) cp.ExStyle |= WsExNoActivate | WsExToolWindow;
                // Not through ShowInTaskbar: that gives the window a hidden owner, and then no tool
                // (Process.MainWindowHandle, the tests) finds it as the process's main window.
                if (offScreen) cp.ExStyle = (cp.ExStyle & ~WsExAppWindow) | WsExNoActivate | WsExToolWindow;
                // Keep on top through the style, not the TopMost property: Windows Forms focuses a
                // control of a topmost form when it is shown, and its SetWindowPos may activate.
                if (shot == null && app.KeepOnTop && FocusGate.Open) cp.ExStyle |= WsExTopMost;
                return cp;
            }
        }

        // To the right of every display: for --shot, and for a test-mode window (7.7).
        static Point BeyondDisplays
        {
            get
            {
                Rectangle vs = SystemInformation.VirtualScreen;
                return new Point(vs.Right + 200, vs.Top + 200);
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return shot != null || background; }
        }

        protected override void SetVisibleCore(bool value)
        {
            if (value && background && !IsHandleCreated) CreateHandle();
            if (value && background && IsHandleCreated && !Visible)
            {
                // --background: shown without the focus and behind every other window.
                Native.ShowWindow(Handle, Native.SwShowNoActivate);
                ToBottom();
            }
            base.SetVisibleCore(value);
            if (value && background && IsHandleCreated) ToBottom();
        }

        // Our own move to the bottom of the z-order, the one z-order change the safety net lets
        // through while the gate is closed.
        void ToBottom()
        {
            ownZOrder = true;
            try { Native.SetWindowPos(Handle, Native.HwndBottom, 0, 0, 0, 0, Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate); }
            finally { ownZOrder = false; }
        }

        // --- theme and DPI ------------------------------------------------------------------------

        bool DarkWanted()
        {
            if (shot != null) return shot.Theme == 0 ? Palette.SystemUsesDarkApps() : shot.Theme == 1;
            if (app.Theme == 1) return false;
            if (app.Theme == 2) return true;
            return Palette.SystemUsesDarkApps();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            float s;
            if (shot != null && shot.Scale > 0) s = shot.Scale;
            else
            {
                uint dpi = 0;
                try { dpi = Native.GetDpiForWindow(Handle); }
                catch (EntryPointNotFoundException) { }
                s = dpi > 0 ? dpi / 96f : 1f;
            }
            ApplyScale(s);
            Size min = MinClient;
            if (shot != null)
            {
                // Windows caps a window at the size of the desktop; a shot is laid out and drawn at
                // the size asked for, whatever the window itself could be.
                Size want = new Size(Px(shot.Width), Px(shot.Height));
                shotClient = new Size(Math.Max(want.Width, min.Width), Math.Max(want.Height, min.Height));
                ClientSize = shotClient;
            }
            else if (!restoredSize)
            {
                ClientSize = new Size(Px(1180), Px(860));
            }
            if (shot == null && !offScreen) FitToWorkingArea(min);
            UpdateMinimumSize();
            ApplyWindowTheme();
            Relayout();
        }

        int Px(double v) { return (int)Math.Round(v * scale); }

        // First placement and restored bounds: no larger than the working area of the window's
        // monitor (but never below the minimum size), and inside it (5.4).
        void FitToWorkingArea(Size minClient)
        {
            Rectangle b = Bounds;
            Rectangle wa = Screen.FromRectangle(b).WorkingArea;
            int frameW = Width - ClientSize.Width, frameH = Height - ClientSize.Height;
            int w = Math.Max(minClient.Width + frameW, Math.Min(b.Width, wa.Width));
            int h = Math.Max(minClient.Height + frameH, Math.Min(b.Height, wa.Height));
            int x = Math.Max(wa.Left, Math.Min(b.Left, wa.Right - w));
            int y = Math.Max(wa.Top, Math.Min(b.Top, wa.Bottom - h));
            Rectangle fit = new Rectangle(x, y, w, h);
            if (fit != b) Bounds = fit;
        }

        Size MinClient { get { return new Size(Px(960), Px(620)); } }

        Size Client { get { return shot != null && shotClient.Width > 0 ? shotClient : ClientSize; } }

        void ApplyScale(float s)
        {
            scale = s;
            Ui old = app.Skin.Ui;
            app.Skin.Ui = new Ui(s, dark);
            if (old != null) old.Dispose();
            BackColor = app.Skin.Ui.P.Rule;
        }

        // The smallest window size, frame included. It is enforced by answering WM_GETMINMAXINFO, not
        // through Form.MinimumSize: that property's setter ends in SetWindowPos with SWP_NOZORDER
        // and no SWP_NOACTIVATE, which activates the window (and on this PC brings it to the front).
        Size minTrack;

        void UpdateMinimumSize()
        {
            if (shot != null || !IsHandleCreated) return;
            Size min = MinClient;
            int frameW = Width - ClientSize.Width, frameH = Height - ClientSize.Height;
            minTrack = new Size(min.Width + frameW, min.Height + frameH);
            if (WindowState == FormWindowState.Normal && (Width < minTrack.Width || Height < minTrack.Height))
                Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, Math.Max(Width, minTrack.Width), Math.Max(Height, minTrack.Height),
                                    Native.SwpNoMove | Native.SwpNoZOrder | Native.SwpNoActivate);
        }

        void ApplyTheme()
        {
            dark = DarkWanted();
            ApplyScale(scale);
            ApplyWindowTheme();
            Relayout();
            Invalidate(true);
        }

        void ApplyWindowTheme()
        {
            if (!IsHandleCreated) return;
            Ui ui = app.Skin.Ui;
            int on = dark ? 1 : 0;
            try { Native.DwmSetWindowAttribute(Handle, 20, ref on, 4); }
            catch (Exception) { }
            // Title bar in the plane colour with ink text, so it and the top bar read as one band.
            int caption = ColorRef(ui.P.Plane), text = ColorRef(ui.P.Ink);
            try { Native.DwmSetWindowAttribute(Handle, 35, ref caption, 4); }
            catch (Exception) { }
            try { Native.DwmSetWindowAttribute(Handle, 36, ref text, 4); }
            catch (Exception) { }
            try { Native.SetWindowTheme(Handle, dark ? "DarkMode_Explorer" : "Explorer", null); }
            catch (Exception) { }
        }

        static int ColorRef(Color c) { return c.R | (c.G << 8) | (c.B << 16); }

        // The content always fills the client area exactly; its layout depends on that size alone.
        void Relayout()
        {
            Ui ui = app.Skin.Ui;
            if (ui == null || WindowState == FormWindowState.Minimized) return;
            // Hidden in the notification area after having been shown: nothing is laid out. (Before
            // the first show, layouts happen as usual, so a --tray start has a view for Describe.)
            if (!Visible && everShown && !AssumeShown) return;
            Size client = Client;
            if (client.Width <= 0 || client.Height <= 0) return;
            LayoutInto(ui, bar, views, client, false);
            monitor.Graphs.UpdateScales();
            // Windows Forms keeps one off-screen buffer for double-buffered paints, but only up to
            // 225 x 96 by default: a larger view would get a new full-size bitmap for every paint.
            Size keep = BufferedGraphicsManager.Current.MaximumBuffer;
            if (keep.Width < client.Width + 1 || keep.Height < client.Height + 1)
                BufferedGraphicsManager.Current.MaximumBuffer = new Size(Math.Max(keep.Width, client.Width + 1), Math.Max(keep.Height, client.Height + 1));
        }

        // The top bar, a hairline in the rule colour (the form's background), then the views.
        public static void LayoutInto(Ui ui, TopBar bar, ViewBase[] views, Size client, bool arrangeAll)
        {
            int bh = TopBar.BarHeight(ui);
            bar.Bounds = new Rectangle(0, 0, client.Width, bh);
            bar.Arrange();
            Rectangle vr = Rectangle.FromLTRB(0, bh + ui.Hair, client.Width, client.Height);
            foreach (ViewBase v in views)
            {
                v.Bounds = vr;
                if (arrangeAll || v.IsCurrent) v.Arrange();
            }
        }

        // Lays out every view at the current size (the self-test checks all of them).
        public void ArrangeAll()
        {
            foreach (ViewBase v in views) v.Arrange();
        }

        protected override void OnClientSizeChanged(EventArgs e)
        {
            base.OnClientSizeChanged(e);
            if (IsHandleCreated) Relayout();
        }

        // An unexpected error was logged: say so on the status line (once while it shows).
        public void ReportUnexpected()
        {
            try
            {
                if (IsDisposed) return;
                if (!Visible && tray != null && (DateTime.Now - lastErrorNotice).TotalMinutes >= 10)
                {
                    lastErrorNotice = DateTime.Now;
                    tray.Notify(Words.Unexpected);
                }
                if (app.Status == Words.Unexpected && app.StatusKind == StatusKind.Error) return;
                SetStatus(Words.Unexpected, StatusKind.Error);
            }
            catch (Exception)
            {
            }
        }

        // Work on other threads reports its own errors this way instead of ending the process.
        void WorkerError(string where, Exception ex)
        {
            ErrorLog.Write(where, ex);
            try { BeginInvoke((Action)ReportUnexpected); }
            catch (Exception) { }
        }

        const int WmGetMinMaxInfo = 0x0024, WmWindowPosChanging = 0x0046, WmDisplayChange = 0x007E;
        // WINDOWPOS: hwnd, hwndInsertAfter (8 bytes each), x, y, cx, cy, flags.
        const int WindowPosX = 16, WindowPosY = 20, WindowPosFlags = 32;
        const int MinimisedAt = -32000;   // where Windows puts a minimised window
        bool ownZOrder;

        // Activation attempts stopped by the --background safety net (Describe reports it).
        public int BlockedActivations;

        // How the gate opened, for Describe: "none" while closed, "click" (WA_CLICKACTIVE), "other"
        // (WA_ACTIVE: Alt+Tab, the taskbar, Windows choosing the next window, or a bug of ours),
        // "second_launch" (the Show event); "not_gated" without --background. Blocks that happened
        // more than 500 ms before the gate opened cannot belong to that activation.
        string activation;
        readonly List<long> blockTimes = new List<long>();
        readonly Stopwatch blockClock = Stopwatch.StartNew();
        int blockedBefore = -1;

        string ActivationText { get { return !gatedEver ? "not_gated" : (activation ?? "none"); } }

        int BlockedBeforeActivation
        {
            get { return blockedBefore >= 0 ? blockedBefore : BlockedActivations; }
        }

        const int WmQueryEndSession = 0x0011, WmEndSession = 0x0016;

        protected override void WndProc(ref Message m)
        {
            // The session ends (shutdown, restart, sign-out): end cleanly, hidden or not: settings
            // saved, the icon removed. A cancelled end of session leaves PoolWatch as it was.
            if (m.Msg == WmQueryEndSession && shot == null) exiting = true;
            if (m.Msg == WmEndSession && shot == null)
            {
                if (m.WParam == IntPtr.Zero) exiting = false;
                else
                {
                    SaveWindowBounds();
                    if (tray != null)
                    {
                        tray.Dispose();
                        tray = null;
                    }
                }
            }
            // While the gate is closed nothing of ours activates the window, so an activation is
            // the person's (a click, Alt+Tab, the taskbar): open the gate before Windows Forms
            // handles it and picks a control to focus.
            if (m.Msg == WmActivate && ((long)m.WParam & 0xFFFF) != 0 && !FocusGate.Open)
            {
                OpenGate(((long)m.WParam & 0xFFFF) == 2 ? "click" : "other");
                base.WndProc(ref m);
                // The person activated it: it may come to the top now (the safety net kept its place
                // in the z-order until this moment).
                Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate);
                return;
            }
            if (m.Msg == WmGetMinMaxInfo && shot == null)
            {
                base.WndProc(ref m);
                // MINMAXINFO: ptMinTrackSize at 24, ptMaxTrackSize at 32.
                if (minTrack.Width > 0)
                {
                    Marshal.WriteInt32(m.LParam, 24, minTrack.Width);
                    Marshal.WriteInt32(m.LParam, 28, minTrack.Height);
                }
                if (AppMode.Test)
                {
                    // Test mode: the window may be made larger than the desktop (7.7).
                    Marshal.WriteInt32(m.LParam, 32, 16000);
                    Marshal.WriteInt32(m.LParam, 36, 16000);
                }
                return;
            }
            // A test-mode window stays outside every display, whoever moves it and also after the
            // displays changed (7.7).
            if (offScreen && m.Msg == WmWindowPosChanging && ((uint)Marshal.ReadInt32(m.LParam, WindowPosFlags) & Native.SwpNoMove) == 0 &&
                Marshal.ReadInt32(m.LParam, WindowPosX) != MinimisedAt)
            {
                Point away = BeyondDisplays;
                Marshal.WriteInt32(m.LParam, WindowPosX, away.X);
                Marshal.WriteInt32(m.LParam, WindowPosY, away.Y);
            }
            if (offScreen && m.Msg == WmDisplayChange)
                Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, Native.SwpNoSize | Native.SwpNoZOrder | Native.SwpNoActivate);
            // --background safety net: until the person activates the window, no change of position
            // may activate it or raise it. Any request without SWP_NOACTIVATE is a bug somewhere (ours
            // or Windows Forms'); it is made harmless and counted, and the count is in Describe.
            if (m.Msg == WmWindowPosChanging && background && !FocusGate.Open)
            {
                uint flags = (uint)Marshal.ReadInt32(m.LParam, WindowPosFlags);
                uint fixedFlags = flags;
                if ((flags & Native.SwpNoActivate) == 0)
                {
                    fixedFlags |= Native.SwpNoActivate;
                    BlockedActivations++;
                    blockTimes.Add(blockClock.ElapsedMilliseconds);
                }
                if ((flags & Native.SwpNoZOrder) == 0 && !ownZOrder) fixedFlags |= Native.SwpNoZOrder;
                if (fixedFlags != flags) Marshal.WriteInt32(m.LParam, WindowPosFlags, (int)fixedFlags);
            }
            if (describeMsg != 0 && m.Msg == describeMsg)
            {
                m.Result = (IntPtr)(WriteDescribe(AppMode.DescribeFile) ? 1 : 0);
                return;
            }
            if (m.Msg == WmDpiChanged && shot == null)
            {
                int dpi = (int)((long)m.WParam & 0xFFFF);
                int l = Marshal.ReadInt32(m.LParam, 0), t = Marshal.ReadInt32(m.LParam, 4);
                int r = Marshal.ReadInt32(m.LParam, 8), b = Marshal.ReadInt32(m.LParam, 12);
                ApplyScale(dpi / 96f);
                Native.SetWindowPos(Handle, IntPtr.Zero, l, t, r - l, b - t, Native.SwpNoZOrder | Native.SwpNoActivate);
                UpdateMinimumSize();
                Relayout();
                Invalidate(true);
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WmSettingChange && shot == null)
            {
                string area = m.LParam != IntPtr.Zero ? Marshal.PtrToStringUni(m.LParam) : null;
                if (area == "ImmersiveColorSet" && app.Theme == 0 && Palette.SystemUsesDarkApps() != dark) ApplyTheme();
                app.Skin.Anim.Enabled = Native.AnimationsWanted();
            }
            base.WndProc(ref m);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState != FormWindowState.Minimized) app.Skin.Anim.Resume();
        }

        // --- views and keys -----------------------------------------------------------------------

        void ShowView(int i, bool animate)
        {
            if (i < 0 || i > 3) return;
            // Showing another view leaves a question unanswered: nothing is moved (spec 6).
            if (app.AskView >= 0 && app.AskView != i) CloseAsk(true);
            current = i;
            for (int k = 0; k < views.Length; k++) views[k].IsCurrent = k == i;
            views[i].Visible = true;
            views[i].Arrange();
            views[i].SyncState();
            for (int k = 0; k < views.Length; k++) if (k != i) views[k].Visible = false;
            bar.SetCurrent(i, animate);
            if (shot == null && IsHandleCreated) Settings.SetString("View", ViewKeys[i]);
            if (i == 2 || i == 0) ReadTask(null, null);
            if (i == 1 && !app.Demo && app.History.Count > 0) RefreshTable(sampler.Current.Time);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if ((keyData & Keys.Control) == Keys.Control)
            {
                Keys k = keyData & Keys.KeyCode;
                if (k >= Keys.D1 && k <= Keys.D4) { ShowView(k - Keys.D1, true); return true; }
                if (k == Keys.C && current == 0 && !(ActiveControl is TextBox)) { CopyReadings(); return true; }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override bool ProcessDialogKey(Keys keyData)
        {
            Keys k = keyData & Keys.KeyCode;
            if (k == Keys.Tab || k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down)
            {
                if (!app.Skin.KeyboardCues)
                {
                    app.Skin.KeyboardCues = true;
                    Invalidate(true);
                }
            }
            return base.ProcessDialogKey(keyData);
        }

        // --- events ---------------------------------------------------------------------------

        void WireEvents()
        {
            bar.TabChosen += delegate(int i) { ShowView(i, true); };
            bar.ShowLast.SelectedChanged += delegate { SetSpan(AppState.Spans[bar.ShowLast.Selected]); };
            monitor.GutterMove.Activated += delegate { RequestMove(0, false, monitor.GutterMove); };
            monitor.BillMove.Activated += delegate { RequestMove(0, true, monitor.BillMove); };
            monitor.GutterAsk.Activated += delegate { MoveAnyway(); };
            monitor.BillAsk.Activated += delegate { MoveAnyway(); };
            monitor.AskCancel.Activated += delegate { CloseAsk(true); };
            monitor.CopyLink.Activated += delegate { CopyReadings(); };
            monitor.ScheduleLink.Activated += delegate { ShowView(2, true); };
            monitor.TagsLink.Activated += delegate { ShowView(1, true); };
            monitor.WorkaroundLink.Activated += delegate { ShowView(3, true); };
            tags.Sort.SelectedChanged += delegate { SetSort(tags.Sort.Selected == 1); };

            schedule.AutoSwitch.Toggled += delegate { AutoToggled(schedule.AutoSwitch.On); };
            schedule.Mode.SelectedChanged += delegate
            {
                app.Auto.Daily = schedule.Mode.Selected == 1;
                schedule.SyncState();
                ScheduleChanged();
            };
            schedule.Unit.SelectedChanged += delegate { UnitChanged(schedule.Unit.Selected == 1); };
            schedule.Number.Commit += delegate { NumberCommitted(); };
            schedule.Time.Commit += delegate { TimeCommitted(); };
            schedule.Skip.SelectedChanged += delegate
            {
                app.Auto.SkipBelowMB = ScheduleView.SkipValues[schedule.Skip.Selected];
                SaveAuto();
                SetStatus(Words.Saved, StatusKind.Success);
            };
            schedule.FullSwitch.Toggled += delegate
            {
                app.Auto.SkipFullScreen = schedule.FullSwitch.On;
                SaveAuto();
                SetStatus(Words.Saved, StatusKind.Success);
            };
            schedule.MoveNow.Activated += delegate { RequestMove(2, false, schedule.MoveNow); };
            schedule.AskMove.Activated += delegate { MoveAnyway(); };
            schedule.AskCancel.Activated += delegate { CloseAsk(true); };
            schedule.UpdateLink.Activated += delegate { UpdateCopy(); };

            settings.Workaround.Toggled += delegate { ToggleWorkaround(settings.Workaround.On); };
            settings.SignIn.Toggled += delegate
            {
                if (shot != null) return;
                bool want = settings.SignIn.On;
                bool ok = RunKey.SetSignIn(want, Program.ExePath);
                app.SignInChecked = Settings.GetInt("ApplyAtSignIn", 0) == 1;
                if (!want && keepAttempt != null) keepAttempt.Cancelled = true;
                if (!ok || app.SignInChecked != want) SetStatus(Words.WorkaroundRejected, StatusKind.Error);
                else SetStatus(want ? Words.KeepOn : Words.KeepOff, StatusKind.Success);
                settings.SyncState();
                // Switching it on also switches the workaround on now: the watcher acts at once.
                if (app.SignInChecked) WatchWorkaround(sampler.Current.Time);
            };
            settings.StartWin.Toggled += delegate
            {
                if (shot != null || AppMode.Test) return;
                bool want = settings.StartWin.On;
                bool ok = RunKey.SetStartWithWindows(want, Program.ExePath);
                app.StartWithWindows = want && RunKey.PointsHere(Program.ExePath);
                app.SignInChecked = Settings.GetInt("ApplyAtSignIn", 0) == 1;
                if (!ok || app.StartWithWindows != want) SetStatus(Words.WorkaroundRejected, StatusKind.Error);
                settings.SyncState();
            };
            settings.Interval.SelectedChanged += delegate { SetInterval(AppState.Intervals[settings.Interval.Selected]); };
            settings.OnTop.Toggled += delegate
            {
                app.KeepOnTop = settings.OnTop.On;
                ApplyTopMost();
                SaveInt("KeepOnTop", app.KeepOnTop ? 1 : 0);
            };
            settings.Theme.SelectedChanged += delegate
            {
                app.Theme = settings.Theme.Selected;
                if (shot == null) Settings.SetString("Theme", app.Theme == 1 ? "light" : app.Theme == 2 ? "dark" : "system");
                ApplyTheme();
            };
        }

        void SaveInt(string name, int value)
        {
            if (shot == null) Settings.SetInt(name, value);
        }

        void SyncAll()
        {
            int sp = Array.IndexOf(AppState.Spans, app.SpanSeconds);
            bar.ShowLast.Select(sp < 0 ? 1 : sp, false, false);
            foreach (ViewBase v in views) v.SyncState();
        }

        void SetSpan(double span)
        {
            app.SpanSeconds = span;
            SaveInt("SpanSeconds", (int)span);
            monitor.Graphs.UpdateScales();
            monitor.Invalidate(true);
        }

        void SetInterval(int ms)
        {
            app.IntervalMs = ms;
            if (!firstTick) timer.Interval = ms;
            SaveInt("IntervalMs", ms);
            bar.LiveChanged();
        }

        void SetSort(bool growth)
        {
            app.SortGrowth = growth;
            if (shot == null) Settings.SetString("Sort", growth ? "growth" : "size");
            if (!app.Demo) RefreshTable(sampler.Current.Time);
            tags.Invalidate();
        }

        void SetStatus(string s, StatusKind kind)
        {
            app.Status = s ?? "";
            app.StatusKind = kind;
            app.StatusTime = app.Now;
            foreach (ViewBase v in views) if (v.Visible) v.InvalidateStatus();
        }

        void SetLive(LiveState s)
        {
            if (app.Live == s) return;
            app.Live = s;
            bar.LiveChanged();
        }

        // --- settings ---------------------------------------------------------------------------

        void LoadSettings()
        {
            int iv = Settings.GetInt("IntervalMs", 1000);
            app.IntervalMs = Array.IndexOf(AppState.Intervals, iv) >= 0 ? iv : 1000;
            int sp = Settings.GetInt("SpanSeconds", 300);
            app.SpanSeconds = Array.IndexOf(AppState.Spans, (double)sp) >= 0 ? sp : 300;
            app.KeepOnTop = Settings.GetInt("KeepOnTop", 0) == 1;
            app.SortGrowth = string.Equals(Settings.GetString("Sort"), "growth", StringComparison.OrdinalIgnoreCase);
            string th = Settings.GetString("Theme");
            app.Theme = th == "light" ? 1 : th == "dark" ? 2 : 0;
            string v = Settings.GetString("View");
            current = Math.Max(0, Array.IndexOf(ViewKeys, v ?? "monitor"));
            app.Auto = AutoSettings.Load();
        }

        void SaveAuto()
        {
            if (shot == null) app.Auto.Save();
        }

        // Bounds from version 1 were for another layout: keep the position, use the default size,
        // once (5.4).
        bool RestoreWindow()
        {
            string s = Settings.GetString("Window");
            bool layoutCurrent = Settings.GetInt("LayoutVersion", 0) >= 2;
            if (!layoutCurrent) Settings.SetInt("LayoutVersion", 2);
            if (string.IsNullOrEmpty(s)) return false;
            string[] p = s.Split(',');
            if (p.Length != 4) return false;
            int x, y, w, h;
            if (!int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) ||
                !int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y) ||
                !int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out w) ||
                !int.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out h)) return false;
            if (w < 200 || h < 200) return false;
            Rectangle r = new Rectangle(x, y, w, h);
            bool visible = false;
            foreach (Screen sc in Screen.AllScreens)
            {
                Rectangle i = Rectangle.Intersect(sc.WorkingArea, r);
                if (i.Width >= 120 && i.Height >= 60) { visible = true; break; }
            }
            if (!visible) return false;
            StartPosition = FormStartPosition.Manual;
            if (layoutCurrent)
            {
                Bounds = r;
                restoredSize = true;
            }
            else Location = r.Location;
            return true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the window (close button, Alt+F4, the system menu) only hides it (5.18). A
            // real exit is Exit, --quit, the end of the session, or a close request that arrives
            // while the window is already hidden. Keyed off Visible, as in Orphan Sweeper. (exiting is
            // also set while Windows asks whether the session may end, see WndProc.)
            if (shot == null && !exiting && Visible)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            if (shot == null) SaveWindowBounds();
            // Nothing is stopped here: Windows Forms also calls this when Windows only asks whether
            // the session may end, and that may still be cancelled (5.18).
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            if (showWait != null) showWait.Unregister(null);
            if (quietWait != null) quietWait.Unregister(null);
            if (quitWait != null) quitWait.Unregister(null);
            if (tray != null)
            {
                tray.Dispose();
                tray = null;
            }
            if (programs != null)
            {
                programs.Dispose();
                programs = null;
            }
            base.OnFormClosed(e);
        }

        void SaveWindowBounds()
        {
            if (shot != null || offScreen || !IsHandleCreated) return;
            Rectangle b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            Settings.SetString("Window", string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3}", b.X, b.Y, b.Width, b.Height));
        }

        void HideToTray()
        {
            CloseAsk(true);
            Hide();
            if (tray != null && Settings.GetInt("TrayHintShown", 0) != 1)
            {
                tray.Notify(Words.TrayHint);
                Settings.SetInt("TrayHintShown", 1);
            }
        }

        public void RequestExit()
        {
            exiting = true;
            Close();
        }

        // --- the notification-area icon (5.18) ---------------------------------------------------

        public void StartTray()
        {
            if (shot != null || tray != null) return;
            tray = new Tray();
            tray.MovePending = delegate { return app.MovePending; };
            tray.OpenRequested += OpenFromTray;
            tray.MenuOpening += TryDirectAtClick;
            tray.MoveRequested += TrayMove;
            tray.ExitRequested += RequestExit;
            tray.Show();
        }

        // The tooltip (at most every 5 s, when changed) and the dot (when it changes).
        void UpdateTray(double now)
        {
            if (tray == null) return;
            tray.SetText(TrayText(), now);
            tray.SetLevel(TrayLevel(), app.Skin.Ui);
        }

        string TrayText()
        {
            int i = app.History.Count - 1;
            if (i < 0) return Tray.TooltipText(AppMode.Test, double.NaN, double.NaN, HeldOff);
            double kernel = app.History.Value(History.SPaged, i) + app.History.Value(History.SNonPaged, i);
            return Tray.TooltipText(AppMode.Test, kernel, app.ResidentAvailable ? app.History.Value(History.SResident, i) : double.NaN, HeldOff);
        }

        // Keep it on is set and the workaround is off (5.18: the warn dot and ", workaround off").
        bool HeldOff { get { return app.SignInChecked && app.FltKnown && app.FltLive != 0; } }

        int TrayLevel()
        {
            int i = app.History.Count - 1;
            int leak = i < 0 || app.StartingUp ? -1 : TokenRate.Level(app.History.Value(History.STokReadout, i), app.History.Value(History.STokAge, i));
            return Tray.DotLevel(leak, HeldOff);
        }

        static string DotName(int level)
        {
            return level == 2 ? "bad" : level == 1 ? "warn" : "none";
        }

        // A left click, a double click or "Open": the person's own action, so the window may come to
        // the front: shown if hidden, restored if minimised.
        void OpenFromTray()
        {
            TryDirectAtClick();
            if (offScreen)
            {
                ShowQuietly();
                return;
            }
            background = false;
            OpenGate("tray_open");
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            Activate();
            Native.SetForegroundWindow(Handle);
        }

        // A second launch with --background: show the window without activating it, behind the
        // others, with the focus gate closed until the person activates it.
        void ShowQuietly()
        {
            bool hidden = !Visible, minimised = WindowState == FormWindowState.Minimized;
            if (!hidden && !minimised) return;
            if (FocusGate.Open && Form.ActiveForm != this)
            {
                background = true;
                gatedEver = true;
                activation = null;
                blockTimes.Clear();
                blockedBefore = -1;
                FocusGate.Set(false, this);
            }
            if (minimised) Native.ShowWindow(Handle, Native.SwShowNoActivate);
            else Visible = true;
            ToBottom();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible || shot != null) return;
            everShown = true;
            // Back from the notification area: catch up on what was skipped while hidden.
            Relayout();
            views[current].SyncState();
            Invalidate(true);
            app.Skin.Anim.Resume();
        }

        // --- single instance --------------------------------------------------------------------

        public void AttachSignals(EventWaitHandle show, EventWaitHandle quiet, EventWaitHandle quit)
        {
            showWait = ThreadPool.RegisterWaitForSingleObject(show, delegate { Post(ShowFromSignal); }, null, -1, false);
            quietWait = ThreadPool.RegisterWaitForSingleObject(quiet, delegate { Post(ShowQuietly); }, null, -1, false);
            quitWait = ThreadPool.RegisterWaitForSingleObject(quit, delegate { Post(RequestExit); }, null, -1, false);
        }

        void Post(Action a)
        {
            try { if (IsHandleCreated) BeginInvoke(a); }
            catch (InvalidOperationException) { }
        }

        // Keep on top, without activating the window (the TopMost property's SetWindowPos would).
        void ApplyTopMost()
        {
            if (!IsHandleCreated || shot != null || !FocusGate.Open) return;
            IntPtr where = new IntPtr(app.KeepOnTop ? -1 : -2);   // HWND_TOPMOST, HWND_NOTOPMOST
            Native.SetWindowPos(Handle, where, 0, 0, 0, 0, Native.SwpNoMove | Native.SwpNoSize | Native.SwpNoActivate);
        }

        // The person activated the window, or a second launch asked for it: from now on the
        // window behaves as usual.
        void OpenGate(string why)
        {
            if (FocusGate.Open) return;
            if (gatedEver && activation == null)
            {
                activation = why;
                long now = blockClock.ElapsedMilliseconds;
                blockedBefore = 0;
                foreach (long t in blockTimes) if (now - t > 500) blockedBefore++;
            }
            FocusGate.Set(true, this);
            ApplyTopMost();
        }

        void ShowFromSignal()
        {
            if (offScreen)
            {
                ShowQuietly();
                return;
            }
            background = false;
            OpenGate("second_launch");
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            Activate();
            Native.SetForegroundWindow(Handle);
        }

        // --- sampling ---------------------------------------------------------------------------

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (shot != null && shot.Demo)
            {
                Demo.Fill(app, shot.AutoOff);
                if (shot.SignedInAgo >= 0) app.SignInTime = app.DemoNow.AddMinutes(-shot.SignedInAgo);
                SyncAll();
                BeginInvoke((Action)RenderShot);
                return;
            }
            if (shot == null) return;
            StartSampling();
        }

        // Sampling runs whether or not the window shows (--tray starts it with no window).
        public void StartSampling()
        {
            if (timer.Enabled) return;
            shotStart = sampler.Now();
            if (shot == null) ReadTask(null, null);
            // A short first interval so the window has numbers almost at once.
            timer.Interval = 250;
            timer.Start();
        }

        void OnTick(object sender, EventArgs e)
        {
            if (firstTick)
            {
                firstTick = false;
                timer.Interval = app.IntervalMs;
            }
            tickCount++;
            sampler.Sample();
            app.History.Add(sampler.Current);
            double now = sampler.Current.Time;
            if (sampler.TagStatus == 0) app.TagBook.MaybeSnapshot(sampler, now);
            // Hidden (in the notification area) or minimised: sampling only, nothing laid out or painted.
            bool visible = (Visible || AssumeShown || shot != null) && WindowState != FormWindowState.Minimized;
            if (shot == null && now - lastTray >= Tray.TooltipEvery - 0.05)
            {
                lastTray = now;
                UpdateTray(now);
            }
            // The table refreshes every 2 s on the Pool tags view; the bill pane's few rows every 10 s
            // (the snapshots behind change per minute are 10 s apart anyway; 5.8 says "at most").
            double tableEvery = current == 1 ? 1.95 : 9.95;
            if (now - lastTable >= tableEvery && visible && (current == 1 || (current == 0 && monitor.BillVisible))) RefreshTable(now);
            // The Memory in use part: one class 5 call every 10 s, only while it shows (5.7, section 11).
            if (visible && current == 0 && monitor.PartsShown && !app.Demo && (now - lastParts >= 9.95 || !app.Parts.Valid)) RefreshParts(now);
            // A resize that moved the asking button between the gutter and the bill pane (spec 6).
            if (app.AskView == 0 && monitor.BillVisible != app.AskInBill) CloseAsk(true);
            if (shot == null) WatchWorkaround(now);
            if (shot == null)
            {
                PollMove(now);
                if (reportCountdown > 0 && --reportCountdown == 0) ReportMove();
                if (tickCount % 5 == 0 || trimProcess != null || moveLogTop != null) PollRunLog(now);
                PollTask(now);
            }
            if (visible)
            {
                views[current].OnTick();
                // An off-screen --shot window gets no WM_PAINT, so advance its plot cache here,
                // tick by tick, exactly as a paint of the real window would.
                if (shot != null) monitor.Graphs.EnsureCache();
            }
            if (shot != null && now - shotStart >= shot.Seconds)
            {
                timer.Stop();
                RenderShot();
            }
        }

        void RefreshParts(double now)
        {
            if (programs == null) programs = new ProgramMemory();
            bool ok = programs.Refresh();
            Sample s = sampler.Current;
            string[] names = new string[MemoryParts.ProgramRows];
            double[] top = new double[MemoryParts.ProgramRows];
            for (int k = 0; k < names.Length; k++)
            {
                names[k] = programs.TopName(k);
                top[k] = programs.TopBytes(k);
            }
            app.Parts.Set(s.InUseBytes, ok, names, top, programs.OthersBytes, s.PagedResidentBytes, s.NonPagedBytes, s.FileCacheBytes);
            lastParts = now;
        }

        void RefreshTable(double now)
        {
            bool provisional;
            if (sampler.TagStatus == 0)
            {
                app.RowCount = app.TagBook.BuildTop(sampler, now, app.SortGrowth, app.Rows, out provisional);
                app.RowsProvisional = provisional;
                CountTags();
            }
            else app.RowCount = 0;
            lastTable = now;
        }

        // Tags in use (tag and pool pairs holding bytes) and the largest one, for the Pool tags view.
        void CountTags()
        {
            int n = sampler.TagEntryCount, used = 0;
            long best = 0;
            uint key = 0;
            for (int i = 0; i < n; i++)
            {
                long pb = sampler.PagedBytes(i), nb = sampler.NonPagedBytes(i);
                if (pb > 0) used++;
                if (nb > 0) used++;
                if (pb > best) { best = pb; key = sampler.TagKey(i); }
                if (nb > best) { best = nb; key = sampler.TagKey(i); }
            }
            app.TagsInUse = used;
            app.LargestBytes = best;
            app.LargestKey = key;
        }

        void ReadFlt()
        {
            uint v;
            app.FltKnown = Flt.TryGet(out v);
            app.FltLive = v;
        }

        // Every tick: one read of the live value. A change PoolWatch did not make is logged with
        // the program in front; with "Keep it on" a value that is not 0 is set back to 0 on a worker
        // thread, one attempt at a time (section 8). No allocation unless something happens.
        void WatchWorkaround(double now)
        {
            uint v;
            bool known = Flt.TryGet(out v);
            if (known != app.FltKnown || v != app.FltLive)
            {
                app.FltKnown = known;
                app.FltLive = v;
                settings.SyncState();
                monitor.SyncState();
                if (tray != null) tray.SetLevel(TrayLevel(), app.Skin.Ui);
            }
            if (known && !keep.Busy && !app.FltBusy)
            {
                if (!seenAny)
                {
                    seenAny = true;
                    if (v != 0) WorkaroundLog.Write("found off", "unknown", WorkaroundLog.Value(v));
                }
                else if (v != lastSeen) WorkaroundLog.Write(v == 0 ? "found on" : "found off", lastSeen, v);
                lastSeen = v;
            }
            bool startedWaiting;
            KeepAction act = keep.Step(app.SignInChecked && !app.FltBusy, known, v, now, out startedWaiting);
            if (startedWaiting) WorkaroundLog.Write("waiting", v, v);
            // Still off 30 s into the waiting: tell the owner once (5.18).
            if (offNotice.Step(keep.Waiting, known && v != 0, now) && tray != null) tray.Notify(Words.WorkaroundOffNotice);
            if (act == KeepAction.Attempt) StartKeepAttempt();
            else if (act == KeepAction.DirectTry) TryDirect(v);
        }

        // The owner's click on the icon, its menu or a notification lets this process make the call
        // for a moment: with Keep it on set and the workaround off, make it at once.
        void TryDirectAtClick()
        {
            uint v;
            if (shot == null && app.SignInChecked && !app.FltBusy && Flt.TryGet(out v) && v != 0) TryDirect(v);
        }

        // The direct call alone, right here (no thread, no process), logged only when Windows takes
        // it. The value read back tells; while waiting, the next tick ends the waiting.
        void TryDirect(uint before)
        {
            if (!Flt.SetDirect(0)) return;
            app.FltSetByUs++;
            WorkaroundLog.Write("set by PoolWatch (direct)", before, 0);
            lastSeen = 0;
            app.FltLive = 0;
            settings.SyncState();
            monitor.SyncState();
        }

        void StartKeepAttempt()
        {
            KeepAttempt a = new KeepAttempt();
            keepAttempt = a;
            Thread t = new Thread(delegate()
            {
                try { a.Run(); }
                catch (Exception ex) { WorkerError("keep it on", ex); }
                // PoolWatch may be ending: then nothing waits for the answer.
                try { BeginInvoke((Action)delegate { KeepAttemptDone(a); }); }
                catch (Exception) { }
            });
            t.IsBackground = true;
            t.Start();
        }

        void KeepAttemptDone(KeepAttempt a)
        {
            keep.AttemptDone();
            if (keepAttempt == a) keepAttempt = null;
            if (a.Method.Length > 0)
            {
                app.FltSetByUs++;
                WorkaroundLog.Write("set by PoolWatch (" + Flt.LogMethod(a.Method) + ")", a.Before, a.After);
            }
            else if (a.FoundThere)
            {
                // Somebody else set it while the attempt ran: a change PoolWatch did not make.
                if (a.After != lastSeen) WorkaroundLog.Write(a.After == 0 ? "found on" : "found off", lastSeen, a.After);
            }
            else if (!a.Cancelled && a.Before != 0 && a.Before != uint.MaxValue && keep.LogRefusal(sampler.Current.Time))
                WorkaroundLog.Write("not accepted", a.Before, a.After);
            if (a.After != uint.MaxValue)
            {
                lastSeen = a.After;
                seenAny = true;
            }
            // The owner switched the workaround off while this attempt ran and it set 0 anyway:
            // put the owner's choice back.
            if (a.Cancelled && a.Method.Length > 0 && a.After == 0 && !app.SignInChecked) ApplyOwner(false, false);
            ReadFlt();
            settings.SyncState();
            monitor.SyncState();
        }

        // --- move out of RAM (section 6) ------------------------------------------------------

        // A move button: moves at once, or asks first when little paged pool is in RAM (spec 6).
        void RequestMove(int view, bool inBill, Control pressed)
        {
            if (shot != null || app.MovePending) return;
            double resident = sampler.Current.PagedResidentBytes;
            if (!AutoHelper.AskFirst(app.ResidentAvailable ? resident : double.NaN, app.Auto.SkipBelowMB))
            {
                StartMove(false);
                return;
            }
            OpenAsk(view, inBill, resident, pressed != null && pressed.Focused, false);
        }

        // The icon's menu cannot ask, so it opens the window and asks on the Monitor view (5.18).
        void TrayMove()
        {
            if (shot != null || app.MovePending) return;
            double resident = sampler.Current.PagedResidentBytes;
            if (!AutoHelper.AskFirst(app.ResidentAvailable ? resident : double.NaN, app.Auto.SkipBelowMB))
            {
                StartMove(true);
                return;
            }
            OpenFromTray();
            if (current != 0) ShowView(0, false);
            OpenAsk(0, monitor.BillVisible, resident, false, true);
        }

        void OpenAsk(int view, bool inBill, double resident, bool moveFocus, bool fromMenu)
        {
            app.AskView = view;
            app.AskInBill = view == 0 && inBill;
            app.AskResident = resident;
            app.AskTime = sampler.Now();
            askFromMenu = fromMenu;
            if (!app.AskInBill) SetStatus(app.AskText, StatusKind.Plain);
            views[view].SyncState();
            if (moveFocus)
            {
                Control cancel = view == 0 ? (Control)monitor.AskCancel : schedule.AskCancel;
                if (cancel.Visible && cancel.CanFocus && FocusGate.MayFocus(cancel)) cancel.Focus();
            }
        }

        // "Move anyway": ignored for the first 0.5 s, so a double click on the move button cannot answer.
        void MoveAnyway()
        {
            if (app.AskView < 0 || sampler.Now() - app.AskTime < 0.5) return;
            bool fromMenu = askFromMenu;
            CloseAsk(false);
            StartMove(fromMenu);
        }

        // Ends the question: cancelled (Cancel, another view, hiding, a resize) or answered.
        void CloseAsk(bool cancelled)
        {
            if (app.AskView < 0) return;
            int view = app.AskView;
            string question = app.AskText;
            bool hadFocus = monitor.GutterAsk.Focused || monitor.BillAsk.Focused || monitor.AskCancel.Focused ||
                            schedule.AskMove.Focused || schedule.AskCancel.Focused;
            app.AskView = -1;
            askFromMenu = false;
            views[view].SyncState();
            if (cancelled) SetStatus(Words.Cancelled, StatusKind.Plain);
            else if (app.Status == question) SetStatus("", StatusKind.Plain);
            if (hadFocus)
            {
                Control back = view == 2 ? (Control)schedule.MoveNow : monitor.BillVisible ? (Control)monitor.BillMove : monitor.GutterMove;
                if (back.Visible && back.CanFocus && FocusGate.MayFocus(back)) back.Focus();
            }
        }

        void StartMove(bool fromMenu)
        {
            if (shot != null || app.MovePending) return;
            // The report of a move made seconds ago would use this one's "before" figures.
            reportCountdown = 0;
            moveFromMenu = fromMenu;
            moveBeforeResident = sampler.Current.PagedResidentBytes;
            moveBeforeInUse = sampler.Current.InUseBytes;
            moveStarted = sampler.Current.Time;
            app.MovePending = true;
            SyncMoveButtons();
            TaskState t = app.Task;
            if (t != null && t.Installed && t.Current)
            {
                SetLive(LiveState.Moving);
                moveLogTop = TopLine();
                Background(delegate { return AutoTask.Request("trim"); }, delegate(int code)
                {
                    if (code != 0)
                    {
                        // The task is missing, disabled or unreadable: treat it as not installed.
                        moveLogTop = null;
                        if (app.Task != null) app.Task.Installed = false;
                        StartPromptMove();
                    }
                });
                return;
            }
            StartPromptMove();
        }

        void StartPromptMove()
        {
            if (!AppMode.Test)
            {
                SetStatus(Words.AskingPermission, StatusKind.Plain);
                SetLive(LiveState.Waiting);
            }
            else SetLive(LiveState.Moving);
            string args = AppMode.Test ? "--test-mode --trim" : "--trim";
            StartHelper(args, !AppMode.Test, delegate(Process p, int error)
            {
                if (p == null)
                {
                    EndMove();
                    if (error == 1223) MoveResult(Words.Cancelled, StatusKind.Plain, Words.Cancelled);
                    else MoveResult(Words.Refused(error), StatusKind.Error, Words.Refused(error));
                    return;
                }
                SetLive(LiveState.Moving);
                trimProcess = p;
            });
        }

        void PollMove(double now)
        {
            if (trimProcess != null)
            {
                bool exited;
                try { exited = trimProcess.HasExited; }
                catch (Exception) { exited = true; }
                if (!exited) return;
                int code;
                try { code = trimProcess.ExitCode; }
                catch (Exception) { code = -1; }
                trimProcess.Dispose();
                trimProcess = null;
                MoveFinished(code, now);
                return;
            }
            if (moveLogTop != null && now - moveStarted > 30)
            {
                moveLogTop = null;
                EndMove();
                MoveResult(Words.TaskNoAnswer, StatusKind.Error, Words.TaskNoAnswer);
            }
        }

        void MoveFinished(int code, double now)
        {
            EndMove();
            if (code == 0)
            {
                app.History.AddMarker(now);
                bar.Ping();
                reportCountdown = 5;
            }
            else MoveResult(Words.Refused(code), StatusKind.Error, Words.Refused(code));
        }

        void EndMove()
        {
            app.MovePending = false;
            SetLive(LiveState.Live);
            SyncMoveButtons();
        }

        void SyncMoveButtons()
        {
            monitor.SyncState();
            schedule.SyncState();
        }

        // The status line always; while the window is hidden, a move started from the icon's menu
        // also reports through a notification (5.18).
        void MoveResult(string status, StatusKind kind, string notice)
        {
            SetStatus(status, kind);
            if (moveFromMenu && !Visible && tray != null) tray.Notify(notice);
        }

        void ReportMove()
        {
            Sample s = sampler.Current;
            MoveResult(Words.MovedByHand(moveBeforeResident, s.PagedResidentBytes, moveBeforeInUse, s.InUseBytes), StatusKind.Success,
                       Words.MovedNotice(moveBeforeResident, s.PagedResidentBytes));
        }

        // Starts PoolWatch with arguments, elevated through the permission prompt or plainly, on
        // a thread of its own (ShellExecute waits for the prompt), and reports back on the UI thread.
        void StartHelper(string args, bool elevated, Action<Process, int> done)
        {
            IntPtr owner = Handle;
            string exe = Program.ExePath;
            Thread t = new Thread(delegate()
            {
                Process p = null;
                int error = 0;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                    psi.UseShellExecute = true;
                    if (elevated) psi.Verb = "runas";
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                    psi.ErrorDialog = elevated;
                    psi.ErrorDialogParentHandle = owner;
                    p = Process.Start(psi);
                }
                catch (Win32Exception ex)
                {
                    error = ex.NativeErrorCode;
                }
                catch (Exception ex)
                {
                    error = -1;
                    WorkerError("start helper", ex);
                }
                Process started = p;
                int err = error;
                try { BeginInvoke((Action)delegate { done(started, err); }); }
                catch (InvalidOperationException) { if (started != null) started.Dispose(); }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        // Runs work on a pool thread and hands its result to the UI thread.
        void Background(Func<int> work, Action<int> done)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                int r;
                try { r = work(); }
                catch (Exception ex)
                {
                    r = Marshal.GetHRForException(ex);
                    WorkerError("background work", ex);
                }
                try { BeginInvoke((Action)delegate { done(r); }); }
                catch (InvalidOperationException) { }
            });
        }

        // --- automatic runs (7.4) -------------------------------------------------------------

        static string TopLine()
        {
            string[] lines = RunLog.ReadLines();
            return lines.Length > 0 ? lines[0] : "";
        }

        // A new run log entry refreshes the views; a new successful automatic move is marked on
        // the paged pool strip; a new entry of kind hand ends a move requested through the task,
        // also when a scheduled run was logged after it.
        void PollRunLog(double now)
        {
            string[] lines = RunLog.ReadLines();
            string top = lines.Length > 0 ? lines[0] : "", before = logTop;
            if (top == before) return;
            logTop = top;
            app.RunLog = RunLog.ParseAll(lines);
            RunEntry hand = moveLogTop != null ? RunLog.NewestSince(lines, moveLogTop, false) : null;
            RunEntry auto = RunLog.NewestSince(lines, before, true);
            if (hand != null)
            {
                moveLogTop = null;
                MoveFinished((int)hand.Status, now);
            }
            else if (auto != null && auto.Result == RunResult.Moved && auto.Status == 0)
            {
                app.History.AddMarker(now);
                bar.Ping();
            }
            monitor.SyncState();
            schedule.SyncState();
        }

        // Reads the task on a pool thread. With expect set, keeps reading each tick for up to 10 s
        // until expect(state) holds, then calls expected(state) (or expected(null) on timeout).
        void ReadTask(Func<TaskState, bool> expect, Action<TaskState> expected)
        {
            if (shot != null) return;
            if (expect != null)
            {
                taskExpect = expect;
                taskExpected = expected;
                taskWatchUntil = sampler.Current.Time + 10;
            }
            if (taskReading) return;
            taskReading = true;
            if (Stats.On) Stats.TaskReads++;
            ThreadPool.QueueUserWorkItem(delegate
            {
                TaskState st;
                try { st = AutoTask.Read(); }
                catch (Exception ex)
                {
                    WorkerError("task read", ex);
                    st = null;
                }
                try { BeginInvoke((Action)delegate { TaskRead(st); }); }
                catch (InvalidOperationException) { }
            });
        }

        void TaskRead(TaskState st)
        {
            taskReading = false;
            app.Task = st;
            if (taskExpect != null)
            {
                if (taskExpect(st))
                {
                    Action<TaskState> done = taskExpected;
                    taskExpect = null;
                    taskExpected = null;
                    taskWatchUntil = -1;
                    if (done != null) done(st);
                }
            }
            schedule.SyncState();
            monitor.SyncState();
        }

        void PollTask(double now)
        {
            if (taskExpect != null)
            {
                if (now > taskWatchUntil)
                {
                    Action<TaskState> done = taskExpected;
                    taskExpect = null;
                    taskExpected = null;
                    if (done != null) done(null);
                }
                else ReadTask(null, null);
                return;
            }
            // Read again once the known next run has passed: once for each next-run time, then at
            // most once a minute while Task Scheduler still reports that time.
            DateTime next = app.NextRun;
            if (next != DateTime.MinValue && DateTime.Now > next.AddSeconds(5) && (next != passedRun || now - passedRead >= 60))
            {
                passedRun = next;
                passedRead = now;
                ReadTask(null, null);
            }
        }

        void AutoToggled(bool on)
        {
            if (shot != null) return;
            app.Auto.On = on;
            SaveAuto();
            if (!on)
            {
                Request("sync", null);
                SetStatus(Words.AutoOffMsg, StatusKind.Success);
                ReadTask(delegate(TaskState s) { return s != null && !s.Active; }, null);
                return;
            }
            TaskState t = app.Task;
            if (t != null && t.Installed && t.Current)
            {
                Request("sync", delegate(int code)
                {
                    if (code != 0) Install(true);
                    else WaitActive();
                });
                return;
            }
            Install(true);
        }

        void WaitActive()
        {
            app.AutoBusy = true;
            schedule.SyncState();
            ReadTask(delegate(TaskState s) { return s != null && s.Active; }, delegate(TaskState s)
            {
                app.AutoBusy = false;
                if (s != null) SetStatus(Words.AutoOnMsg(s.NextRun, DateTime.Now), StatusKind.Success);
                else
                {
                    app.Auto.On = false;
                    SaveAuto();
                    SetStatus(Words.SetupFailed(unchecked((int)0x80004005)), StatusKind.Error);
                }
                schedule.SyncState();
            });
        }

        // --task-install: through the permission prompt, or in-process in test mode (7.7).
        void Install(bool turningOn)
        {
            app.AutoBusy = true;
            schedule.SyncState();
            string sid = AutoTask.CurrentSid();
            Action<int> finished = delegate(int code)
            {
                app.AutoBusy = false;
                if (code == 0)
                {
                    if (turningOn) WaitActive();
                    else
                    {
                        SetStatus(Words.CopyUpdated, StatusKind.Success);
                        ReadTask(null, null);
                    }
                    return;
                }
                if (turningOn)
                {
                    app.Auto.On = false;
                    SaveAuto();
                }
                if (code == 1223) SetStatus(Words.Cancelled, StatusKind.Plain);
                else if (code == 2) SetStatus(Words.OtherAccount, StatusKind.Error);
                else SetStatus(Words.SetupFailed(code), StatusKind.Error);
                schedule.SyncState();
            };
            if (AppMode.Test)
            {
                Background(delegate { return AutoHelper.TaskInstall(sid); }, finished);
                return;
            }
            SetStatus(Words.AskingPermission, StatusKind.Plain);
            StartHelper("--task-install " + sid, true, delegate(Process p, int error)
            {
                if (p == null)
                {
                    finished(error == 0 ? -1 : error);
                    return;
                }
                Background(delegate
                {
                    p.WaitForExit();
                    int c = p.ExitCode;
                    p.Dispose();
                    return c;
                }, finished);
            });
        }

        void UpdateCopy()
        {
            if (shot != null || app.AutoBusy) return;
            Install(false);
        }

        void Request(string what, Action<int> done)
        {
            Background(delegate { return AutoTask.Request(what); }, delegate(int code)
            {
                if (code != 0 && app.Task != null) app.Task.Installed = false;
                if (done != null) done(code);
                ReadTask(null, null);
            });
        }

        // Changing the unit keeps the number in the field and brings it into the new unit's range
        // (5.9): "90" minutes becomes 24 hours, "1" hour becomes 5 minutes.
        void UnitChanged(bool hours)
        {
            int n;
            string shown = schedule.Number.Saved;
            if (!int.TryParse(shown, NumberStyles.None, CultureInfo.InvariantCulture, out n))
                n = app.Auto.ShowHours ? app.Auto.EveryMinutes / 60 : app.Auto.EveryMinutes;
            int m = hours ? Math.Max(1, Math.Min(24, n)) * 60 : Math.Max(5, Math.Min(1440, n));
            app.Auto.ShowHours = hours;
            app.Auto.EveryMinutes = m;
            schedule.SyncState();
            ScheduleChanged();
        }

        void NumberCommitted()
        {
            int minutes;
            bool hours = app.Auto.ShowHours;
            if (!Words.ParseCount(schedule.Number.Box.Text, hours, out minutes))
            {
                schedule.Number.Invalid = true;
                SetStatus(hours ? Words.BadHours : Words.BadMinutes, StatusKind.Error);
                return;
            }
            schedule.Number.Invalid = false;
            if (minutes == app.Auto.EveryMinutes)
            {
                schedule.Number.Saved = schedule.Number.Box.Text.Trim();
                return;
            }
            app.Auto.EveryMinutes = minutes;
            schedule.Number.Saved = schedule.Number.Box.Text.Trim();
            ScheduleChanged();
        }

        void TimeCommitted()
        {
            int at;
            if (!Words.ParseTime(schedule.Time.Box.Text, out at))
            {
                schedule.Time.Invalid = true;
                SetStatus(Words.BadTime, StatusKind.Error);
                return;
            }
            schedule.Time.Invalid = false;
            schedule.Time.Saved = Words.TimeText(at);
            schedule.Time.ShowSaved();
            if (at == app.Auto.DailyAt) return;
            app.Auto.DailyAt = at;
            ScheduleChanged();
        }

        // A schedule setting was saved: if automatic runs are on, the task is re-registered.
        void ScheduleChanged()
        {
            SaveAuto();
            if (shot != null) return;
            if (!app.Auto.On || !app.TaskActive)
            {
                SetStatus(Words.Saved, StatusKind.Success);
                return;
            }
            scheduleSaved = DateTime.Now;
            Request("sync", delegate(int code)
            {
                if (code != 0)
                {
                    SetStatus(Words.SetupFailed(code), StatusKind.Error);
                    return;
                }
                // Against the settings as they are when the task is read: after two quick changes the
                // first one's next run is not taken for the second's.
                ReadTask(delegate(TaskState s) { return s != null && AutoTask.NextRunFits(app.Auto, s.NextRun, scheduleSaved, DateTime.Now); }, delegate(TaskState s)
                {
                    if (s != null) SetStatus(Words.SavedNext(s.NextRun, DateTime.Now), StatusKind.Success);
                    else SetStatus(Words.Saved, StatusKind.Success);
                });
            });
        }

        // --- token-leak workaround ----------------------------------------------------------------

        void ToggleWorkaround(bool wantOn)
        {
            if (shot != null || app.FltBusy) return;
            bool keepWasOn = false;
            if (!wantOn && app.SignInChecked)
            {
                // Otherwise PoolWatch would switch it straight back on.
                keepWasOn = true;
                RunKey.SetSignIn(false, Program.ExePath);
                app.SignInChecked = false;
                if (keepAttempt != null) keepAttempt.Cancelled = true;
            }
            ApplyOwner(wantOn, true, keepWasOn);
        }

        void ApplyOwner(bool wantOn, bool report)
        {
            ApplyOwner(wantOn, report, false);
        }

        // The owner's own change (or putting it back after a cancelled attempt), logged as by hand:
        // the direct call here (straight after a click this window may take the foreground, so
        // Windows usually accepts it), then the plain child and the debugged child on a worker
        // thread.
        void ApplyOwner(bool wantOn, bool report, bool keepWasOn)
        {
            if (app.FltBusy) return;
            uint live;
            if (!Flt.TryGet(out live))
            {
                SetStatus(Words.WorkaroundRejected, StatusKind.Error);
                settings.SyncState();
                return;
            }
            bool turnOn = wantOn;
            if (turnOn && live != 0) Flt.RememberPrevious(live);
            uint target = turnOn ? 0 : Flt.OffTarget();
            uint before = live;
            FltResult r = Flt.Apply(target, Flt.StepDirect, Flt.StepDirect, null);
            if (r.Done || r.After == uint.MaxValue)
            {
                FltDone(turnOn, r, before, report, keepWasOn);
                return;
            }
            app.FltBusy = true;
            settings.SyncState();
            Thread t = new Thread(delegate()
            {
                FltResult rc;
                try { rc = Flt.Apply(target, Flt.StepChild, Flt.StepDebuggedChild, null); }
                catch (Exception ex)
                {
                    rc = new FltResult();
                    WorkerError("workaround", ex);
                }
                try { BeginInvoke((Action)delegate { FltDone(turnOn, rc, before, report, keepWasOn); }); }
                catch (InvalidOperationException) { }
            });
            t.IsBackground = true;
            t.Start();
        }

        // Credited only to the step that changed the value (Flt.Apply); a value somebody else had
        // already set is logged as found, like any change PoolWatch did not make.
        void FltDone(bool turnOn, FltResult r, uint before, bool report, bool keepWasOn)
        {
            app.FltBusy = false;
            ReadFlt();
            uint after = app.FltKnown ? app.FltLive : uint.MaxValue;
            if (r.Method.Length > 0) WorkaroundLog.Write(turnOn ? "switched on by hand" : "switched off by hand", before, after);
            else if (r.FoundThere)
            {
                if (after != uint.MaxValue && (!seenAny || after != lastSeen))
                    WorkaroundLog.Write(after == 0 ? "found on" : "found off", seenAny ? WorkaroundLog.Value(lastSeen) : "unknown", WorkaroundLog.Value(after));
            }
            else WorkaroundLog.Write("not accepted", before, after);
            if (after != uint.MaxValue)
            {
                lastSeen = after;
                seenAny = true;
            }
            settings.SyncState();
            monitor.SyncState();
            if (!report) return;
            if (r.Done) SetStatus(turnOn ? Words.WorkaroundOn : keepWasOn ? Words.WorkaroundOffNoKeep : Words.WorkaroundOff, StatusKind.Success);
            else SetStatus(Words.WorkaroundRejected, StatusKind.Error);
        }

        // --- copy readings ------------------------------------------------------------------------

        void CopyReadings()
        {
            string text = Readings();
            try
            {
                Clipboard.SetText(text);
                SetStatus(Words.Copied, StatusKind.Success);
            }
            catch (ExternalException)
            {
                SetStatus(Words.CopyBusy, StatusKind.Error);
            }
        }

        string Readings()
        {
            History h = app.History;
            int i = h.Count - 1;
            Func<int, double> v = delegate(int series) { return i < 0 ? double.NaN : h.Value(series, i); };
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("PoolWatch readings, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("Kernel pool: " + Fmt.Bytes(v(History.SPaged) + v(History.SNonPaged)));
            sb.AppendLine("Paged pool: " + Fmt.Bytes(v(History.SPaged)) + ", " +
                          (app.ResidentAvailable ? Fmt.Bytes(v(History.SResident)) + " in RAM" : "in RAM not available"));
            sb.AppendLine("Non-paged pool: " + Fmt.Bytes(v(History.SNonPaged)) + ", always in RAM");
            double leak = v(History.STokReadout);
            sb.AppendLine("Token leak: " + (double.IsNaN(leak) ? Fmt.Dash : Fmt.Rate(TokenRate.Display(leak)) + " per second") + ", " +
                          Fmt.Rate(v(History.SProcStarts)) + " process starts per second, " +
                          Fmt.Count(v(History.STokHeld)) + " tokens held");
            sb.AppendLine("Memory in use: " + Fmt.Bytes(v(History.SInUse)) + " of " + Fmt.Bytes(app.PhysTotalBytes) +
                          ", " + Fmt.Bytes(v(History.SAvail)) + " available, " + Fmt.Bytes(v(History.SCached)) + " cached, " +
                          Words.Modified(v(History.SModified)));
            sb.AppendLine("Commit: " + Fmt.Bytes(v(History.SCommit)) + " of " + Fmt.Bytes(v(History.SCommitLimit)));
            sb.AppendLine("CPU: " + Fmt.Percent(v(History.SCpu)) + ", kernel " + Fmt.Percent(v(History.SCpuKernel)));
            sb.AppendLine("Focus timeout: " + (app.FltKnown ? Fmt.Count(app.FltLive) + " ms" : "unknown"));
            sb.AppendLine("Automatic runs: " + Words.BillSchedule(app.TaskActive && app.Auto.On, app.Auto, app.NextRun, DateTime.Now));
            sb.AppendLine();
            sb.AppendLine("Largest pool tags (" + (app.SortGrowth ? "by growth" : "by size") + "):");
            sb.AppendLine("Tag   Pool        Size        Objects  Change per minute  What it is");
            for (int r = 0; r < app.RowCount; r++)
            {
                TagRow row = app.Rows[r];
                sb.AppendLine(Tags.Name(row.Key) + "  " + (row.Pool == 0 ? "paged    " : "non-paged") + " " +
                              Fmt.Bytes(row.Bytes).PadLeft(9) + " " + Fmt.Count(row.Objects).PadLeft(14) + " " +
                              Fmt.Change(row.ChangePerMinute).PadLeft(18) + "  " + Tags.Describe(row.Key));
            }
            return sb.ToString();
        }

        // --- the hover tip on the move buttons ----------------------------------------------------

        void SizeTip(object sender, PopupEventArgs e)
        {
            Ui ui = app.Skin.Ui;
            Rich r = Rich.Get(Words.MoveTooltip, ui.Note, ui.P.Ink, null, ui.P.Ink);
            int w = ui.Px(320);
            int lines = r.LineCount(w);
            e.ToolTipSize = new Size(w + 2 * ui.Px(11) + 2, lines * ui.Note.LineHeight + 2 * ui.Px(9) + 2);
        }

        readonly Painter tipPainter = new Painter();

        void DrawTip(object sender, DrawToolTipEventArgs e)
        {
            Ui ui = app.Skin.Ui;
            Graphics g = e.Graphics;
            Rectangle b = e.Bounds;
            g.FillRectangle(ui.Surface, b);
            using (Pen pen = new Pen(ui.P.RuleStrong)) g.DrawRectangle(pen, b.X, b.Y, b.Width - 1, b.Height - 1);
            Rich r = Rich.Get(Words.MoveTooltip, ui.Note, ui.P.Ink, null, ui.P.Ink);
            tipPainter.Begin(g);
            try { tipPainter.Paragraph(r, b.X + ui.Px(11) + 1, b.Y + ui.Px(9) + 1, ui.Px(320), ui.Note.LineHeight, 20); }
            finally { tipPainter.End(); }
        }

        // --- Describe (5.17) and --shot -------------------------------------------------------

        public bool WriteDescribe(string file)
        {
            try
            {
                ViewBase v = views[current];
                List<string> painted = new List<string>();
                if (v.Width > 0 && v.Height > 0)
                {
                    // The view's own strings, then what the graphs draw over the plots (the hover tip
                    // and the "moved" words), in the order WM_PRINT paints them.
                    v.Record = painted;
                    monitor.Graphs.Record = v == monitor ? painted : null;
                    try
                    {
                        using (Bitmap bmp = new Bitmap(v.Width, v.Height, PixelFormat.Format32bppRgb))
                            v.DrawToBitmap(bmp, new Rectangle(0, 0, v.Width, v.Height));
                    }
                    finally
                    {
                        v.Record = null;
                        monitor.Graphs.Record = null;
                    }
                }
                StringBuilder sb = new StringBuilder();
                sb.Append("poolwatch_describe=1\n");
                sb.Append("view=").Append(ViewKeys[current]).Append('\n');
                sb.Append("client=").Append(Client.Width).Append('x').Append(Client.Height).Append('\n');
                sb.Append("scale=").Append(scale.ToString("0.##", CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("theme=").Append(dark ? "dark" : "light").Append('\n');
                sb.Append("bill_visible=").Append(monitor.BillVisible ? "True" : "False").Append('\n');
                sb.Append("live=").Append(app.LiveText).Append('\n');
                sb.Append("samples=").Append(app.History.TotalAdded.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("blocked_activations=").Append(BlockedActivations).Append('\n');
                sb.Append("activation=").Append(ActivationText).Append('\n');
                sb.Append("blocked_before_activation=").Append(BlockedBeforeActivation).Append('\n');
                sb.Append("window=").Append(shot != null ? "shown" : !Visible ? "hidden" : WindowState == FormWindowState.Minimized ? "minimised" : "shown").Append('\n');
                sb.Append("tray=").Append(tray != null && tray.Shown ? "1" : "0").Append('\n');
                sb.Append("tray_text=").Append(tray != null ? tray.Text : TrayText()).Append('\n');
                sb.Append("tray_dot=").Append(DotName(tray != null ? tray.Level : TrayLevel())).Append('\n');
                sb.Append("tray_notice=").Append(tray != null ? tray.Notice : "").Append('\n');
                sb.Append("flt_live=").Append(app.FltKnown ? app.FltLive.ToString(CultureInfo.InvariantCulture) : "").Append('\n');
                sb.Append("flt_keep=").Append(app.SignInChecked ? "1" : "0").Append('\n');
                sb.Append("flt_set_by_us=").Append(app.FltSetByUs).Append('\n');
                sb.Append("flt_waiting=").Append(keep.Waiting ? "1" : "0").Append('\n');
                sb.Append("status=");
                if (!string.IsNullOrEmpty(app.Status))
                    sb.Append(app.StatusTime.ToString("HH:mm", CultureInfo.InvariantCulture)).Append(' ').Append(app.Status);
                sb.Append('\n');
                foreach (string s in painted) sb.Append("text=").Append(s.Replace('\n', ' ')).Append('\n');
                DescribeControls(sb, this);
                File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static void DescribeControls(StringBuilder sb, Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                PwControl pc = c as PwControl;
                if (pc != null)
                {
                    sb.Append("control=").Append(pc.Text).Append('|').Append(pc.Kind.ToString().ToLowerInvariant()).Append('|')
                      .Append(pc.Visible ? "True" : "False").Append('|').Append(pc.Enabled && (pc.Parent == null || pc.Parent.Enabled) ? "True" : "False")
                      .Append('|').Append(pc.StateText).Append('\n');
                }
                if (c.Controls.Count > 0 && !(c is TextBox)) DescribeControls(sb, c);
            }
        }

        void RenderShot()
        {
            try
            {
                if (!app.Demo) RefreshTable(sampler.Current.Time);
                monitor.Graphs.UpdateScales();
                views[current].Arrange();
                views[current].SyncState();
                if (shot.Hover >= 0 && current == 0) monitor.Graphs.SetHoverFraction(shot.Hover);
                monitor.Graphs.EnsureCache();
                Size cs = Client;
                using (Bitmap bmp = new Bitmap(cs.Width, cs.Height, PixelFormat.Format32bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp)) g.Clear(app.Skin.Ui.P.Rule);
                    bar.DrawToBitmap(bmp, bar.Bounds);
                    ViewBase v = views[current];
                    v.DrawToBitmap(bmp, v.Bounds);
                    bmp.Save(shot.Png, ImageFormat.Png);
                }
                if (!string.IsNullOrEmpty(shot.Describe)) WriteDescribe(shot.Describe);
                ShotExitCode = 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(shot.Png + ".error.txt", ex.ToString()); }
                catch (Exception) { }
                ShotExitCode = 1;
            }
            Close();
        }

        // --- self-test access ---------------------------------------------------------------------

        public ViewBase[] Views { get { return views; } }
        public TopBar Bar { get { return bar; } }
        public MonitorView Monitor { get { return monitor; } }
        public AppState App { get { return app; } }

        public void SelectView(int i) { ShowView(i, false); }
    }
}
