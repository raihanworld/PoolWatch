// The plot areas of all six strips, kept in an off-screen bitmap and updated incrementally
// (spec 10). Sample positions come from absolute time, X(t) = t * pixelsPerSecond, and the cache
// shows X - offset with an integer offset, so a new sample shifts the image left by whole pixels
// and only a strip at the right is redrawn. Full and incremental drawing share RenderRange, so the
// two can only differ where GDI+ itself is not deterministic, which the self-test checks.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PoolWatch
{
    internal sealed unsafe class PlotCache : IDisposable
    {
        public const int StripCount = 6;

        // y values are rounded to 1/16 px so that a nearly flat series becomes exactly flat runs,
        // whose interior points can be dropped without changing a single pixel.
        const double YQuantum = 16.0;

        IntPtr dc, dib, oldObject;
        byte* bits;
        Bitmap bitmap;
        Graphics g;
        int width, height;

        Rectangle area;                                   // in view coordinates
        readonly Rectangle[] strips = new Rectangle[StripCount];  // in cache coordinates
        readonly Rectangle[] plots = new Rectangle[StripCount];

        // What the image currently shows.
        bool valid;
        long offset;
        double pps;
        Ui ui;
        int intervalMs;
        bool resident;
        readonly double[] scales = new double[StripCount];
        double lastNewest;
        long lastSequence;
        int lastMarkers;

        PointF[] pts = new PointF[256], part = new PointF[256];
        int[] starts = new int[8];

        public int FullRenders, IncrementalRenders;      // for the self-test and timing harness

        public Rectangle Area { get { return area; } }
        public long Offset { get { return offset; } }
        public bool Valid { get { return valid; } }

        public static long OffsetFor(double newestTime, double pixelsPerSecond, int plotWidth)
        {
            // The newest sample lies within the last pixel column: X - offset in [w - 1, w).
            return (long)Math.Floor(newestTime * pixelsPerSecond) - (plotWidth - 1);
        }

        // Geometry in view coordinates. A change of size reallocates; any call invalidates.
        public void Configure(Rectangle cacheArea, Rectangle[] viewStrips, Rectangle[] viewPlots)
        {
            if (cacheArea.Width < 1 || cacheArea.Height < 1)
            {
                Free();
                area = cacheArea;
                valid = false;
                return;
            }
            if (cacheArea.Width != width || cacheArea.Height != height || dc == IntPtr.Zero) Allocate(cacheArea.Width, cacheArea.Height);
            area = cacheArea;
            for (int i = 0; i < StripCount; i++)
            {
                strips[i] = new Rectangle(viewStrips[i].X - area.X, viewStrips[i].Y - area.Y, viewStrips[i].Width, viewStrips[i].Height);
                plots[i] = new Rectangle(viewPlots[i].X - area.X, viewPlots[i].Y - area.Y, viewPlots[i].Width, viewPlots[i].Height);
            }
            if (pts.Length < width + 16) pts = new PointF[width + 16];
            valid = false;
        }

        public void Invalidate()
        {
            valid = false;
        }

        void Allocate(int w, int h)
        {
            Free();
            IntPtr info = Marshal.AllocHGlobal(44);
            try
            {
                for (int i = 0; i < 44; i += 4) Marshal.WriteInt32(info, i, 0);
                Marshal.WriteInt32(info, 0, 40);      // biSize
                Marshal.WriteInt32(info, 4, w);       // biWidth
                Marshal.WriteInt32(info, 8, -h);      // biHeight: negative = top-down rows
                Marshal.WriteInt16(info, 12, 1);      // biPlanes
                Marshal.WriteInt16(info, 14, 32);     // biBitCount
                dc = Native.CreateCompatibleDC(IntPtr.Zero);
                IntPtr p;
                dib = Native.CreateDIBSection(dc, info, 0, out p, IntPtr.Zero, 0);
                if (dc == IntPtr.Zero || dib == IntPtr.Zero || p == IntPtr.Zero)
                {
                    Free();
                    throw new OutOfMemoryException("Could not create the plot bitmap.");
                }
                oldObject = Native.SelectObject(dc, dib);
                bits = (byte*)p.ToPointer();
                width = w;
                height = h;
                bitmap = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, p);
                g = Graphics.FromImage(bitmap);
                g.PixelOffsetMode = PixelOffsetMode.Default;
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }

        void Free()
        {
            if (g != null) { g.Dispose(); g = null; }
            if (bitmap != null) { bitmap.Dispose(); bitmap = null; }
            if (dc != IntPtr.Zero)
            {
                if (oldObject != IntPtr.Zero) Native.SelectObject(dc, oldObject);
                Native.DeleteDC(dc);
                dc = IntPtr.Zero;
                oldObject = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { Native.DeleteObject(dib); dib = IntPtr.Zero; }
            bits = null;
            width = height = 0;
            valid = false;
        }

        public void Dispose()
        {
            Free();
        }

        // --- bringing the image up to date ----------------------------------------------------------

        public void Ensure(History h, double[] scale, Ui u, bool residentAvailable, double spanSeconds, int updateMs)
        {
            if (dc == IntPtr.Zero || u == null) return;
            double newPps = width / spanSeconds;
            bool same = valid && u == ui && newPps == pps && updateMs == intervalMs && residentAvailable == resident;
            for (int i = 0; same && i < StripCount; i++) same = scales[i] == scale[i];
            double newest = h.Count > 0 ? h.NewestTime : 0;
            long sequence = h.Count > 0 ? h.SequenceOf(h.Count - 1) : -1;
            if (same && sequence == lastSequence && h.MarkerCount == lastMarkers) return;

            long newOffset = OffsetFor(newest, newPps, width);
            int previous = h.LogicalOf(lastSequence);
            bool incremental = same && h.Count > 0 && previous >= 0 && newOffset >= offset && newOffset - offset < width &&
                               newest - lastNewest <= 3 * (updateMs / 1000.0) + 1.0 && MarkersOnlyAtEnd(h);
            ui = u;
            pps = newPps;
            intervalMs = updateMs;
            resident = residentAvailable;
            for (int i = 0; i < StripCount; i++) scales[i] = scale[i];
            Native.GdiFlush();
            if (incremental)
            {
                int dx = (int)(newOffset - offset);
                // Everything to the right of the sample before the last drawn one may change: its
                // end cap becomes a join, a bucket column may gain a sample, and a flat-run point
                // may now be dropped. Pens reach half their width (plus anti-aliasing) beyond that.
                double before = previous > 0 ? h.Time(previous - 1) : h.Time(previous);
                double fromX = Math.Min(before * pps, lastNewest * pps - 2) - newOffset;
                int x0 = (int)Math.Floor(fromX) - PenReach() - 2;
                Scroll(dx);
                offset = newOffset;
                RenderRange(h, Math.Max(0, x0), width);
                IncrementalRenders++;
            }
            else
            {
                offset = newOffset;
                RenderRange(h, 0, width);
                FullRenders++;
            }
            valid = true;
            lastNewest = newest;
            lastSequence = sequence;
            lastMarkers = h.MarkerCount;
        }

        // Markers are added at the newest sample's time; one added further back needs a full redraw.
        bool MarkersOnlyAtEnd(History h)
        {
            for (int m = lastMarkers; m < h.MarkerCount; m++)
            {
                if (h.Markers[m] < lastNewest) return false;
            }
            return h.MarkerCount >= lastMarkers;
        }

        int PenReach()
        {
            return (int)Math.Ceiling(Math.Max(ui.Line1.Width, ui.Line2.Width) / 2) + 1;
        }

        void Scroll(int dx)
        {
            if (dx <= 0) return;
            int stride = width * 4;
            long keep = (long)(width - dx) * 4;
            for (int y = 0; y < height; y++)
            {
                byte* row = bits + (long)y * stride;
                Buffer.MemoryCopy(row + dx * 4, row, stride, keep);
            }
        }

        // Copies the part of the cache inside clip (view coordinates) to the target.
        public void Blit(Graphics target, Rectangle clip)
        {
            if (dc == IntPtr.Zero || !valid) return;
            Rectangle r = Rectangle.Intersect(area, clip);
            if (r.Width <= 0 || r.Height <= 0) return;
            IntPtr hdc = target.GetHdc();
            try
            {
                Native.BitBlt(hdc, r.X, r.Y, r.Width, r.Height, dc, r.X - area.X, r.Y - area.Y, Native.SrcCopy);
            }
            finally
            {
                target.ReleaseHdc(hdc);
            }
        }

        // Pixel at cache coordinates (BGRA), for the self-test.
        public int PixelAt(int x, int y)
        {
            return *(int*)(bits + ((long)y * width + x) * 4);
        }


        public int Width { get { return width; } }
        public int Height { get { return height; } }

        public double XOf(double t)
        {
            return t * pps - offset;
        }

        // --- drawing --------------------------------------------------------------------------------

        // Clears columns [x0, x1) and draws everything that crosses them, clipped to them.
        void RenderRange(History h, int x0, int x1)
        {
            if (x0 >= x1) return;
            Rectangle band = new Rectangle(x0, 0, x1 - x0, height);
            g.SetClip(band);
            g.SmoothingMode = SmoothingMode.None;
            // Version 2 design: one surface, no plot background; gridlines in the rule colour at the
            // top of the scale and at half scale; the baseline (rule-strong) is the strip's bottom edge.
            g.FillRectangle(ui.Surface, band);
            int hair = ui.Hair;
            for (int i = 0; i < StripCount; i++)
            {
                Rectangle p = plots[i];
                int yHalf = p.Bottom - (int)Math.Round(p.Height * 0.5);
                g.FillRectangle(ui.Grid, x0, p.Top, x1 - x0, hair);
                g.FillRectangle(ui.Grid, x0, yHalf, x1 - x0, hair);
                g.FillRectangle(ui.Axis, x0, p.Bottom, x1 - x0, hair);
            }
            if (h.Count > 0)
            {
                for (int i = 0; i < StripCount; i++)
                {
                    Rectangle s = strips[i], p = plots[i];
                    Rectangle clip = Rectangle.Intersect(band, Rectangle.FromLTRB(0, s.Top + 1, width, p.Bottom + 1));
                    if (clip.Width <= 0 || clip.Height <= 0) continue;
                    g.SetClip(clip);
                    double sc = scales[i] > 0 ? scales[i] : 1;
                    double k = p.Height / sc;
                    float yBase = p.Bottom;
                    switch (i)
                    {
                        case StripsView.Paged:
                            if (resident) Series(h, History.SResident, x0, yBase, k, ui.Area1, ui.AreaTop1, false);
                            Series(h, History.SPaged, x0, yBase, k, null, ui.Line1, false);
                            break;
                        case StripsView.NonPaged:
                            Series(h, History.SNonPaged, x0, yBase, k, ui.Wash1, ui.Line1, false);
                            break;
                        case StripsView.Token:
                            Series(h, History.STokGraph, x0, yBase, k, ui.Wash2, null, true);
                            Series(h, History.SProcStarts, x0, yBase, k, null, ui.Line1, false);
                            Series(h, History.STokGraph, x0, yBase, k, null, ui.Line2, true);
                            break;
                        case StripsView.Memory:
                            Series(h, History.SInUse, x0, yBase, k, ui.Wash1, ui.Line1, false);
                            break;
                        case StripsView.Commit:
                            Series(h, History.SCommit, x0, yBase, k, ui.Wash1, ui.Line1, false);
                            break;
                        case StripsView.Cpu:
                            Series(h, History.SCpuKernel, x0, yBase, k, ui.Area1, ui.AreaTop1, false);
                            Series(h, History.SCpu, x0, yBase, k, null, ui.Line1, false);
                            break;
                    }
                }
                // Trim markers scroll with the data, so they live in the cache.
                g.SetClip(band);
                g.SmoothingMode = SmoothingMode.None;
                Rectangle ps = plots[StripsView.Paged];
                for (int m = 0; m < h.MarkerCount; m++)
                {
                    int x = MarkerX(h.Markers[m]);
                    if (x + hair > x0 && x < x1) g.FillRectangle(ui.Axis, x, ps.Top, hair, ps.Bottom - ps.Top);
                }
            }
            g.SmoothingMode = SmoothingMode.None;
            g.ResetClip();
        }

        public int MarkerX(double t)
        {
            return (int)Math.Floor(t * pps - offset + 0.5);
        }

        // GDI+ widens lines in world coordinates using float arithmetic, whose rounding depends on
        // the size of the numbers: a point drawn near the right edge at x = 960 and drawn again by a
        // full redraw at x = 500 could get edges that differ in the last bit, which now and then
        // flips an anti-aliasing sub-sample. Drawing every point at x + XBias with a translation
        // back keeps all x in one float range (8192 to 16384), where a whole-pixel shift is exact.
        const float XBias = 9216f;

        void Series(History h, int series, int x0, float yBase, double k, Brush fill, Pen pen, bool clampZero)
        {
            int paths;
            int n = BuildPoints(h, series, x0, yBase, k, clampZero, out paths);
            if (n < 1) return;
            for (int i = 0; i < n; i++) pts[i].X += XBias;   // exact: x is a multiple of 1/256
            g.TranslateTransform(-XBias, 0);
            for (int p = 0; p < paths; p++)
            {
                int a = starts[p], len = (p + 1 < paths ? starts[p + 1] : n) - a;
                if (len < 2) continue;
                PointF[] path = pts;
                if (paths > 1)
                {
                    if (part.Length < len + 2) part = new PointF[pts.Length];
                    Array.Copy(pts, a, part, 0, len);
                    path = part;
                }
                if (fill != null)
                {
                    path[len] = new PointF(path[len - 1].X, yBase);
                    path[len + 1] = new PointF(path[0].X, yBase);
                    // Aliased: the only visible edge of a fill is its top, which the anti-aliased
                    // line drawn over it covers.
                    g.SmoothingMode = SmoothingMode.None;
                    GdiPlus.FillPolygon(g, fill, path, len + 2);
                }
                if (pen != null)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    GdiPlus.DrawLines(g, pen, path, len);
                }
            }
            g.ResetTransform();
        }

        // Builds the points of one series that can affect columns from x0 rightwards, starting
        // far enough left that the first point's end cap lies outside them.
        int BuildPoints(History h, int series, int x0, float yBase, double k, bool clampZero, out int paths)
        {
            double startX = x0 - PenReach() - 3;
            bool bucket = intervalMs / 1000.0 * pps < 1.0;
            return Build(h, series, pps, offset, startX, bucket, yBase, k, clampZero, ref pts, ref starts, out paths);
        }

        // GDI+ draws the first segment of a path very slightly differently from the same segment
        // in the middle of a path, enough to change edge pixels. So a path always starts this many
        // kept points before startX: every segment that reaches the columns being drawn then has
        // the same neighbours as in a full redraw, and GDI+ produces identical pixels.
        const int LeadPoints = 4;

        // Gaps (5.7): a path ends at a value that could not be read, and where no sample arrived for
        // this long: four times the slowest update speed. (A fixed time, not a multiple of the
        // current speed: the history may hold samples taken at every speed.)
        public const double GapSeconds = 20;

        // Point building, shared with the self-test. With samples closer than a pixel apart each
        // pixel column gets one point at the largest value in it; otherwise every sample is placed
        // at its exact time. Interior points of exactly flat runs (after rounding y) are dropped: the
        // decision depends only on a point and its neighbours, so it is the same however far left
        // the drawing starts. The result starts LeadPoints kept points before startX (or at the
        // oldest sample). starts holds the index of the first point of each path; whether a path
        // ends depends only on the samples on both sides of the gap, so that too is the same
        // however far left the drawing starts.
        public static int Build(History h, int series, double pps, long offset, double startX, bool bucket,
                                float yBase, double k, bool clampZero, ref PointF[] pts, ref int[] starts, out int paths)
        {
            paths = 0;
            int n = h.Count;
            if (n == 0) return 0;
            long edgeColumn = (long)Math.Floor(startX + offset);
            int edge = bucket ? FirstInColumn(h, pps, edgeColumn) : FirstAtOrRightOf(h, pps, offset, startX);
            int back = 16;
            while (true)
            {
                int s = bucket ? FirstInColumn(h, pps, edgeColumn - back) : Math.Max(0, edge - back);
                int count = BuildFrom(h, series, pps, offset, s, bucket, yBase, k, clampZero, ref pts, ref starts, out paths);
                int before = 0;
                while (before < count && pts[before].X < startX) before++;
                // The first point of a build is kept unconditionally, so it must not be one of the
                // points that stay (unless the build starts at the oldest sample, as a full redraw
                // then does too).
                if (before > LeadPoints || s == 0)
                {
                    int cut = Math.Max(0, before - LeadPoints);
                    if (cut > 0)
                    {
                        Array.Copy(pts, cut, pts, 0, count - cut);
                        count -= cut;
                        int kept = 0;
                        for (int p = 0; p < paths; p++)
                        {
                            if (starts[p] <= cut) { starts[0] = 0; kept = 1; }
                            else starts[kept++] = starts[p] - cut;
                        }
                        paths = kept;
                    }
                    return count;
                }
                back *= 4;
            }
        }

        static int BuildFrom(History h, int series, double pps, long offset, int s, bool bucket,
                             float yBase, double k, bool clampZero, ref PointF[] pts, ref int[] starts, out int paths)
        {
            int n = h.Count;
            int count = 0;
            paths = 0;
            if (pts.Length < n - s + 4) pts = new PointF[n - s + 16];
            bool missing = false;    // a value could not be read since the last one that could
            double last = 0;         // time of the last value
            if (!bucket)
            {
                for (int i = s; i < n; i++)
                {
                    double v = h.Value(series, i);
                    if (double.IsNaN(v)) { missing = true; continue; }
                    if (clampZero && v < 0) v = 0;
                    double t = h.Time(i);
                    if (paths == 0 || missing || t - last > GapSeconds) StartPath(ref starts, ref paths, count);
                    missing = false;
                    last = t;
                    Append(pts, ref count, starts[paths - 1], QuantizeX(t * pps - offset), Quantize(yBase - v * k));
                }
                return count;
            }
            long cur = long.MinValue;
            double max = 0;
            bool have = false, starting = false;
            for (int i = s; i < n; i++)
            {
                double v = h.Value(series, i);
                if (double.IsNaN(v)) { missing = true; continue; }
                if (clampZero && v < 0) v = 0;
                double t = h.Time(i);
                long col = (long)Math.Floor(t * pps);
                if (!have || col != cur)
                {
                    if (have)
                    {
                        if (starting) StartPath(ref starts, ref paths, count);
                        Append(pts, ref count, starts[paths - 1], (float)(cur + 0.5 - offset), Quantize(yBase - max * k));
                    }
                    // A missing value ends the path only when it left a whole column empty.
                    starting = !have || t - last > GapSeconds || (missing && col - cur > 1);
                    cur = col;
                    max = v;
                    have = true;
                }
                else if (v > max)
                {
                    max = v;
                }
                missing = false;
                last = t;
            }
            if (have)
            {
                if (starting) StartPath(ref starts, ref paths, count);
                Append(pts, ref count, starts[paths - 1], (float)(cur + 0.5 - offset), Quantize(yBase - max * k));
            }
            return count;
        }

        static void StartPath(ref int[] starts, ref int paths, int at)
        {
            if (paths == starts.Length) Array.Resize(ref starts, paths * 2);
            starts[paths++] = at;
        }

        // y on a 1/16 px grid offset by 1/32: flat stretches become exactly flat, and with the pen
        // half-widths used (multiples of 1/16 px at the usual scales) horizontal line edges then
        // never sit exactly on one of GDI+'s quarter-pixel sub-scanlines, where the last bit of
        // floating-point rounding would decide a whole row of coverage.
        static float Quantize(double y)
        {
            return (float)((Math.Floor(y * YQuantum) + 0.5) / YQuantum);
        }

        // x is computed in double as X - offset and rounded to 1/256 px before it becomes a float.
        // Every such value is exact in a float, so a point gets the same position whether it is
        // drawn near the right edge and later scrolled by whole pixels, or drawn in place by a full
        // redraw. (A plain float cast rounds differently on either side of 512 or 1024 px, which was
        // enough to flip anti-aliasing sub-samples on steep edges.)
        static float QuantizeX(double x)
        {
            return (float)(Math.Floor(x * 256 + 0.5) / 256);
        }

        // Adds a point to the path that begins at index first; if the previous point now sits between
        // two points of that path at exactly its height, it is dropped (replaced by the new one).
        static void Append(PointF[] pts, ref int count, int first, float x, float y)
        {
            if (count - first >= 2 && pts[count - 1].Y == y && pts[count - 2].Y == y)
            {
                pts[count - 1] = new PointF(x, y);
                return;
            }
            pts[count++] = new PointF(x, y);
        }

        // First sample whose cache x is at or right of x.
        static int FirstAtOrRightOf(History h, double pps, long offset, double x)
        {
            int lo = 0, hi = h.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (h.Time(mid) * pps - offset < x) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        // First sample whose absolute pixel column is at or after col.
        static int FirstInColumn(History h, double pps, long col)
        {
            int lo = 0, hi = h.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if ((long)Math.Floor(h.Time(mid) * pps) < col) lo = mid + 1; else hi = mid;
            }
            return lo;
        }
    }
}
