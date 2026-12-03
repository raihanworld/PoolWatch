// The Settings view (spec 5.10): the token-leak workaround, window settings, and what the
// numbers mean.
using System;
using System.Drawing;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class SettingsView : ViewBase
    {
        public const string HelpSignIn = "Windows switches the workaround off when you sign in, and other programs can switch it off too. With this on, PoolWatch switches it back on whenever it finds it off.";
        public const string HelpStart = "PoolWatch starts in the notification area when you sign in, without opening this window.";
        public const string HelpInterval = "How often readings are taken. Faster updates cost a little more processor time.";
        public const string HelpOnTop = "Keeps this window above the others.";
        public const string HelpTheme = "Light, dark, or whatever Windows is set to.";
        public const string HelpWorkOn = "On. Windows' focus timeout is 0, which stops most token leaks from console programs. Apps can take focus more freely while it is on.";

        public static string HelpWorkOff(string ms)
        {
            return "Off. Windows' focus timeout is " + ms + " ms. On affected Windows 11 builds, console programs then leave a token behind each time they start.";
        }

        public static readonly string[] Notes =
        {
            "Paged pool is kernel memory that Windows may move to the pagefile. Non-paged pool always stays in RAM.",
            "Memory in use is counted as Task Manager counts it. Memory waiting to be written to disk is not in it.",
            "Move out of RAM empties every program's working set, the same action as RAMMap's Empty Working Sets. Programs take back the memory they use, usually within minutes, so it is not a way to free RAM for good. It does not shrink the pool: only a restart frees leaked pool memory.",
            "Tokens leaked per second compares the lowest token count of the last 10 seconds with the lowest a minute earlier, so programs starting and stopping do not count as a leak.",
            "Version 2.1."
        };

        public readonly Switch Workaround, SignIn, StartWin, OnTop;
        public readonly SegmentGroup Interval, Theme;

        int left, contentRight, yNotesHead, notesShown;
        const int Rows = 6;
        readonly int[] rowTop = new int[Rows];
        readonly int[] rowH = new int[Rows];
        readonly int[] headTop = new int[2];
        readonly int[] noteTop = new int[Notes.Length];
        static readonly string[] rowNames = { "Token-leak workaround", "Keep it on", "Start with Windows", "Update every", "Keep on top", "Appearance" };
        string sig = "";

        public SettingsView(AppState app) : base(app, "settings", "Settings")
        {
            Workaround = new Switch(app.Skin, "Token-leak workaround");
            SignIn = new Switch(app.Skin, "Keep it on");
            StartWin = new Switch(app.Skin, "Start with Windows");
            Interval = new SegmentGroup(app.Skin, "Update every", AppState.IntervalCaptions);
            OnTop = new Switch(app.Skin, "Keep on top");
            Theme = new SegmentGroup(app.Skin, "Appearance", "Follow Windows", "Light", "Dark");
            Controls.Add(Workaround);
            Controls.Add(SignIn);
            Controls.Add(StartWin);
            Controls.Add(Interval);
            Controls.Add(OnTop);
            Controls.Add(Theme);
        }

        int Content { get { return Math.Min(Px(760), Width - 2 * Px(24)); } }

        // Help text is at most 430 px wide, as on the Schedule view. With the "Start with Windows"
        // row the two setting groups no longer fit the minimum window height that way, so when they
        // would not fit, the help may run up to the widest control's left edge (still within the
        // content width), which saves a line in three rows.
        int helpWidth;

        int HelpWidth(Ui ui) { return helpWidth > 0 ? helpWidth : NarrowHelp(ui); }

        int NarrowHelp(Ui ui) { return Math.Min(Px(430), Math.Max(Px(200), Content - Px(330))); }

        int WideHelp(Ui ui)
        {
            int widest = Math.Max(Math.Max(Interval.Preferred(ui).Width, Theme.Preferred(ui).Width), Switch.Preferred(ui).Width);
            return Math.Max(NarrowHelp(ui), Content - widest - Px(32));
        }

        public override void Arrange()
        {
            if (Stats.On) Stats.Layouts++;
            Ui ui = U;
            if (ui == null) return;
            left = Px(24);
            contentRight = left + Content;
            helpWidth = NarrowHelp(ui);
            int end = RowsFrom(ui);
            if (end > Height - Px(24))
            {
                helpWidth = WideHelp(ui);
                RowsFrom(ui);
            }
            int y = rowTop[Rows - 1] + rowH[Rows - 1];
            ArrangeControls(ui);
            ArrangeNotes(ui, y);
            sig = "";
            Invalidate(true);
        }

        // Rows and headings for the current help width; returns where the last row ends.
        int RowsFrom(Ui ui)
        {
            int helpW = helpWidth;
            int lines0 = Math.Max(Lines(ui, HelpWorkOn, helpW), Lines(ui, HelpWorkOff("200,000"), helpW));
            string[] help = { HelpWorkOn, HelpSignIn, HelpStart, HelpInterval, HelpOnTop, HelpTheme };
            int y = Px(18);
            headTop[0] = y;
            y += ui.Semi.LineHeight;
            for (int r = 0; r < Rows; r++)
            {
                if (r == 2)
                {
                    y += Px(30);
                    headTop[1] = y;
                    y += ui.Semi.LineHeight;
                }
                int lines = r == 0 ? lines0 : Lines(ui, help[r], helpW);
                rowTop[r] = y;
                rowH[r] = Px(13) + ui.Semi.LineHeight + lines * ui.Body.LineHeight + Px(13) + ui.Hair;
                y += rowH[r];
            }
            return y;
        }

        void ArrangeControls(Ui ui)
        {
            Color back = ui.P.Surface;
            Size sw = Switch.Preferred(ui);
            Workaround.Back = back; SignIn.Back = back; StartWin.Back = back; OnTop.Back = back; Interval.Back = back; Theme.Back = back;
            Place(Workaround, new Rectangle(contentRight - sw.Width, Mid(0, sw.Height), sw.Width, sw.Height), true);
            Place(SignIn, new Rectangle(contentRight - sw.Width, Mid(1, sw.Height), sw.Width, sw.Height), true);
            Place(StartWin, new Rectangle(contentRight - sw.Width, Mid(2, sw.Height), sw.Width, sw.Height), true);
            Size iv = Interval.Preferred(ui);
            Interval.Bounds = new Rectangle(contentRight - iv.Width, Mid(3, iv.Height), iv.Width, iv.Height);
            Interval.Arrange(ui);
            Place(OnTop, new Rectangle(contentRight - sw.Width, Mid(4, sw.Height), sw.Width, sw.Height), true);
            Size th = Theme.Preferred(ui);
            Theme.Bounds = new Rectangle(contentRight - th.Width, Mid(5, th.Height), th.Width, th.Height);
            Theme.Arrange(ui);
        }

        // The notes list: items are dropped from the end when the view is too short, then the
        // heading with them.
        void ArrangeNotes(Ui ui, int y)
        {
            yNotesHead = y + Px(30);
            int bottom = Height - Px(24) - Px(8);
            int ny = yNotesHead + ui.Semi.LineHeight + Px(4);
            notesShown = 0;
            for (int k = 0; k < Notes.Length; k++)
            {
                int h = Lines(ui, Notes[k], NoteWidth(ui)) * ui.Body.LineHeight;
                if (ny + h > bottom) break;
                noteTop[k] = ny;
                ny += h + Px(6);
                notesShown++;
            }
        }

        int NoteWidth(Ui ui) { return Math.Min(Px(430), Content - Px(18)); }

        static int Lines(Ui ui, string s, int w)
        {
            return Rich.Get(s, ui.Body, ui.P.Ink2, ui.Fig13, ui.P.Ink2).LineCount(w);
        }

        static Rich FixRich(Ui ui, string line)
        {
            return Rich.Get(line, ui.Note, ui.P.Ink3, ui.FigNote, ui.P.Ink2);
        }

        // The widest line section 8 can produce, for the fit check.
        public const string WidestFixLine = "Microsoft fixed this leak in Windows build 88888.10075 (KB5132057). This PC has 88888.88888.";

        int Mid(int r, int h)
        {
            return rowTop[r] + (rowH[r] - U.Hair - h) / 2;
        }

        public override void SyncState()
        {
            if (Stats.On) Stats.SyncStates++;
            if (!IsCurrent)
            {
                stale = true;
                return;
            }
            stale = false;
            Workaround.SetOn(app.FltKnown && app.FltLive == 0, false);
            Workaround.Enabled = app.FltKnown && !app.FltBusy;
            SignIn.SetOn(app.SignInChecked, false);
            SignIn.Enabled = true;   // works from the test key in test mode (7.7)
            int iv = Array.IndexOf(AppState.Intervals, app.IntervalMs);
            Interval.Select(iv < 0 ? 1 : iv, false, false);
            StartWin.SetOn(app.StartWithWindows, false);
            StartWin.Enabled = !AppMode.Test;
            OnTop.SetOn(app.KeepOnTop, false);
            Theme.Select(app.Theme, false, false);
            OnTick();
        }

        Rectangle RowRect(int r)
        {
            return Rectangle.FromLTRB(left, rowTop[r], contentRight, rowTop[r] + rowH[r]);
        }

        public override void OnTick()
        {
            string s = WorkText();
            if (s != sig)
            {
                sig = s;
                Invalidate(RowRect(0));
            }
        }

        string WorkText()
        {
            return !app.FltKnown ? "Windows' focus timeout could not be read." :
                   (app.FltLive == 0 ? HelpWorkOn : HelpWorkOff(Fmt.Count(app.FltLive)));
        }

        protected override void PaintShapes(Graphics g, Rectangle clip)
        {
            Ui ui = U;
            for (int r = 0; r < Rows; r++)
                if (Dirty(clip, RowRect(r))) g.FillRectangle(ui.Rule, left, rowTop[r] + rowH[r] - ui.Hair, contentRight - left, ui.Hair);
            float d = Px(5);
            for (int k = 0; k < notesShown; k++)
            {
                int b = ui.Body.Baseline(noteTop[k]);
                float cy = b - ui.Body.Ascent * 0.36f;
                System.Drawing.Drawing2D.SmoothingMode m = g.SmoothingMode;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.FillEllipse(ui.Ink2, left + Px(4), cy - d / 2, d, d);
                g.SmoothingMode = m;
            }
        }

        protected override void PaintText(Painter p, Rectangle clip)
        {
            Ui ui = U;
            Color ink = ui.P.Ink, ink2 = ui.P.Ink2;
            bool all = p.Record != null;
            if (all || Dirty(clip, new Rectangle(left, headTop[0], contentRight - left, ui.Semi.LineHeight)))
            {
                int hb = ui.Semi.Baseline(headTop[0]);
                int hw = p.Text("Token leak", ui.Semi, left, hb, ink);
                // Microsoft's fix (section 8): one line on the heading's line, so it takes no height.
                if (!string.IsNullOrEmpty(app.FixLine)) p.Mixed(FixRich(ui, app.FixLine), left + hw + Px(12), hb);
            }
            if (all || Dirty(clip, new Rectangle(left, headTop[1], contentRight - left, ui.Semi.LineHeight)))
                p.Text("Window", ui.Semi, left, ui.Semi.Baseline(headTop[1]), ink);
            string[] help = { WorkText(), HelpSignIn, HelpStart, HelpInterval, HelpOnTop, HelpTheme };
            int helpW = HelpWidth(ui);
            for (int r = 0; r < Rows; r++)
            {
                if (!all && !Dirty(clip, RowRect(r))) continue;
                int y = rowTop[r] + Px(13);
                p.Text(rowNames[r], ui.Semi, left, ui.Semi.Baseline(y), ink);
                p.Paragraph(Rich.Get(help[r], ui.Body, ink2, r == 0 ? ui.Fig13 : null, ink2), left, y + ui.Semi.LineHeight, helpW, ui.Body.LineHeight, 6);
            }
            if (notesShown > 0)
            {
                p.Text("What the numbers mean", ui.Semi, left, ui.Semi.Baseline(yNotesHead), ink);
                for (int k = 0; k < notesShown; k++)
                    p.Paragraph(Rich.Get(Notes[k], ui.Body, ink, null, ink), left + Px(18), noteTop[k], NoteWidth(ui), ui.Body.LineHeight, 8);
            }
        }

        public override string Overflow()
        {
            Ui ui = U;
            string bad = "";
            if (rowTop[Rows - 1] + rowH[Rows - 1] > StatusTop) bad += "the two setting groups do not fit (" + (rowTop[Rows - 1] + rowH[Rows - 1]) + " > " + StatusTop + "; rows " + string.Join("/", Array.ConvertAll(rowH, v => v.ToString())) + "); ";
            int helpRight = left + HelpWidth(ui) + Px(16);
            Control[] row = { Workaround, SignIn, StartWin, Interval, OnTop, Theme };
            foreach (Control c in row) if (c.Left < helpRight) bad += c.Text + " crowds its help text; ";
            if (notesShown > 0 && noteTop[notesShown - 1] + Lines(ui, Notes[notesShown - 1], NoteWidth(ui)) * ui.Body.LineHeight > StatusTop) bad += "notes run into the status line; ";
            int fixRight = left + ui.Semi.Width("Token leak") + Px(12) + FixRich(ui, WidestFixLine).Width();
            if (fixRight > contentRight) bad += "the line about Microsoft's fix runs past the content (" + fixRight + " > " + contentRight + "); ";
            return bad;
        }

        public override string LayoutSignature()
        {
            return base.LayoutSignature() + " notes " + notesShown;
        }
    }
}
