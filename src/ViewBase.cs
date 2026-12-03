// What the four views share: the surface, the status line in the bottom padding (spec 5.11),
// keyboard focus rings around child controls, the record of painted strings for Describe (5.17)
// and the layout signature for the self-test.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace PoolWatch
{
    internal abstract class ViewBase : Control
    {
        protected readonly AppState app;
        protected readonly Painter painter = new Painter();
        public readonly string Key;
        public List<string> Record;      // set while a Describe paint runs

        protected ViewBase(AppState app, string key, string name)
        {
            this.app = app;
            Key = key;
            Text = name;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }

        protected Ui U { get { return app.Skin.Ui; } }

        // The view MainForm shows (only it is laid out and kept in step; the others catch up when
        // they are shown). True by default for views made without a window (the self-test).
        public bool IsCurrent = true;
        protected bool stale;

        // The update region of the paint in progress. Windows Forms hands OnPaint only its
        // bounding rectangle, and a tick that changes a gutter on the left and the bill pane on the
        // right would then repaint everything between; parts outside the region are skipped.
        Region dirty;
        Rectangle[] dirtyRects;
        const int WmPaint = 0x000F;

        // The region as rectangles, so each test is a few comparisons.
        void SetDirty(Region r)
        {
            dirty = r;
            dirtyRects = null;
            if (r == null) return;
            using (System.Drawing.Drawing2D.Matrix m = new System.Drawing.Drawing2D.Matrix())
            {
                RectangleF[] scans = r.GetRegionScans(m);
                dirtyRects = new Rectangle[scans.Length];
                for (int k = 0; k < scans.Length; k++) dirtyRects[k] = Rectangle.Round(scans[k]);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg != WmPaint)
            {
                base.WndProc(ref m);
                return;
            }
            IntPtr rgn = Native.CreateRectRgn(0, 0, 0, 0);
            try
            {
                if (Native.GetUpdateRgn(Handle, rgn, false) == 3) SetDirty(Region.FromHrgn(rgn));   // COMPLEXREGION
            }
            finally
            {
                Native.DeleteObject(rgn);
            }
            try
            {
                base.WndProc(ref m);
            }
            finally
            {
                if (dirty != null) dirty.Dispose();
                SetDirty(null);
            }
        }

        // For the timing harness: the region a paint is for.
        public Region PendingRegion
        {
            set { SetDirty(value); }
        }

        protected bool Dirty(Rectangle clip, Rectangle r)
        {
            if (!clip.IntersectsWith(r)) return false;
            if (dirtyRects == null) return true;
            foreach (Rectangle d in dirtyRects) if (d.IntersectsWith(r)) return true;
            return false;
        }

        protected override void OnInvalidated(InvalidateEventArgs e)
        {
            base.OnInvalidated(e);
            Stats.Invalidated(this, e.InvalidRect);
        }

        protected int Px(double v) { return U.Px(v); }

        // Lays everything out from the size alone; must reset every field it sets.
        public abstract void Arrange();

        // Called after each sample tick while this view is showing.
        public virtual void OnTick() { }

        // Called when settings, the run log, the task state or the workaround change.
        public virtual void SyncState() { }

        // --- status line ------------------------------------------------------------------------

        protected virtual int StatusLeft { get { return Px(24); } }
        protected virtual int StatusRight { get { return Width - Px(24); } }

        public Rectangle StatusRect
        {
            get
            {
                if (U == null) return Rectangle.Empty;
                int h = Px(24);
                return Rectangle.FromLTRB(StatusLeft - 2, Height - h, StatusRight + 2, Height);
            }
        }

        // Room for a message after the time (and after the glyph of a success or an error), for the
        // fit checks of the self-test.
        public int StatusRoom(bool glyph)
        {
            Ui ui = U;
            return StatusRight - StatusLeft - ui.Fig12.Width("88:88") - Px(8) - (glyph ? Px(12) + Px(6) : 0);
        }

        public void InvalidateStatus()
        {
            Invalidate(StatusRect);
        }

        // The status line: the time as a figure, 8 px on, a glyph for success or error, the message.
        protected void PaintStatusShapes(Graphics g)
        {
            Ui ui = U;
            if (string.IsNullOrEmpty(app.Status) || app.StatusKind == StatusKind.Plain) return;
            int baseline = Height - Px(9);
            int x = StatusLeft + ui.Fig12.Width(StatusClock) + Px(8);
            float d = Px(12);
            float cy = baseline - ui.Note.Ascent * 0.36f;
            ui.StatusGlyph(g, app.StatusKind == StatusKind.Success ? 0 : 2, x, cy, d);
        }

        string StatusClock
        {
            get { return app.StatusTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture); }
        }

        protected void PaintStatusText(Painter p)
        {
            Ui ui = U;
            if (string.IsNullOrEmpty(app.Status)) return;
            int baseline = Height - Px(9);
            int x = StatusLeft;
            x += p.Text(StatusClock, ui.Fig12, x, baseline, ui.P.Ink3) + Px(8);
            if (app.StatusKind != StatusKind.Plain) x += Px(12) + Px(6);
            Color c = app.StatusKind == StatusKind.Error ? ui.P.BadText : ui.P.Ink2;
            string s = Painter.Fit(app.Status, ui.Note, StatusRight - x);
            p.Text(s, ui.Note, x, baseline, c);
        }

        // --- painting -------------------------------------------------------------------------

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            System.Diagnostics.Stopwatch sw = Stats.On ? System.Diagnostics.Stopwatch.StartNew() : null;
            if (dirty != null) g.SetClip(dirty, System.Drawing.Drawing2D.CombineMode.Intersect);
            g.Clear(ui.P.Surface);
            if (sw != null) { Stats.ClearMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }
            PaintShapes(g, e.ClipRectangle);
            bool status = Dirty(e.ClipRectangle, StatusRect);
            if (status) PaintStatusShapes(g);
            if (sw != null) { Stats.ShapeMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }
            painter.Record = Record;
            painter.Begin(g);
            try
            {
                PaintText(painter, e.ClipRectangle);
                if (status || Record != null) PaintStatusText(painter);
            }
            finally
            {
                painter.End();
                painter.Record = null;
            }
            if (sw != null) { Stats.TextMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }
            PaintOver(g, e.ClipRectangle);
            FocusRing.PaintChildren(g, ui, this, app.Skin);
            if (sw != null) Stats.OverMs += sw.Elapsed.TotalMilliseconds;
        }

        // Paints the whole view into g without a window (the self-test records what it paints).
        public void RenderInto(Graphics g)
        {
            OnPaint(new PaintEventArgs(g, new Rectangle(0, 0, Width, Height)));
        }

        protected abstract void PaintShapes(Graphics g, Rectangle clip);
        protected abstract void PaintText(Painter p, Rectangle clip);
        protected virtual void PaintOver(Graphics g, Rectangle clip) { }

        // --- self-test --------------------------------------------------------------------------

        // What does not fit at this size (empty when everything fits); for the self-test.
        public abstract string Overflow();

        protected int StatusTop { get { return Height - Px(24); } }

        public virtual string LayoutSignature()
        {
            StringBuilder sb = new StringBuilder(Key).Append(' ').Append(Size);
            AppendControls(sb, this);
            return sb.ToString();
        }

        protected static void AppendControls(StringBuilder sb, Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                sb.Append(' ').Append(c.Text).Append(c.Visible ? "+" : "-").Append(c.Bounds);
                if (c is SegmentGroup || c is Field) AppendControls(sb, c);
            }
        }

        // Helpers for rows of the tracker's setting lists (Schedule and Settings views).
        // A hidden control keeps no position from an earlier size, so the layout stays a function
        // of the size alone.
        protected static void Place(Control c, Rectangle r, bool visible)
        {
            c.Visible = visible;
            c.Bounds = visible ? r : Rectangle.Empty;
        }
    }
}
