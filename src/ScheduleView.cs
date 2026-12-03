// The Schedule view (spec 5.9): automatic runs, built like the tracker's Settings page.
using System;
using System.Drawing;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class ScheduleView : ViewBase
    {
        public const string Intro = "PoolWatch can move memory out of RAM by itself. Runs carry on when this window is closed and after a restart, for as long as this is switched on. Moving memory out frees RAM; it does not shrink the pool.";
        public const string HelpAuto = "Windows asks for permission once, the first time you switch this on.";
        public const string HelpEvery = "From every 5 minutes to every 24 hours.";
        public const string HelpDaily = "Once a day. If the PC is off or asleep at that time, the run happens when it is next on.";
        public const string HelpFull = "Moving memory out makes running programs stutter for a moment, so a run is skipped while a game, a video or a presentation fills the screen.";

        public static string HelpSkip(string inRam)
        {
            return "A run is skipped while less paged pool than this is in RAM. That saves a slow minute and disk writes. " + inRam + " is in RAM now.";
        }

        public static readonly int[] SkipValues = { 0, 2048, 4096, 8192 };

        public readonly Switch AutoSwitch, FullSwitch;
        public readonly SegmentGroup Mode, Unit, Skip;
        public readonly Field Number, Time;
        public readonly PushButton MoveNow;
        // While a move by hand asks first (spec 6), in MoveNow's place.
        public readonly PushButton AskMove, AskCancel;
        public readonly LinkButton UpdateLink;

        int left, contentRight, yTitle, yIntro, introLines, yRows, yInfo, yLog, logRows, logRowH, actionsLeft;
        Rectangle moveRect;
        bool arrangedDaily;
        readonly int[] rowTop = new int[4];
        readonly int[] rowH = new int[4];
        string sigSkip = "", sigInfo = "", sigLog = "";
        static readonly string[] rowNames = { "Run automatically", "How often", "Skip a run when little is in RAM", "Skip while something is full screen" };

        public ScheduleView(AppState app) : base(app, "schedule", "Schedule")
        {
            AutoSwitch = new Switch(app.Skin, "Run automatically");
            Mode = new SegmentGroup(app.Skin, "How often", "Every", "Daily at");
            Number = new Field(app.Skin, "Interval", true);
            Unit = new SegmentGroup(app.Skin, "Unit", "minutes", "hours");
            Time = new Field(app.Skin, "Time of day", false);
            Skip = new SegmentGroup(app.Skin, "Skip a run when little is in RAM", "Never skip", "2 GB", "4 GB", "8 GB");
            FullSwitch = new Switch(app.Skin, "Skip while something is full screen");
            MoveNow = new PushButton(app.Skin, "Move out of RAM now", false);
            AskMove = new PushButton(app.Skin, "Move anyway", false);
            AskCancel = new PushButton(app.Skin, "Cancel", false);
            UpdateLink = new LinkButton(app.Skin, "Update it");
            Controls.Add(AutoSwitch);
            Controls.Add(Mode);
            Controls.Add(Number);
            Controls.Add(Time);
            Controls.Add(Unit);
            Controls.Add(Skip);
            Controls.Add(FullSwitch);
            Controls.Add(MoveNow);
            Controls.Add(AskMove);
            Controls.Add(AskCancel);
            Controls.Add(UpdateLink);
        }

        int Content { get { return Math.Min(Px(860), Width - 2 * Px(24)); } }

        public override void Arrange()
        {
            if (Stats.On) Stats.Layouts++;
            Ui ui = U;
            if (ui == null) return;
            left = Px(24);
            contentRight = left + Content;
            yTitle = Px(18);
            yIntro = yTitle + ui.Page.LineHeight + Px(6);
            int introW = Math.Min(Px(620), Content);
            introLines = Rich.Get(Intro, ui.Body, ui.P.Ink2, null, ui.P.Ink2).LineCount(introW);
            yRows = yIntro + introLines * ui.Body.LineHeight + Px(16);
            int helpW = HelpWidth(ui);
            arrangedDaily = app.Auto.Daily;
            string[] worstHelp = { HelpAuto, arrangedDaily ? HelpDaily : HelpEvery, HelpSkip("88.8 GB"), HelpFull };
            int y = yRows;
            for (int r = 0; r < 4; r++)
            {
                int lines = Rich.Get(worstHelp[r], ui.Body, ui.P.Ink2, ui.Fig13, ui.P.Ink2).LineCount(helpW);
                rowTop[r] = y;
                rowH[r] = Px(13) + ui.Semi.LineHeight + lines * ui.Body.LineHeight + Px(13) + ui.Hair;
                y += rowH[r];
            }
            // Controls, right-aligned and vertically centred in their rows.
            Size sw = Switch.Preferred(ui);
            Color back = ui.P.Surface;
            foreach (Control c in Controls)
            {
                PwControl pc = c as PwControl;
                if (pc != null) pc.Back = back;
                SegmentGroup sg = c as SegmentGroup;
                if (sg != null) sg.Back = back;
            }
            Place(AutoSwitch, new Rectangle(contentRight - sw.Width, Mid(0, sw.Height), sw.Width, sw.Height), true);
            Place(FullSwitch, new Rectangle(contentRight - sw.Width, Mid(3, sw.Height), sw.Width, sw.Height), true);
            Size sk = Skip.Preferred(ui);
            Skip.Bounds = new Rectangle(contentRight - sk.Width, Mid(2, sk.Height), sk.Width, sk.Height);
            Skip.Arrange(ui);
            ArrangeHowOften(ui);

            yInfo = rowTop[3] + rowH[3] + Px(16);
            Size mb = MoveNow.PreferredWithRing(ui);
            moveRect = new Rectangle(contentRight - mb.Width, yInfo, mb.Width, mb.Height);
            actionsLeft = contentRight - Math.Max(mb.Width, AskPairWidth(ui));
            PlaceMoveButtons(ui);
            int line3 = yInfo + 2 * ui.Body.LineHeight + Px(4);
            Size ul = UpdateLink.Preferred(ui);
            int ux = left + Px(20) + ui.Body.Width("The copy that runs automatically is from another build.") + Px(6);
            Place(UpdateLink, new Rectangle(ux, line3, ul.Width, ul.Height), CopyStale);
            yLog = line3 + ui.Body.LineHeight + Px(26);
            logRowH = ui.Body.LineHeight + 2 * Px(6) + ui.Hair;
            int bottom = Height - Px(24) - Px(8);
            logRows = Math.Max(0, Math.Min(20, (bottom - yLog - ui.Semi.LineHeight) / logRowH));
            sigSkip = sigInfo = sigLog = "";
            Invalidate(true);
        }

        int AskPairWidth(Ui ui)
        {
            return AskMove.Preferred(ui).Width + Px(8) + AskCancel.Preferred(ui).Width;
        }

        // "Move out of RAM now", or while it asks first "Move anyway" and "Cancel", ending where it ends.
        void PlaceMoveButtons(Ui ui)
        {
            bool asking = app.AskView == 2;
            Place(MoveNow, moveRect, !asking);
            Size ac = AskCancel.Preferred(ui), am = AskMove.Preferred(ui);
            Rectangle cancel = new Rectangle(contentRight - ac.Width, yInfo, ac.Width, moveRect.Height);
            Place(AskCancel, cancel, asking);
            Place(AskMove, new Rectangle(cancel.Left - Px(8) - am.Width, yInfo, am.Width, moveRect.Height), asking);
        }

        static string LongerOf(Ui ui, string a, string b, int width)
        {
            return ui.Body.Width(a) >= ui.Body.Width(b) ? a : b;
        }

        int HelpWidth(Ui ui)
        {
            return Math.Min(Px(430), Math.Max(Px(200), Content - Px(380)));
        }

        int Mid(int r, int h)
        {
            return rowTop[r] + (rowH[r] - U.Hair - h) / 2;
        }

        // "How often": the Every/Daily at control, then either a number field and minutes/hours,
        // or a time field. Both sets are laid out; only the chosen one shows.
        void ArrangeHowOften(Ui ui)
        {
            int fh = Field.HeightFor(ui);
            Size mode = Mode.Preferred(ui), unit = Unit.Preferred(ui);
            int gap = Px(8);
            bool daily = app.Auto.Daily;
            int everyW = mode.Width + gap + Px(56) + gap + unit.Width;
            int dailyW = mode.Width + gap + Px(68);
            int x = contentRight - (daily ? dailyW : everyW);
            Mode.Bounds = new Rectangle(x, Mid(1, mode.Height), mode.Width, mode.Height);
            Mode.Arrange(ui);
            int fx = x + mode.Width + gap;
            Place(Number, new Rectangle(fx, Mid(1, fh), Px(56), fh), !daily);
            Place(Time, new Rectangle(fx, Mid(1, fh), Px(68), fh), daily);
            Number.Arrange(ui);
            Time.Arrange(ui);
            Unit.Visible = !daily;
            Unit.Bounds = new Rectangle(fx + Px(56) + gap, Mid(1, unit.Height), unit.Width, unit.Height);
            Unit.Arrange(ui);
        }

        bool CopyStale
        {
            get { return !AppMode.Test && app.Task != null && app.Task.Installed && !app.Task.Current && !app.Demo; }
        }

        public override void SyncState()
        {
            if (Stats.On) Stats.SyncStates++;
            Ui ui = U;
            AutoSettings a = app.Auto;
            MoveNow.Busy = app.MovePending;
            if (!IsCurrent)
            {
                stale = true;
                return;
            }
            stale = false;
            // While a request or an install is under way the switch shows what was asked for.
            AutoSwitch.SetOn(app.AutoBusy ? app.Auto.On : app.AutoShownOn, false);
            Mode.Select(a.Daily ? 1 : 0, false, false);
            Unit.Select(a.ShowHours ? 1 : 0, false, false);
            Number.Saved = a.ShowHours ? (a.EveryMinutes / 60).ToString() : a.EveryMinutes.ToString();
            Time.Saved = Words.TimeText(a.DailyAt);
            int sk = Array.IndexOf(SkipValues, a.SkipBelowMB);
            Skip.Select(sk < 0 ? 2 : sk, false, false);
            FullSwitch.SetOn(a.SkipFullScreen, false);
            MoveNow.Busy = app.MovePending;
            AutoSwitch.Enabled = !app.AutoBusy;
            if (ui != null)
            {
                // The "How often" row's height follows its help text, so a change of mode moves
                // the rows below it.
                if (arrangedDaily != a.Daily && Width > 0) Arrange();
                else ArrangeHowOften(ui);
                PlaceMoveButtons(ui);
                UpdateLink.Visible = CopyStale;
            }
            OnTick();
        }

        Rectangle RowRect(int r)
        {
            return Rectangle.FromLTRB(left, rowTop[r], contentRight, rowTop[r] + rowH[r]);
        }

        Rectangle InfoRect
        {
            get { return Rectangle.FromLTRB(left, yInfo, Math.Max(left + 1, actionsLeft - 1), yInfo + 3 * U.Body.LineHeight + Px(4)); }
        }

        Rectangle LogRect
        {
            get { return Rectangle.FromLTRB(left, yLog, contentRight, Math.Max(yLog + 1, Height - Px(24))); }
        }

        string InRamText()
        {
            int i = app.History.Count - 1;
            return i >= 0 && app.ResidentAvailable ? Fmt.Bytes(app.History.Value(History.SResident, i)) : Fmt.Dash;
        }

        public override void OnTick()
        {
            if (U == null) return;
            string skip = InRamText();
            if (skip != sigSkip)
            {
                sigSkip = skip;
                Invalidate(RowRect(2));
            }
            DateTime now = app.Now;
            string info = NextText(now) + "|" + Words.LastRunValue(app.LastRun, now) + "|" + CopyStale;
            if (info != sigInfo)
            {
                sigInfo = info;
                Invalidate(InfoRect);
            }
            string log = app.RunLog.Count + "|" + (app.RunLog.Count > 0 ? app.RunLog[0].Format() : "") + "|" + now.ToString("yyyyMMdd");
            if (log != sigLog)
            {
                sigLog = log;
                Invalidate(LogRect);
            }
        }

        string NextText(DateTime now)
        {
            return Words.NextRunValue(app.TaskActive && app.Auto.On, app.NextRun, now);
        }

        protected override void PaintShapes(Graphics g, Rectangle clip)
        {
            Ui ui = U;
            int hair = ui.Hair;
            for (int r = 0; r < 4; r++)
                if (Dirty(clip, RowRect(r))) g.FillRectangle(ui.Rule, left, rowTop[r] + rowH[r] - hair, contentRight - left, hair);
            if (CopyStale && Dirty(clip, InfoRect))
            {
                int line3 = yInfo + 2 * ui.Body.LineHeight + Px(4);
                int b = ui.Body.Baseline(line3);
                ui.StatusGlyph(g, 1, left, b - ui.Body.Ascent * 0.36f, Px(13));
            }
            if (!Dirty(clip, LogRect)) return;
            int rowsTop = yLog + ui.Semi.LineHeight;
            int n = Math.Min(logRows, app.RunLog.Count);
            for (int r = 0; r < n; r++) g.FillRectangle(ui.Rule, left, rowsTop + (r + 1) * logRowH - hair, contentRight - left, hair);
        }

        protected override void PaintText(Painter p, Rectangle clip)
        {
            Ui ui = U;
            Color ink = ui.P.Ink, ink2 = ui.P.Ink2, ink3 = ui.P.Ink3;
            bool all = p.Record != null;
            if (all || Dirty(clip, Rectangle.FromLTRB(left, yTitle, contentRight, yRows)))
            {
                p.Text("Schedule", ui.Page, left, ui.Page.Baseline(yTitle), ink);
                p.Paragraph(Rich.Get(Intro, ui.Body, ink2, null, ink2), left, yIntro, Math.Min(Px(620), Content), ui.Body.LineHeight, 10);
            }
            int helpW = HelpWidth(ui);
            string[] help = { HelpAuto, app.Auto.Daily ? HelpDaily : HelpEvery, HelpSkip(InRamText()), HelpFull };
            for (int r = 0; r < 4; r++)
            {
                if (!all && !Dirty(clip, RowRect(r))) continue;
                int y = rowTop[r] + Px(13);
                p.Text(rowNames[r], ui.Semi, left, ui.Semi.Baseline(y), ink);
                // Only the live amount in the skip row is a figure; the other help texts are words.
                p.Paragraph(Rich.Get(help[r], ui.Body, ink2, r == 2 ? ui.Fig13 : null, ink2), left, y + ui.Semi.LineHeight, helpW, ui.Body.LineHeight, 6);
            }
            DateTime now = app.Now;
            if (all || Dirty(clip, InfoRect)) PaintInfo(p, ui, now);
            if (all || Dirty(clip, LogRect)) PaintLog(p, ui, now);
        }

        void PaintInfo(Painter p, Ui ui, DateTime now)
        {
            Color ink = ui.P.Ink, ink2 = ui.P.Ink2;
            int lx = left + Px(110);
            int b1 = ui.Body.Baseline(yInfo);
            int b2 = ui.Body.Baseline(yInfo + ui.Body.LineHeight);
            p.Text("Next run", ui.Body, left, b1, ink2);
            p.Mixed(Rich.Get(NextText(now), ui.Body, ink, ui.Fig13, ink), lx, b1);
            p.Text("Last run", ui.Body, left, b2, ink2);
            int lastW = actionsLeft - Px(16) - lx;
            p.Mixed(Rich.Get(Painter.Fit(Words.LastRunValue(app.LastRun, now), ui.Body, lastW), ui.Body, ink, ui.Fig13, ink), lx, b2);
            if (CopyStale)
            {
                int line3 = yInfo + 2 * ui.Body.LineHeight + Px(4);
                p.Text("The copy that runs automatically is from another build.", ui.Body, left + Px(20), ui.Body.Baseline(line3), ink);
            }
        }

        void PaintLog(Painter p, Ui ui, DateTime now)
        {
            Color ink = ui.P.Ink, ink2 = ui.P.Ink2, ink3 = ui.P.Ink3;
            // The run log shows fewer rows when the view is short, and none (heading included) when
            // not even one fits.
            if (logRows == 0) return;
            p.Text("Recent runs", ui.Semi, left, ui.Semi.Baseline(yLog), ink);
            int rowsTop = yLog + ui.Semi.LineHeight;
            if (app.RunLog.Count == 0)
            {
                if (logRows > 0) p.Text("No runs yet.", ui.Body, left, ui.Body.BaselineIn(rowsTop, logRowH - ui.Hair), ink2);
                return;
            }
            int kindX = left + Px(130) + Px(12), whatX = kindX + Px(110) + Px(12);
            int n = Math.Min(logRows, app.RunLog.Count);
            for (int r = 0; r < n; r++)
            {
                RunEntry e = app.RunLog[r];
                int b = ui.Body.BaselineIn(rowsTop + r * logRowH, logRowH - ui.Hair);
                p.Mixed(Rich.Get(Words.RunWhen(e, now), ui.Body, ink3, ui.Fig13, ink3), left, b);
                p.Text(Words.RunKind(e), ui.Body, kindX, b, ink);
                string what = Painter.Fit(Words.RunSentence(e), ui.Body, contentRight - whatX);
                p.Mixed(Rich.Get(what, ui.Body, ink, ui.Fig13, ink), whatX, b);
            }
        }

        public override string Overflow()
        {
            Ui ui = U;
            string bad = "";
            int info = yInfo + 2 * ui.Body.LineHeight + Px(4) + ui.Body.LineHeight;
            if (info > StatusTop) bad += "parts 1 to 4 end at " + info + ", status line at " + StatusTop + "; ";
            int helpRight = left + HelpWidth(ui) + Px(16);
            Control[] row = { AutoSwitch, Mode, Skip, FullSwitch };
            foreach (Control c in row) if (c.Left < helpRight) bad += c.Text + " crowds its help text; ";
            if (ui.Semi.Width(rowNames[2]) > Skip.Left - left - Px(16)) bad += "skip row name runs into its control; ";
            // The question of a move by hand that asks first (spec 6) is one status line here.
            string question = Words.AskLittleInRam(888.8 * 1024 * 1024);
            int room = StatusRoom(false);
            if (ui.Note.Width(question) > room) bad += "the question does not fit the status line (" + ui.Note.Width(question) + " > " + room + "); ";
            if (actionsLeft < left + Px(110) + Px(120)) bad += "the move buttons crowd the run block; ";
            return bad;
        }

        public override string LayoutSignature()
        {
            return base.LayoutSignature() + " log " + logRows + " at " + yLog;
        }
    }
}
