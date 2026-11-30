// The plot area of the Monitor view (spec 5.7, 5.13): a child window with the text "Graphs".
// The plots live in the incremental plot cache; this draws the cache, the vertical time
// gridlines, the "moved" words, and the hover hairline with its tip on top.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PoolWatch
{
    // Strip numbers, shared with the plot cache.
    internal static class StripsView
    {
        public const int Paged = 0, NonPaged = 1, Token = 2, Memory = 3, Commit = 4, Cpu = 5, Count = 6;
    }

    internal sealed class GraphsView : Control, IGated
    {
        const int Count = StripsView.Count;
        readonly AppState app;
        readonly PlotCache cache = new PlotCache();
        readonly Painter painter = new Painter();
        readonly Rectangle[] strip = new Rectangle[Count];   // own coordinates
        readonly Rectangle[] plot = new Rectangle[Count];
        readonly double[] scale = new double[Count];

        // Hover: 0 none, 1 pointer (follows an x position), 2 keyboard (follows one sample).
        int hoverMode;
        int hoverX;
        long hoverSeq;
        int lastHoverIndex = -1;
        int paintedHoverX = int.MinValue;

        public event EventHandler HoverChanged;
        public List<string> Record;      // set while a Describe paint runs

        public GraphsView(AppState app)
        {
            this.app = app;
            // No buffer for the whole window: OnPaint writes each pixel once (see there).
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque | ControlStyles.Selectable, true);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, false);
            Text = "Graphs";
            AccessibleName = "Graphs";
            AccessibleRole = AccessibleRole.Chart;
            TabStop = true;
            Gate(FocusGate.Open);
        }

        public void Gate(bool open)
        {
            SetStyle(ControlStyles.Selectable, open);
        }

        BufferedGraphicsContext overlayContext;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                cache.Dispose();
                if (overlayContext != null) overlayContext.Dispose();
            }
            base.Dispose(disposing);
        }

        Ui U { get { return app.Skin.Ui; } }

        protected override void OnInvalidated(InvalidateEventArgs e)
        {
            base.OnInvalidated(e);
            Stats.Invalidated(this, e.InvalidRect);
        }

        public PlotCache Cache { get { return cache; } }

        public double ScaleOf(int i) { return scale[i]; }

        public void CopyScalesFrom(GraphsView other) { Array.Copy(other.scale, scale, Count); }

        // Geometry in the parent's coordinates; this window covers the plot column.
        public void Configure(Rectangle[] viewStrips, Rectangle[] viewPlots)
        {
            Rectangle b = Rectangle.FromLTRB(viewPlots[0].Left, viewStrips[0].Top, viewPlots[0].Right, viewStrips[Count - 1].Bottom);
            Bounds = b;
            for (int i = 0; i < Count; i++)
            {
                strip[i] = new Rectangle(0, viewStrips[i].Top - b.Top, b.Width, viewStrips[i].Height);
                plot[i] = new Rectangle(viewPlots[i].Left - b.Left, viewPlots[i].Top - b.Top, viewPlots[i].Width, viewPlots[i].Height);
            }
            cache.Configure(new Rectangle(0, 0, b.Width, b.Height), strip, plot);
            Invalidate();
        }

        public void EnsureCache()
        {
            if (U != null) cache.Ensure(app.History, scale, U, app.ResidentAvailable, app.SpanSeconds, app.IntervalMs);
        }

        // --- scales -----------------------------------------------------------------------------

        // Returns true when any scale changed (which also means a full redraw of the plots).
        public bool UpdateScales()
        {
            History h = app.History;
            double tLeft = h.NewestTime - app.SpanSeconds;
            double[] before = (double[])scale.Clone();
            double m = Math.Max(h.MaxFrom(History.SPaged, tLeft), h.MaxFrom(History.SResident, tLeft));
            scale[StripsView.Paged] = NiceScale.Update(scale[StripsView.Paged], m, NiceScale.AboveBytes(m));
            m = h.MaxFrom(History.SNonPaged, tLeft);
            scale[StripsView.NonPaged] = NiceScale.Update(scale[StripsView.NonPaged], m, NiceScale.AboveBytes(m));
            m = Math.Max(h.MaxFrom(History.SProcStarts, tLeft), h.MaxFrom(History.STokGraph, tLeft));
            scale[StripsView.Token] = NiceScale.Update(scale[StripsView.Token], m, Math.Max(10, NiceScale.Above(m)));
            if (scale[StripsView.Token] < 10) scale[StripsView.Token] = 10;
            scale[StripsView.Memory] = app.PhysTotalBytes > 0 ? app.PhysTotalBytes : Math.Max(1, h.MaxFrom(History.SInUse, tLeft));
            double limit = h.Count > 0 ? h.Value(History.SCommitLimit, h.Count - 1) : double.NaN;
            if (double.IsNaN(limit) || limit <= 0) limit = Math.Max(1, h.MaxFrom(History.SCommit, tLeft));
            scale[StripsView.Commit] = limit;
            scale[StripsView.Cpu] = 100;
            for (int i = 0; i < Count; i++) if (before[i] != scale[i]) return true;
            return false;
        }

        // --- ticks ------------------------------------------------------------------------------

        static readonly string[] ticks60 = { "60 s", "50", "40", "30", "20", "10" };
        static readonly string[] ticks300 = { "5 min", "4", "3", "2", "1" };
        static readonly string[] ticks1800 = { "30 min", "25", "20", "15", "10", "5" };
        static readonly string[] ticks7200 = { "2 hours", "100", "80", "60", "40", "20" };

        public int TickCount(out double step)
        {
            double span = app.SpanSeconds;
            if (span <= 60) { step = 10; return 6; }
            if (span <= 300) { step = 60; return 5; }
            if (span <= 1800) { step = 300; return 6; }
            step = 1200;
            return 6;
        }

        public string[] TickLabels()
        {
            double span = app.SpanSeconds;
            if (span <= 60) return ticks60;
            if (span <= 300) return ticks300;
            if (span <= 1800) return ticks1800;
            return ticks7200;
        }

        // --- time to x ------------------------------------------------------------------------

        double Pps { get { return plot[0].Width / app.SpanSeconds; } }

        long CurrentOffset { get { return PlotCache.OffsetFor(app.History.NewestTime, Pps, plot[0].Width); } }

        double XOf(double t) { return plot[0].Left + (t * Pps - CurrentOffset); }

        double TimeAtX(int x) { return (x - plot[0].Left + CurrentOffset) / Pps; }

        // --- hover ------------------------------------------------------------------------------

        public void SetHoverFraction(double f)
        {
            hoverMode = 1;
            hoverX = plot[0].Left + (int)Math.Round(f * plot[0].Width);
            Invalidate();
        }

        public bool Hovering { get { return hoverMode != 0 && DisplayIndex() >= 0; } }

        public int DisplayIndex()
        {
            History h = app.History;
            if (h.Count == 0) return -1;
            double tLeft = TimeAtX(plot[0].Left);
            if (hoverMode == 1)
            {
                int i = h.Nearest(TimeAtX(hoverX));
                if (i >= 0 && h.Time(i) < tLeft && i + 1 < h.Count) i++;
                return i;
            }
            if (hoverMode == 2)
            {
                int i = h.LogicalOf(hoverSeq);
                if (i < 0 || h.Time(i) < tLeft) { hoverMode = 0; return h.Count - 1; }
                return i;
            }
            return h.Count - 1;
        }

        int HoverLineX(int idx)
        {
            int x = (int)Math.Floor(XOf(app.History.Time(idx)) + 0.5);
            if (x < 0) x = 0;
            if (x > Width - 1) x = Width - 1;
            return x;
        }

        Rectangle HoverBand(int x)
        {
            if (x == int.MinValue) return Rectangle.Empty;
            int reach = U.Px(170);
            return Rectangle.FromLTRB(x - reach, 0, x + reach, Height);
        }

        void InvalidateHover()
        {
            if (paintedHoverX != int.MinValue) Invalidate(HoverBand(paintedHoverX));
            int idx = hoverMode != 0 ? DisplayIndex() : -1;
            if (hoverMode != 0 && idx >= 0) Invalidate(HoverBand(HoverLineX(idx)));
            EventHandler h = HoverChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            hoverMode = 1;
            hoverX = e.X;
            int i = DisplayIndex();
            if (i != lastHoverIndex)
            {
                lastHoverIndex = i;
                InvalidateHover();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverMode == 1) ClearHover();
        }

        void ClearHover()
        {
            hoverMode = 0;
            lastHoverIndex = -1;
            InvalidateHover();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            app.Skin.KeyboardCues = false;
            if (FocusGate.MayFocus(this)) Focus();
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Escape) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            History h = app.History;
            if (h.Count > 0 && (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right))
            {
                app.Skin.KeyboardCues = true;
                int i = hoverMode == 0 ? h.Count - 1 : DisplayIndex();
                if (hoverMode != 0)
                {
                    if (e.KeyCode == Keys.Left) i--; else i++;
                }
                int oldest = h.FirstAtOrAfter(TimeAtX(plot[0].Left));
                if (i < oldest) i = oldest;
                if (i > h.Count - 1) i = h.Count - 1;
                hoverMode = 2;
                hoverSeq = h.SequenceOf(i);
                e.Handled = true;
                InvalidateHover();
                return;
            }
            if (e.KeyCode == Keys.Escape && hoverMode != 0)
            {
                e.Handled = true;
                ClearHover();
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); FocusMoved(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); FocusMoved(); }

        void FocusMoved()
        {
            if (Parent != null && U != null) Parent.Invalidate(FocusRing.Around(this, U));
        }

        // --- painting -------------------------------------------------------------------------

        // Every pixel of a paint is written exactly once (no buffer, so no flicker is possible): the
        // plain plots are copied straight from the cache around the overlays, and each overlay
        // rectangle (a time gridline column, a "moved" word, the hover hairline, the hover tip) is
        // composed with the plots under it in a small off-screen buffer and copied once. A full
        // second buffer would copy about half a million pixels twice per tick.
        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            Rectangle clip = Rectangle.Intersect(e.ClipRectangle, ClientRectangle);
            if (clip.Width <= 0 || clip.Height <= 0) return;
            System.Diagnostics.Stopwatch sw = Stats.On ? System.Diagnostics.Stopwatch.StartNew() : null;
            // Brings the cached plots up to date; a no-op when only the hover moved.
            cache.Ensure(app.History, scale, ui, app.ResidentAvailable, app.SpanSeconds, app.IntervalMs);
            if (sw != null) { Stats.EnsureMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }
            int idx = DisplayIndex();
            bool hover = hoverMode != 0 && idx >= 0;
            paintedHoverX = hover ? HoverLineX(idx) : int.MinValue;
            Rich tip = null;
            Rectangle tipBox = Rectangle.Empty;
            if (hover)
            {
                tip = Rich.Get(Fmt.Ago(app.History.NewestTime - app.History.Time(idx)), ui.Note, ui.P.Ink, ui.FigNote, ui.P.Ink);
                tipBox = TipBox(ui, tip, paintedHoverX);
            }
            List<Rectangle> parts = OverlayRects(ui, clip, hover, tipBox);

            // The plots around the overlays, straight from the cache, rectangle by rectangle. (No
            // clip regions: Windows Forms converts a Graphics clip region to device coordinates,
            // which is wrong when the window is printed into a parent's device context.)
            foreach (Rectangle r in Complement(clip, parts)) cache.Blit(g, r);
            if (sw != null) { Stats.BlitMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }

            // The overlay rectangles: plots, then everything drawn over them, composed off screen and
            // copied once each. The buffer has the window's own coordinates; only its overlay
            // rectangles are filled and copied.
            if (parts.Count > 0)
            {
                Rectangle bounds = parts[0];
                foreach (Rectangle r in parts) bounds = Rectangle.Union(bounds, r);
                // A context of our own whose buffer is kept between paints (the shared one keeps
                // only small buffers and would make a new bitmap of this size for every paint).
                if (overlayContext == null) overlayContext = new BufferedGraphicsContext();
                if (overlayContext.MaximumBuffer.Width < Width || overlayContext.MaximumBuffer.Height < Height)
                    overlayContext.MaximumBuffer = new Size(Width + 1, Height + 1);
                using (BufferedGraphics bg = overlayContext.Allocate(g, ClientRectangle))
                {
                    Graphics b = bg.Graphics;
                    foreach (Rectangle r in parts) cache.Blit(b, r);
                    DrawTimeGridlines(b, ui, bounds);
                    if (app.History.MarkerCount > 0)
                    {
                        painter.Begin(b);
                        try { DrawMarkerLabels(ui); }
                        finally { painter.End(); }
                    }
                    if (hover)
                    {
                        b.FillRectangle(ui.Ink3, paintedHoverX, 0, ui.Hair, Height);
                        DrawTipBox(b, ui, tipBox);
                        painter.Begin(b);
                        try { painter.Mixed(tip, tipBox.X + ui.Px(11) + ui.Hair, ui.Note.BaselineIn(tipBox.Y + ui.Px(9) + ui.Hair, ui.Note.LineHeight)); }
                        finally { painter.End(); }
                    }
                    IntPtr src = b.GetHdc();
                    try
                    {
                        IntPtr dst = g.GetHdc();
                        try
                        {
                            foreach (Rectangle r in parts) Native.BitBlt(dst, r.X, r.Y, r.Width, r.Height, src, r.X, r.Y, Native.SrcCopy);
                        }
                        finally
                        {
                            g.ReleaseHdc(dst);
                        }
                    }
                    finally
                    {
                        b.ReleaseHdc(src);
                    }
                }
            }
            if (sw != null) { Stats.GridMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }

            // Describe (5.17): what is drawn over the plots, once each.
            if (Record != null)
            {
                for (int k = 0; k < MarkerWords(ui).Count; k++) Record.Add("moved");
                if (hover) Record.Add(tip.Text);
            }
            if (sw != null) Stats.LabelMs += sw.Elapsed.TotalMilliseconds;
        }

        // The rectangles where something is drawn over the plots, inside clip, merged until no two
        // overlap (so each pixel belongs to at most one of them).
        List<Rectangle> OverlayRects(Ui ui, Rectangle clip, bool hover, Rectangle tipBox)
        {
            List<Rectangle> list = new List<Rectangle>();
            int hair = ui.Hair;
            double step;
            int n = TickCount(out step);
            Rectangle top = plot[0];
            for (int k = 1; k < n; k++)
            {
                int x = top.Right - (int)Math.Round(k * step / app.SpanSeconds * top.Width);
                // The whole height of the window, so the plain plots around it are a few wide bands.
                AddPart(list, new Rectangle(x, 0, hair, Height), clip);
            }
            foreach (int tx in MarkerWords(ui)) AddPart(list, MarkerWordRect(ui, tx), clip);
            if (hover)
            {
                AddPart(list, new Rectangle(paintedHoverX, 0, hair, Height), clip);
                AddPart(list, TipReach(ui, tipBox), clip);
            }
            // Merge overlapping rectangles until all are disjoint.
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int a = 0; a < list.Count && !merged; a++)
                {
                    for (int b = a + 1; b < list.Count; b++)
                    {
                        if (!list[a].IntersectsWith(list[b])) continue;
                        list[a] = Rectangle.Union(list[a], list[b]);
                        list.RemoveAt(b);
                        merged = true;
                        break;
                    }
                }
            }
            return list;
        }

        // The parts of area outside every hole (the holes do not overlap): vertical bands between the
        // holes' left and right edges, each cut where holes cross it.
        static List<Rectangle> Complement(Rectangle area, List<Rectangle> holes)
        {
            List<Rectangle> result = new List<Rectangle>();
            List<int> xs = new List<int>();
            xs.Add(area.Left);
            xs.Add(area.Right);
            foreach (Rectangle h in holes)
            {
                xs.Add(Math.Max(area.Left, Math.Min(area.Right, h.Left)));
                xs.Add(Math.Max(area.Left, Math.Min(area.Right, h.Right)));
            }
            xs.Sort();
            List<int[]> spans = new List<int[]>();
            for (int k = 0; k + 1 < xs.Count; k++)
            {
                int x0 = xs[k], x1 = xs[k + 1];
                if (x1 <= x0) continue;
                spans.Clear();
                foreach (Rectangle h in holes)
                    if (h.Left <= x0 && h.Right >= x1) spans.Add(new int[] { h.Top, h.Bottom });
                spans.Sort(delegate(int[] p, int[] q) { return p[0].CompareTo(q[0]); });
                int y = area.Top;
                foreach (int[] sp in spans)
                {
                    if (sp[0] > y) result.Add(Rectangle.FromLTRB(x0, y, x1, Math.Min(sp[0], area.Bottom)));
                    y = Math.Max(y, sp[1]);
                }
                if (y < area.Bottom) result.Add(Rectangle.FromLTRB(x0, y, x1, area.Bottom));
            }
            return result;
        }

        static void AddPart(List<Rectangle> list, Rectangle r, Rectangle clip)
        {
            r.Intersect(clip);
            if (r.Width > 0 && r.Height > 0) list.Add(r);
        }

        // The tip with its soft shadow and anti-aliased edges.
        Rectangle TipReach(Ui ui, Rectangle tipBox)
        {
            return Rectangle.FromLTRB(tipBox.Left - 5, tipBox.Top - 1, tipBox.Right + 5, tipBox.Bottom + ui.Px(2) + 5);
        }

        // The left edges of the "moved" words to draw. Markers close together would print their
        // words over each other, so a marker's word is drawn only if it keeps clear of the word of
        // every newer marker; the newest marker always keeps its word, and every line is drawn
        // (the lines are in the plot cache). Painting, the overlay rectangles and Describe all use
        // this one list.
        public List<int> MarkerWords(Ui ui)
        {
            List<int> words = new List<int>();
            History h = app.History;
            if (h.MarkerCount == 0 || !cache.Valid) return words;
            Rectangle p = plot[StripsView.Paged];
            int tw = ui.MovedWidth, gap = ui.Px(4);
            for (int m = h.MarkerCount - 1; m >= 0; m--)
            {
                int x = cache.MarkerX(h.Markers[m]);
                if (x < 0 || x >= Width) continue;
                int tx = x + ui.Px(4);
                if (tx + tw > p.Right - ui.Px(2)) tx = x - ui.Px(4) - tw;
                bool clear = true;
                foreach (int other in words)
                {
                    if (tx < other + tw + gap && other < tx + tw + gap)
                    {
                        clear = false;
                        break;
                    }
                }
                if (clear) words.Add(tx);
            }
            return words;
        }

        // Where a marker's word is drawn (with a pixel of margin for anti-aliasing).
        Rectangle MarkerWordRect(Ui ui, int tx)
        {
            Rectangle p = plot[StripsView.Paged];
            return new Rectangle(tx - 1, p.Top - 1, ui.MovedWidth + 3, ui.Axis11.Ascent + ui.Axis11.Descent + 2);
        }

        Rectangle TipBox(Ui ui, Rich tip, int x)
        {
            int w = tip.Width() + 2 * ui.Px(11) + 2 * ui.Hair;
            int h = ui.Note.LineHeight + 2 * ui.Px(9) + 2 * ui.Hair;
            int bx = x + ui.Px(8);
            if (bx + w > Width - ui.Px(2)) bx = x - ui.Px(8) - w;
            return new Rectangle(bx, plot[0].Top + ui.Px(2), w, h);
        }

        // The tracker's tip: surface, 1 px rule-strong border, corner radius 6, a soft shadow.
        public static void DrawTipBox(Graphics g, Ui ui, Rectangle r)
        {
            float rad = ui.Px(6);
            for (int k = 3; k >= 1; k--)
            {
                RectangleF s = new RectangleF(r.X - k, r.Y + ui.Px(2) + k, r.Width + 2 * k, r.Height + k);
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(ui.P.Dark ? 30 : 12, 16, 35, 63))) Ui.FillRound(g, sb, s, rad + k);
            }
            Ui.FillRound(g, ui.Surface, r, rad);
            ui.StrokeRound(g, ui.P.RuleStrong, r, rad, ui.Hair);
        }

        // Vertical time gridlines stay put while the data scrolls, so they are drawn over the
        // cached plots each paint, with a translucent brush that gives exactly the rule colour on
        // the plain surface and only a faint tint where it crosses a line.
        void DrawTimeGridlines(Graphics g, Ui ui, Rectangle clip)
        {
            int hair = ui.Hair;
            double step;
            int n = TickCount(out step);
            for (int i = 0; i < Count; i++)
            {
                Rectangle p = plot[i];
                if (!p.IntersectsWith(clip)) continue;
                for (int k = 1; k < n; k++)
                {
                    int x = p.Right - (int)Math.Round(k * step / app.SpanSeconds * p.Width);
                    g.FillRectangle(ui.GridOverlay, x, p.Top, hair, p.Height);
                }
            }
        }

        public int TickX(int k, double step)
        {
            Rectangle p = plot[0];
            return Left + p.Right - (int)Math.Round(k * step / app.SpanSeconds * p.Width);
        }

        // The marker line is in the cache; its word is drawn on top so the text stays crisp.
        void DrawMarkerLabels(Ui ui)
        {
            Rectangle p = plot[StripsView.Paged];
            foreach (int tx in MarkerWords(ui)) painter.Run("moved", 0, 5, ui.Axis11, tx, p.Top + ui.Axis11.Ascent, ui.P.Ink3);
        }

        public string LayoutSignature()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder("graphs ").Append(Bounds);
            for (int i = 0; i < Count; i++) sb.Append(strip[i]).Append(plot[i]);
            sb.Append(" cache ").Append(cache.Area);
            return sb.ToString();
        }
    }
}
