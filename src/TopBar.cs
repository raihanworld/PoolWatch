// The top bar (spec 5.5): brand, four tabs with one travelling underline, the "Show last"
// control and the live status. It repaints only when one of its strings or states changes.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class TopBar : Control, IUnderlineHost
    {
        public static readonly string[] TabCaptions = { "Monitor", "Pool tags", "Schedule", "Settings" };

        readonly AppState app;
        public readonly TabButton[] Tabs = new TabButton[4];
        public readonly SegmentGroup ShowLast;
        readonly Painter painter = new Painter();
        int current;
        RectangleF underline;
        bool showLabel = true;
        Rectangle markRect, liveRect, labelRect;
        int nameX;
        double ringSpin;

        public event Action<int> TabChosen;

        public TopBar(AppState app)
        {
            this.app = app;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            for (int i = 0; i < 4; i++)
            {
                TabButton t = new TabButton(app.Skin, i, TabCaptions[i]);
                int k = i;
                t.Activated += delegate { Choose(k); };
                t.Arrow += delegate(int from, int d)
                {
                    int to = from + d;
                    if (to < 0 || to > 3) return;
                    Choose(to);
                    if (FocusGate.MayFocus(this) && Tabs[to].CanFocus) Tabs[to].Focus();
                };
                Tabs[i] = t;
                Controls.Add(t);
            }
            ShowLast = new SegmentGroup(app.Skin, "Show last", AppState.SpanCaptions);
            Controls.Add(ShowLast);
            SetCurrent(0, false);
        }

        Ui U { get { return app.Skin.Ui; } }

        protected override void OnInvalidated(InvalidateEventArgs e)
        {
            base.OnInvalidated(e);
            Stats.Invalidated(this, e.InvalidRect);
        }

        public int Current { get { return current; } }

        public RectangleF Underline { get { return underline; } }

        public static int BarHeight(Ui ui) { return ui.Px(52); }

        void Choose(int i)
        {
            Action<int> h = TabChosen;
            if (h != null) h(i);
        }

        // Called by MainForm when the view changes (from a tab, a link or Ctrl+number).
        public void SetCurrent(int i, bool animate)
        {
            current = i;
            for (int k = 0; k < 4; k++)
            {
                Tabs[k].Current = k == i;
                Tabs[k].TabStop = k == i;
            }
            RectangleF to = UnderlineFor(i);
            if (animate && underline.Width > 0 && U != null)
            {
                RectangleF from = underline;
                app.Skin.Anim.Run(this, 250, delegate(double p)
                {
                    RectangleF old = underline;
                    underline = new RectangleF((float)(from.X + (to.X - from.X) * p), to.Y,
                                               (float)(from.Width + (to.Width - from.Width) * p), to.Height);
                    InvalidateUnderline(old);
                    InvalidateUnderline(underline);
                });
            }
            else
            {
                app.Skin.Anim.Stop(this);
                RectangleF old = underline;
                underline = to;
                InvalidateUnderline(old);
                InvalidateUnderline(underline);
            }
        }

        void InvalidateUnderline(RectangleF r)
        {
            if (r.Width <= 0) return;
            Rectangle ri = Rectangle.FromLTRB((int)Math.Floor(r.Left) - 1, (int)Math.Floor(r.Top) - 1,
                                              (int)Math.Ceiling(r.Right) + 1, (int)Math.Ceiling(r.Bottom) + 1);
            Invalidate(ri);
            foreach (TabButton t in Tabs)
            {
                if (t.Bounds.IntersectsWith(ri)) t.Invalidate();
            }
        }

        RectangleF UnderlineFor(int i)
        {
            Ui ui = U;
            if (ui == null || Tabs[i].Width == 0) return RectangleF.Empty;
            Rectangle b = Tabs[i].Bounds;
            int pad = ui.Px(12);
            int th = Math.Max(2, ui.Px(2));
            return new RectangleF(b.Left + pad, Height - th, b.Width - 2 * pad, th);
        }

        // --- layout ---------------------------------------------------------------------------

        public void Arrange()
        {
            if (Stats.On) Stats.Layouts++;
            Ui ui = U;
            if (ui == null) return;
            int h = Height, pad = ui.Px(20);
            int mark = ui.Px(22);
            markRect = new Rectangle(pad, (h - mark) / 2, mark, mark);
            nameX = markRect.Right + ui.Px(9);
            int x = nameX + ui.Brand.Width("PoolWatch") + ui.Px(28);
            for (int i = 0; i < 4; i++)
            {
                // Tabs are as wide as their semibold text, so choosing one never moves the others.
                int w = ui.Semi.Width(TabCaptions[i]) + 2 * ui.Px(12);
                Tabs[i].Back = ui.P.Plane;
                Tabs[i].Bounds = new Rectangle(x, 0, w, h);
                x += w + ui.Px(2);
            }
            int tabsRight = x - ui.Px(2);

            ShowLast.Back = ui.P.Plane;
            Size sg = ShowLast.Preferred(ui);
            int liveW = LiveWidth(ui, app.LiveText);
            int liveLeft = Width - pad - liveW;
            int segRight = liveLeft - ui.Px(18);
            int segLeft = segRight - sg.Width;
            int labelW = ui.Body.Width("Show last");
            int labelLeft = segLeft - ui.Px(8) - labelW;
            // Leave the label out when the bar would be crowded with the longest live text.
            int worstLabelLeft = Width - pad - LiveWidth(ui, AppState.LongestLiveText) - ui.Px(18) - sg.Width - ui.Px(8) - labelW;
            showLabel = worstLabelLeft >= tabsRight + ui.Px(24);
            ShowLast.Bounds = new Rectangle(segLeft, (h - sg.Height) / 2, sg.Width, sg.Height);
            ShowLast.Arrange(ui);
            labelRect = showLabel ? new Rectangle(labelLeft, 0, labelW, h) : Rectangle.Empty;
            liveRect = new Rectangle(liveLeft - ui.Px(4), 0, Width - (liveLeft - ui.Px(4)), h);
            SetCurrent(current, false);
            Invalidate();
        }

        static int LiveWidth(Ui ui, string text)
        {
            return ui.Px(7) + ui.Px(7) + ui.Note.Width(text);
        }

        public bool LabelShown { get { return showLabel; } }

        // With the longest live text, the controls must still clear the tabs; for the self-test.
        public string Overflow()
        {
            Ui ui = U;
            int pad = ui.Px(20);
            int tabsRight = Tabs[3].Right;
            Size sg = ShowLast.Preferred(ui);
            int worstSegLeft = Width - pad - LiveWidth(ui, AppState.LongestLiveText) - ui.Px(18) - sg.Width;
            string bad = "";
            if (worstSegLeft < tabsRight + ui.Px(8)) bad += "Show last control meets the tabs; ";
            if (showLabel && labelRect.Left < tabsRight + ui.Px(8)) bad += "Show last label meets the tabs; ";
            return bad;
        }

        // The live text changed (a move started or ended, or the update speed changed).
        public void LiveChanged()
        {
            Arrange();
            if (app.Live != LiveState.Live)
            {
                app.Skin.Anim.Loop(liveKey, 700, delegate(double p) { ringSpin = p; Invalidate(DotRect); });
            }
            else app.Skin.Anim.Stop(liveKey);
        }

        readonly object liveKey = new object();
        readonly object pingKey = new object();

        public void Ping()
        {
            app.Skin.Anim.Run(pingKey, 1200, delegate(double p)
            {
                app.Ping = p >= 1 ? -1 : p;
                Invalidate(PingRect);
            });
        }

        Rectangle DotRect
        {
            get
            {
                Ui ui = U;
                int d = ui.Px(12);
                Point c = DotCenter(ui);
                return new Rectangle(c.X - d / 2 - 1, c.Y - d / 2 - 1, d + 2, d + 2);
            }
        }

        Rectangle PingRect
        {
            get
            {
                Ui ui = U;
                int d = ui.Px(30);
                Point c = DotCenter(ui);
                return new Rectangle(c.X - d / 2, c.Y - d / 2, d, d);
            }
        }

        Point DotCenter(Ui ui)
        {
            int tw = ui.Note.Width(app.LiveText);
            int textLeft = Width - ui.Px(20) - tw;
            return new Point(textLeft - ui.Px(7) - ui.Px(7) / 2, Height / 2);
        }

        // --- painting -------------------------------------------------------------------------

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            g.Clear(ui.P.Plane);
            Ui.FillRound(g, ui.BrandFill, markRect, ui.Px(5));
            // The underline in the gaps between tabs while it travels.
            if (underline.Width > 0) Ui.FillRound(g, ui.Ink, underline, ui.Px(1));

            Point dot = DotCenter(ui);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (app.Live == LiveState.Live)
            {
                float d = ui.Px(7);
                g.FillEllipse(ui.Good, dot.X - d / 2f, dot.Y - d / 2f, d, d);
            }
            else
            {
                float d = ui.Px(9);
                using (Pen pen = new Pen(ui.P.Good, Math.Max(1.5f, ui.Px(2))))
                    g.DrawArc(pen, dot.X - d / 2f, dot.Y - d / 2f, d, d, (float)(-60 + ringSpin * 360), 300);
            }
            if (app.Ping >= 0)
            {
                float d = (float)(ui.Px(7) + (ui.Px(26) - ui.Px(7)) * app.Ping);
                int alpha = (int)Math.Round(255 * (1 - app.Ping));
                using (Pen pen = new Pen(Color.FromArgb(alpha, ui.P.Good), Math.Max(1f, ui.Px(1.5))))
                    g.DrawEllipse(pen, dot.X - d / 2f, dot.Y - d / 2f, d, d);
            }
            g.SmoothingMode = SmoothingMode.None;

            painter.Begin(g);
            try
            {
                Face m = ui.Mark;
                int mw = m.Width("P");
                painter.Run("P", 0, 1, m, markRect.X + (markRect.Width - mw) / 2 + ui.Px(0.5), m.BaselineIn(markRect.Y, markRect.Height) + ui.Px(0.5), ui.P.BrandInk);
                painter.Text("PoolWatch", ui.Brand, nameX, ui.Brand.BaselineIn(0, Height), ui.P.Ink);
                if (showLabel) painter.Text("Show last", ui.Body, labelRect.X, ui.Body.BaselineIn(0, Height), ui.P.Ink3);
                painter.TextRight(app.LiveText, ui.Note, Width - ui.Px(20), ui.Note.BaselineIn(0, Height), ui.P.Ink3);
            }
            finally
            {
                painter.End();
            }
            if (app.Skin.KeyboardCues && ShowLast.ContainsFocus) FocusRing.Draw(g, ui, ShowLast.Bounds, ui.Px(7));
        }
    }
}
