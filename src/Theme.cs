// Colours, type and the text painter for one theme at one scale (spec 5.2, 5.3). Everything that
// paints shares a single Ui instance; a theme or DPI change builds a new one and disposes the old.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PoolWatch
{
    // The tracker's roles in PoolWatch's own green palette (spec 5.2: the owner kept it).
    internal sealed class Palette
    {
        public readonly bool Dark;
        public readonly Color Plane, Surface, Wash, Ink, Ink2, Ink3, Rule, RuleStrong, Accent, AccentWash,
                              Good, Warn, Bad, BadText, MeterTrack, MeterFill, Brand, BrandInk, S1, S2;

        Palette(bool dark)
        {
            Dark = dark;
            if (dark)
            {
                Plane = Rgb(0x0f1b22); Surface = Rgb(0x15232b); Wash = Rgb(0x1a2a33);
                Ink = Rgb(0xe9f0f2); Ink2 = Rgb(0xb5c3c9); Ink3 = Rgb(0x8a9ca5);
                Rule = Rgb(0x22343d); RuleStrong = Rgb(0x3d525c);
                Accent = Rgb(0x2fd3b0); AccentWash = Rgb(0x12362f);
                BadText = Rgb(0xee6b6a);
                MeterTrack = Rgb(0x134238); MeterFill = Rgb(0x4fd6b9);
                Brand = Rgb(0x00a888); BrandInk = Rgb(0x06201b);
                S1 = Rgb(0x00a888); S2 = Rgb(0xe76624);
            }
            else
            {
                Plane = Rgb(0xedf2f3); Surface = Rgb(0xffffff); Wash = Rgb(0xf4f7f8);
                Ink = Rgb(0x13212a); Ink2 = Rgb(0x47575f); Ink3 = Rgb(0x5f6f77);
                Rule = Rgb(0xe4eaec); RuleStrong = Rgb(0xb7c3c8);
                Accent = Rgb(0x007a62); AccentWash = Rgb(0xdff5ef);
                BadText = Rgb(0xc12f30);
                MeterTrack = Rgb(0xcdeee6); MeterFill = Rgb(0x00997c);
                Brand = Rgb(0x00896f); BrandInk = Rgb(0xffffff);
                S1 = Rgb(0x00b894); S2 = Rgb(0xf47230);
            }
            // The status colours are the same in both themes.
            Good = Rgb(0x0aac23);
            Warn = Rgb(0xfbb315);
            Bad = Rgb(0xdc3c3d);
        }

        public static readonly Palette DarkPalette = new Palette(true);
        public static readonly Palette LightPalette = new Palette(false);

        static Color Rgb(int v)
        {
            return Color.FromArgb(255, (v >> 16) & 0xFF, (v >> 8) & 0xFF, v & 0xFF);
        }

        public static bool SystemUsesDarkApps()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    if (v is int) return (int)v == 0;
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        // A colour at a fraction of its strength over a background (no alpha in GDI text).
        public static Color Mix(Color fg, Color bg, double f)
        {
            return Color.FromArgb(255, (int)Math.Round(bg.R + (fg.R - bg.R) * f), (int)Math.Round(bg.G + (fg.G - bg.G) * f),
                                  (int)Math.Round(bg.B + (fg.B - bg.B) * f));
        }
    }

    // One font at one size. Figure faces lay out every digit in a cell as wide as the widest digit
    // (spec 5.3: Bahnschrift's digits are proportional and GDI cannot switch on its tabular
    // feature), so a changing number never moves sideways and columns line up.
    internal sealed unsafe class Face : IDisposable
    {
        public readonly Font Font;
        public readonly IntPtr H;
        public readonly bool Figure;
        public readonly int Ascent, Descent, LineHeight;
        public readonly int DigitCell;
        readonly int[] ascii = new int[128];
        readonly Dictionary<char, int> other = new Dictionary<char, int>();
        readonly IntPtr measureDc;

        public Face(IntPtr measureDc, string family, string fallback, float px, FontStyle style, bool figure, double lineHeight)
        {
            this.measureDc = measureDc;
            Figure = figure;
            Font f = new Font(family, px, style, GraphicsUnit.Pixel);
            if (!string.Equals(f.Name, family, StringComparison.OrdinalIgnoreCase))
            {
                f.Dispose();
                f = new Font(fallback, px, style, GraphicsUnit.Pixel);
            }
            Font = f;
            H = f.ToHfont();
            IntPtr old = Native.SelectObject(measureDc, H);
            Native.TextMetric tm;
            Native.GetTextMetricsW(measureDc, out tm);
            Ascent = tm.Ascent;
            Descent = tm.Descent;
            fixed (int* p = ascii) Native.GetCharWidth32W(measureDc, 0, 127, p);
            Native.SelectObject(measureDc, old);
            // The digit 0 sets the cell (spec 5.3); 4 and 8, a little wider, use part of the gap.
            DigitCell = ascii['0'];
            LineHeight = lineHeight > 0 ? (int)Math.Round(px * lineHeight) : Ascent + Descent;
        }

        // Bahnschrift has no glyph for the minus sign (U+2212): GDI would draw its missing-glyph
        // shape, a low line. A figure's minus is drawn instead as the horizontal bar of this face's
        // own plus sign, at the same height, with the plus sign's advance (spec 5.14).
        public const char MinusSign = (char)0x2212;
        Rectangle plusBar = Rectangle.Empty;    // relative to the glyph origin on the baseline
        bool plusBarKnown;

        public Rectangle PlusBar
        {
            get
            {
                if (!plusBarKnown)
                {
                    plusBarKnown = true;
                    plusBar = FindPlusBar();
                }
                return plusBar;
            }
        }

        // Draws "+" with GDI on white and takes the rows where the ink is nearly as wide as the
        // glyph: that is the bar (the stem is narrow).
        unsafe Rectangle FindPlusBar()
        {
            int adv = Math.Max(1, ascii['+']);
            int w = adv + 8, h = Ascent + Descent + 8, ox = 4, baseline = Ascent + 4;
            using (Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    IntPtr dc = g.GetHdc();
                    try
                    {
                        IntPtr old = Native.SelectObject(dc, H);
                        Native.SetBkMode(dc, 1);
                        Native.SetTextColor(dc, 0);
                        Native.SetTextAlign(dc, Native.TaBaseline);
                        Native.ExtTextOutW(dc, ox, baseline, 0, IntPtr.Zero, "+", 1, null);
                        Native.SelectObject(dc, old);
                    }
                    finally
                    {
                        g.ReleaseHdc(dc);
                    }
                }
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly,
                                                                    System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                try
                {
                    int[] count = new int[h], first = new int[h], last = new int[h];
                    int max = 0;
                    for (int y = 0; y < h; y++)
                    {
                        byte* row = (byte*)bd.Scan0 + y * bd.Stride;
                        first[y] = -1;
                        for (int x = 0; x < w; x++)
                        {
                            int m = Math.Min(row[x * 4], Math.Min(row[x * 4 + 1], row[x * 4 + 2]));
                            if (255 - m < 128) continue;
                            count[y]++;
                            if (first[y] < 0) first[y] = x;
                            last[y] = x;
                        }
                        max = Math.Max(max, count[y]);
                    }
                    if (max == 0) return new Rectangle(0, -(int)Math.Round(Ascent * 0.35), adv, Math.Max(1, adv / 7));
                    int top = -1, bottom = -1, left = w, right = 0;
                    for (int y = 0; y < h; y++)
                    {
                        if (count[y] < max * 0.7) continue;
                        if (top < 0) top = y;
                        bottom = y;
                        left = Math.Min(left, first[y]);
                        right = Math.Max(right, last[y]);
                    }
                    return Rectangle.FromLTRB(left - ox, top - baseline, right + 1 - ox, bottom + 1 - baseline);
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
            }
        }

        public int Advance(char c)
        {
            if (c < 128) return ascii[c];
            if (c == MinusSign && Figure) return ascii['+'];
            int w;
            if (other.TryGetValue(c, out w)) return w;
            IntPtr old = Native.SelectObject(measureDc, H);
            Native.SizeI sz;
            Native.GetTextExtentPoint32W(measureDc, c.ToString(), 1, out sz);
            Native.SelectObject(measureDc, old);
            other[c] = sz.Cx;
            return sz.Cx;
        }

        // Per-character advances. For a figure face each digit gets half its spare cell width on
        // each side: the left half goes onto the previous character's advance (or the lead offset
        // when the digit comes first). Returns the total width; lead is where the first glyph starts.
        public int Layout(string s, int start, int length, int[] dx, out int lead)
        {
            lead = 0;
            int total = 0;
            for (int i = 0; i < length; i++)
            {
                char c = s[start + i];
                int w = Advance(c);
                if (Figure && c >= '0' && c <= '9' && w != DigitCell)
                {
                    int spare = DigitCell - w;
                    int left = spare / 2;
                    if (i == 0) lead += left;
                    else if (dx != null) dx[i - 1] += left;
                    total += left;
                    w += spare - left;
                }
                if (dx != null) dx[i] = w;
                total += w;
            }
            return total;
        }

        // Widths of word strings measured so far: the same labels and notes are measured on every
        // paint.
        readonly Dictionary<string, int> widths = new Dictionary<string, int>();

        public int Width(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int lead;
            if (Figure) return Layout(s, 0, s.Length, null, out lead);
            int w;
            if (widths.TryGetValue(s, out w)) return w;
            IntPtr old = Native.SelectObject(measureDc, H);
            Native.SizeI sz;
            Native.GetTextExtentPoint32W(measureDc, s, s.Length, out sz);
            Native.SelectObject(measureDc, old);
            if (widths.Count > 1000) widths.Clear();
            widths[s] = sz.Cx;
            return sz.Cx;
        }

        public int Width(string s, int start, int length)
        {
            if (length <= 0) return 0;
            int lead;
            if (Figure) return Layout(s, start, length, null, out lead);
            return Width(s.Substring(start, length));
        }

        // Baseline for a line box of this face's line height whose top is at y (CSS half-leading).
        public int BaselineIn(int top, int lineHeight)
        {
            return top + (lineHeight - (Ascent + Descent)) / 2 + Ascent;
        }

        public int Baseline(int top)
        {
            return BaselineIn(top, LineHeight);
        }

        public void Dispose()
        {
            Native.DeleteObject(H);
            Font.Dispose();
        }
    }

    internal sealed class Ui : IDisposable
    {
        public readonly float S;
        public readonly Palette P;
        readonly IntPtr measureDc;
        readonly List<Face> faces = new List<Face>();

        // Words (Segoe UI Variable Text) and figures (Bahnschrift), sizes at 100% (spec 5.3).
        public readonly Face Body, Semi, Note, NoteSemi, Title;
        public readonly Face Hero, Page, Readout, ReadoutBig, Brand, Mark, Amount, Fig14, Fig13, Fig12, FigNote, Total, Axis11;

        // Plot cache inputs (names kept from the fourth build).
        public readonly Pen Line1, Line2, AreaTop1;
        public readonly SolidBrush Surface, Plane, Grid, Axis, Area1, Wash1, Wash2, Series1, Series2, GridOverlay;
        public readonly SolidBrush Ink, Ink2, Ink3, Rule, RuleStrong, Accent, Good, Warn, Bad, White, MeterTrack,
                                   MeterFill, BrandFill, HoverWash, Wash;
        public readonly int MovedWidth;

        public Ui(float scale, bool dark)
        {
            S = scale;
            P = dark ? Palette.DarkPalette : Palette.LightPalette;
            measureDc = Native.CreateCompatibleDC(IntPtr.Zero);

            const string seg = "Segoe UI Variable Text", segSemi = "Segoe UI Variable Text Semibold";
            const string bahn = "Bahnschrift", bahnSemi = "Bahnschrift SemiBold";
            Body = F(seg, "Segoe UI", 13, FontStyle.Regular, false, 1.45);
            Semi = F(segSemi, "Segoe UI Semibold", 13, FontStyle.Regular, false, 1.45);
            Note = F(seg, "Segoe UI", 12, FontStyle.Regular, false, 1.45);
            NoteSemi = F(segSemi, "Segoe UI Semibold", 12, FontStyle.Regular, false, 1.45);
            Title = F(segSemi, "Segoe UI Semibold", 15, FontStyle.Regular, false, 1.3);
            Hero = F(bahnSemi, "Segoe UI Semibold", 52, FontStyle.Regular, true, 1.0);
            Page = F(bahnSemi, "Segoe UI Semibold", 26, FontStyle.Regular, true, 1.2);
            Readout = F(bahnSemi, "Segoe UI Semibold", 24, FontStyle.Regular, true, 1.15);
            ReadoutBig = F(bahnSemi, "Segoe UI Semibold", 30, FontStyle.Regular, true, 1.1);
            Brand = F(bahnSemi, "Segoe UI Semibold", 16, FontStyle.Regular, true, 1.2);
            Mark = F(bahn, "Segoe UI", 16, FontStyle.Bold, true, 1.0);
            Amount = F(bahnSemi, "Segoe UI Semibold", 15, FontStyle.Regular, true, 1.3);
            Fig14 = F(bahnSemi, "Segoe UI Semibold", 14, FontStyle.Regular, true, 1.3);
            Fig13 = F(bahnSemi, "Segoe UI Semibold", 13, FontStyle.Regular, true, 1.45);
            Fig12 = F(bahnSemi, "Segoe UI Semibold", 12, FontStyle.Regular, true, 1.3);
            FigNote = F(bahnSemi, "Segoe UI Semibold", 12.5f, FontStyle.Regular, true, 1.3);
            Total = F(bahn, "Segoe UI", 17, FontStyle.Bold, true, 1.3);
            Axis11 = F(bahn, "Segoe UI", 11, FontStyle.Regular, true, 1.2);

            Line1 = MakePen(P.S1, 2f * scale);
            Line2 = MakePen(P.S2, 2f * scale);
            AreaTop1 = MakePen(P.S1, 1.5f * scale);

            Surface = new SolidBrush(P.Surface);
            Plane = new SolidBrush(P.Plane);
            Grid = new SolidBrush(P.Rule);
            Axis = new SolidBrush(P.RuleStrong);
            Area1 = new SolidBrush(Color.FromArgb(56, P.S1));   // 22%
            Wash1 = new SolidBrush(Color.FromArgb(26, P.S1));   // 10%
            Wash2 = new SolidBrush(Color.FromArgb(26, P.S2));
            Series1 = new SolidBrush(P.S1);
            Series2 = new SolidBrush(P.S2);
            GridOverlay = new SolidBrush(OverlayFor(P.Surface, P.Rule));
            Ink = new SolidBrush(P.Ink);
            Ink2 = new SolidBrush(P.Ink2);
            Ink3 = new SolidBrush(P.Ink3);
            Rule = new SolidBrush(P.Rule);
            RuleStrong = new SolidBrush(P.RuleStrong);
            Accent = new SolidBrush(P.Accent);
            Good = new SolidBrush(P.Good);
            Warn = new SolidBrush(P.Warn);
            Bad = new SolidBrush(P.Bad);
            White = new SolidBrush(Color.White);
            MeterTrack = new SolidBrush(P.MeterTrack);
            MeterFill = new SolidBrush(P.MeterFill);
            BrandFill = new SolidBrush(P.Brand);
            HoverWash = new SolidBrush(Color.FromArgb(15, P.Ink));   // ink at 6%
            Wash = new SolidBrush(P.Wash);
            MovedWidth = Axis11.Width("moved");
        }

        Face F(string family, string fallback, float px, FontStyle style, bool figure, double lineHeight)
        {
            Face f = new Face(measureDc, family, fallback, px * S, style, figure, lineHeight);
            faces.Add(f);
            return f;
        }

        // A translucent colour that, drawn over the plain surface, gives the rule colour. The time
        // gridlines are drawn over the cached plots, and an opaque line would notch every series
        // it crosses; translucent, it only tints them.
        static Color OverlayFor(Color surface, Color grid)
        {
            int[] alphas = { 64, 96, 128, 160, 192, 224, 255 };
            foreach (int a in alphas)
            {
                double f = 255.0 / a;
                int r = (int)Math.Round(surface.R + (grid.R - surface.R) * f);
                int gr = (int)Math.Round(surface.G + (grid.G - surface.G) * f);
                int b = (int)Math.Round(surface.B + (grid.B - surface.B) * f);
                if (r >= 0 && r <= 255 && gr >= 0 && gr <= 255 && b >= 0 && b <= 255) return Color.FromArgb(a, r, gr, b);
            }
            return grid;
        }

        static Pen MakePen(Color c, float width)
        {
            Pen p = new Pen(c, width);
            p.LineJoin = LineJoin.Round;
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            return p;
        }

        public int Px(double v)
        {
            return (int)Math.Round(v * S);
        }

        // Hairlines stay one device pixel until the scale reaches 2.
        public int Hair
        {
            get { return Math.Max(1, (int)Math.Floor(S + 0.01)); }
        }

        public IEnumerable<Face> Faces { get { return faces; } }

        public void Dispose()
        {
            foreach (Face f in faces) f.Dispose();
            Native.DeleteDC(measureDc);
            Pen[] pens = { Line1, Line2, AreaTop1 };
            foreach (Pen p in pens) p.Dispose();
            SolidBrush[] brushes = { Surface, Plane, Grid, Axis, Area1, Wash1, Wash2, Series1, Series2, GridOverlay, Ink,
                                     Ink2, Ink3, Rule, RuleStrong, Accent, Good, Warn, Bad, White, MeterTrack, MeterFill,
                                     BrandFill, HoverWash, Wash };
            foreach (SolidBrush b in brushes) b.Dispose();
        }

        // --- shapes shared by several views ----------------------------------------------------

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Brush b, RectangleF r, float radius)
        {
            SmoothingMode m = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Round(r, radius)) g.FillPath(b, p);
            g.SmoothingMode = m;
        }

        // A 1 px (hair) border drawn inside r, anti-aliased on the corners.
        public void StrokeRound(Graphics g, Color c, RectangleF r, float radius, float width)
        {
            SmoothingMode m = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float h = width / 2f;
            using (Pen pen = new Pen(c, width))
            using (GraphicsPath p = Round(new RectangleF(r.X + h, r.Y + h, r.Width - width, r.Height - width), Math.Max(0, radius - h)))
                g.DrawPath(pen, p);
            g.SmoothingMode = m;
        }

        // Status glyphs (spec 5.7): their own shape for each level, never colour alone.
        // level 2 bad circle with "!", 1 warn triangle, 0 good tick. cy is the glyph's centre.
        public void StatusGlyph(Graphics g, int level, float x, float cy, float d)
        {
            SmoothingMode m = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = x + d / 2f;
            if (level == 3)
            {
                // Starting up (5.7): a small hollow circle in ink-3, no verdict.
                using (Pen pen = new Pen(P.Ink3, Math.Max(1.2f, d * 0.12f)))
                {
                    float r = d * 0.36f;
                    g.DrawEllipse(pen, cx - r, cy - r, 2 * r, 2 * r);
                }
            }
            else if (level >= 2)
            {
                g.FillEllipse(Bad, cx - d / 2f, cy - d / 2f, d, d);
                Exclamation(g, White, cx, cy, d * 0.9f);
            }
            else if (level == 1)
            {
                PointF[] t = { new PointF(cx, cy - d * 0.52f), new PointF(cx + d * 0.56f, cy + d * 0.44f), new PointF(cx - d * 0.56f, cy + d * 0.44f) };
                g.FillPolygon(Warn, t);
            }
            else
            {
                using (Pen pen = new Pen(P.Good, Math.Max(1.6f, d * 0.16f)))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    PointF[] t = { new PointF(cx - d * 0.36f, cy + d * 0.02f), new PointF(cx - d * 0.10f, cy + d * 0.28f), new PointF(cx + d * 0.38f, cy - d * 0.26f) };
                    g.DrawLines(pen, t);
                }
            }
            g.SmoothingMode = m;
        }

        static void Exclamation(Graphics g, Brush b, float cx, float cy, float d)
        {
            float w = Math.Max(1.5f, d * 0.15f);
            g.FillRectangle(b, cx - w / 2f, cy - d * 0.32f, w, d * 0.38f);
            g.FillEllipse(b, cx - w / 2f, cy + d * 0.14f, w, w);
        }
    }

    // Draws text through one device context per paint, at baselines, so words and figures of
    // different faces share a line exactly. Figure faces go through ExtTextOutW with an advance
    // array (the tabular rule of Face.Layout); everything else is plain ExtTextOutW. When Record is
    // set, every string drawn is appended to it in painting order (the Describe message, 5.17).
    internal sealed unsafe class Painter
    {
        const int Transparent = 1;
        public List<string> RecordList { get { return Record; } }
        Graphics g;
        IntPtr dc, oldFont, font;
        int color;
        int[] dx = new int[256];
        public List<string> Record;
        int saved;

        public bool Active { get { return g != null; } }

        public void Begin(Graphics graphics)
        {
            g = graphics;
            dc = g.GetHdc();
            saved = Native.SaveDC(dc);
            Native.SetBkMode(dc, Transparent);
            Native.SetTextAlign(dc, Native.TaBaseline);
            oldFont = IntPtr.Zero;
            font = IntPtr.Zero;
            color = -1;
        }

        public void End()
        {
            if (g == null) return;
            if (oldFont != IntPtr.Zero) Native.SelectObject(dc, oldFont);
            Native.RestoreDC(dc, saved);
            g.ReleaseHdc(dc);
            g = null;
        }

        public IntPtr Dc { get { return dc; } }

        public void Clip(Rectangle r)
        {
            Native.IntersectClipRect(dc, r.Left, r.Top, r.Right, r.Bottom);
        }

        public int SaveClip() { return Native.SaveDC(dc); }

        // Restoring the DC also restores its font and colour, so forget what was selected.
        public void RestoreClip(int s)
        {
            Native.RestoreDC(dc, s);
            font = IntPtr.Zero;
            color = -1;
        }

        void Select(Face f, Color c)
        {
            if (f.H != font)
            {
                IntPtr prev = Native.SelectObject(dc, f.H);
                if (oldFont == IntPtr.Zero) oldFont = prev;
                font = f.H;
            }
            int rgb = c.R | (c.G << 8) | (c.B << 16);
            if (rgb != color)
            {
                Native.SetTextColor(dc, rgb);
                color = rgb;
            }
        }

        // Draws s (or a part of it) with its left edge at x; returns the advance.
        public int Run(string s, int start, int length, Face f, int x, int baseline, Color c)
        {
            if (length <= 0 || g == null) return 0;
            if (Stats.On) Stats.TextDraws++;
            Select(f, c);
            if (!f.Figure)
            {
                string part = start == 0 && length == s.Length ? s : s.Substring(start, length);
                Native.ExtTextOutW(dc, x, baseline, 0, IntPtr.Zero, part, length, null);
                return f.Width(part);
            }
            if (dx.Length < length) dx = new int[length + 64];
            int lead;
            int w = f.Layout(s, start, length, dx, out lead);
            string p2 = start == 0 && length == s.Length ? s : s.Substring(start, length);
            int minus = p2.IndexOf(Face.MinusSign);
            if (minus >= 0) p2 = p2.Replace(Face.MinusSign, ' ');
            fixed (int* d = dx) Native.ExtTextOutW(dc, x + lead, baseline, 0, IntPtr.Zero, p2, length, d);
            while (minus >= 0)
            {
                // The bar of the plus sign, filled through the DC's background colour.
                int gx = x + lead;
                for (int k = 0; k < minus; k++) gx += dx[k];
                Rectangle bar = f.PlusBar;
                Native.Rect r;
                r.Left = gx + bar.Left;
                r.Top = baseline + bar.Top;
                r.Right = gx + bar.Right;
                r.Bottom = baseline + bar.Bottom;
                int rgb = c.R | (c.G << 8) | (c.B << 16);
                Native.SetBkColor(dc, rgb);
                Native.ExtTextOutW(dc, 0, 0, Native.EtoOpaque, ref r, "", 0, null);
                minus = s.IndexOf(Face.MinusSign, start + minus + 1, length - minus - 1);
                if (minus >= 0) minus -= start;
            }
            return w;
        }

        public int Text(string s, Face f, int x, int baseline, Color c)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            if (Record != null) Record.Add(s);
            return Run(s, 0, s.Length, f, x, baseline, c);
        }

        public int TextRight(string s, Face f, int right, int baseline, Color c)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int w = f.Width(s);
            Text(s, f, right - w, baseline, c);
            return w;
        }

        public int TextCenter(string s, Face f, int cx, int baseline, Color c)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int w = f.Width(s);
            Text(s, f, cx - w / 2, baseline, c);
            return w;
        }

        // One line cut to maxWidth with an ellipsis.
        public void TextFit(string s, Face f, int x, int baseline, int maxWidth, Color c)
        {
            Text(Fit(s, f, maxWidth), f, x, baseline, c);
        }

        public static string Fit(string s, Face f, int maxWidth)
        {
            if (string.IsNullOrEmpty(s) || f.Width(s) <= maxWidth) return s;
            int n = s.Length;
            while (n > 0 && f.Width(s.Substring(0, n).TrimEnd() + Fmt.Ellipsis) > maxWidth) n--;
            return s.Substring(0, n).TrimEnd() + Fmt.Ellipsis;
        }

        // Words and figures in one string (spec 5.3: a live number inside a sentence is a figure).
        public int Mixed(Rich r, int x, int baseline)
        {
            if (r == null || r.Text.Length == 0) return 0;
            if (Record != null) Record.Add(r.Text);
            int x0 = x;
            foreach (Rich.Piece p in r.Pieces)
                x += Run(r.Text, p.Start, p.Length, p.Fig ? r.FigFace : r.WordFace, x, baseline, p.Fig ? r.FigColor : r.WordColor);
            return x - x0;
        }

        // Wrapped text: lines laid out by Rich.Wrap; returns the height used.
        public int Paragraph(Rich r, int x, int top, int width, int lineHeight, int maxLines)
        {
            if (r == null || r.Text.Length == 0) return 0;
            if (Record != null) Record.Add(r.Text);
            List<Rich.Line> lines = r.Wrap(width);
            int n = Math.Min(lines.Count, maxLines);
            for (int i = 0; i < n; i++)
            {
                int baseline = r.WordFace.BaselineIn(top + i * lineHeight, lineHeight);
                int xx = x;
                foreach (Rich.Piece p in lines[i].Pieces)
                    xx += Run(r.Text, p.Start, p.Length, p.Fig ? r.FigFace : r.WordFace, xx, baseline, p.Fig ? r.FigColor : r.WordColor);
            }
            return n * lineHeight;
        }
    }

    // A string split into word runs and figure runs, with the faces and colours to draw them.
    internal sealed class Rich
    {
        public struct Piece
        {
            public int Start, Length;
            public bool Fig, Space;
        }

        public sealed class Line
        {
            public readonly List<Piece> Pieces = new List<Piece>();
            public int Width;
        }

        static readonly string[] units = { "KB", "MB", "GB", "TB", "PB", "ms", "min", "s" };
        const char Minus = (char)0x2212;

        // Numbers, with a sign, separators, a percent sign or a unit after them, and Windows error
        // codes (0x and eight hex digits). A full stop, comma or colon ends a number unless a digit
        // follows; a digit inside a word (the 2 in "D2d") is not a number. Scanned by hand: this
        // runs for every string with figures on every paint.
        static int NumberAt(string s, int i)
        {
            int n = s.Length;
            if (i + 10 <= n && s[i] == '0' && s[i + 1] == 'x')
            {
                int k = i + 2;
                while (k < i + 10 && Uri.IsHexDigit(s[k])) k++;
                if (k == i + 10 && (k == n || !char.IsLetterOrDigit(s[k]))) return 10;
            }
            if (i > 0 && char.IsLetterOrDigit(s[i - 1])) return 0;
            int j = i;
            if ((s[j] == '+' || s[j] == Minus) && j + 1 < n && char.IsDigit(s[j + 1])) j++;
            if (!char.IsDigit(s[j])) return 0;
            j++;
            while (j < n && (char.IsDigit(s[j]) || ((s[j] == ',' || s[j] == '.' || s[j] == ':') && j + 1 < n && char.IsDigit(s[j + 1])))) j++;
            if (j < n && s[j] == '%') j++;
            if (j < n && char.IsLetterOrDigit(s[j])) return 0;
            if (j + 1 < n && s[j] == ' ')
            {
                foreach (string u in units)
                {
                    int e = j + 1 + u.Length;
                    if (e <= n && string.CompareOrdinal(s, j + 1, u, 0, u.Length) == 0 && (e == n || !char.IsLetter(s[e])))
                    {
                        j = e;
                        break;
                    }
                }
            }
            return j - i;
        }

        public readonly string Text;
        public readonly Face WordFace, FigFace;
        public readonly Color WordColor, FigColor;
        public readonly List<Piece> Pieces = new List<Piece>();
        List<Line> wrapped;
        int wrappedWidth = -1;

        // Parsed and wrapped text is kept by string: a view repaints the same strings many times.
        static readonly Dictionary<string, Rich> cache = new Dictionary<string, Rich>();

        public static Rich Get(string text, Face word, Color wordColor, Face fig, Color figColor)
        {
            string key = (text ?? "") + "\u0001" + word.H.ToInt64() + "\u0001" + (fig == null ? 0 : fig.H.ToInt64()) + "\u0001" +
                         wordColor.ToArgb() + "\u0001" + figColor.ToArgb();
            Rich r;
            if (cache.TryGetValue(key, out r) && ReferenceEquals(r.WordFace, word) && ReferenceEquals(r.FigFace, fig ?? word)) return r;
            if (cache.Count > 400) cache.Clear();
            r = new Rich(text, word, wordColor, fig, figColor);
            cache[key] = r;
            return r;
        }

        public Rich(string text, Face word, Color wordColor, Face fig, Color figColor)
        {
            if (Stats.On) Stats.RichParses++;
            Text = text ?? "";
            WordFace = word;
            FigFace = fig ?? word;
            WordColor = wordColor;
            FigColor = figColor;
            int at = 0;
            if (fig != null)
            {
                for (int i = 0; i < Text.Length; i++)
                {
                    int len = NumberAt(Text, i);
                    if (len <= 0) continue;
                    AddWords(at, i - at);
                    Add(i, len, true, false);
                    at = i + len;
                    i = at - 1;
                }
            }
            AddWords(at, Text.Length - at);
        }

        // Word runs are split at spaces so wrapping can break there.
        void AddWords(int start, int length)
        {
            int end = start + length;
            int i = start;
            while (i < end)
            {
                bool space = Text[i] == ' ';
                int j = i;
                while (j < end && (Text[j] == ' ') == space) j++;
                Add(i, j - i, false, space);
                i = j;
            }
        }

        void Add(int start, int length, bool fig, bool space)
        {
            if (length <= 0) return;
            Piece p;
            p.Start = start;
            p.Length = length;
            p.Fig = fig;
            p.Space = space;
            Pieces.Add(p);
        }

        int W(Piece p)
        {
            return (p.Fig ? FigFace : WordFace).Width(Text, p.Start, p.Length);
        }

        public int Width()
        {
            int w = 0;
            foreach (Piece p in Pieces) w += W(p);
            return w;
        }

        // Greedy wrap at spaces. A figure run with a unit ("1.96 GB") never breaks.
        public List<Line> Wrap(int width)
        {
            if (wrapped != null && wrappedWidth == width) return wrapped;
            List<Line> lines = new List<Line>();
            Line cur = new Line();
            List<Piece> word = new List<Piece>();
            int wordW = 0;
            int pendingSpaceW = 0;
            Piece pendingSpace = new Piece();
            bool havePending = false;
            for (int i = 0; i <= Pieces.Count; i++)
            {
                bool end = i == Pieces.Count;
                if (!end && !Pieces[i].Space)
                {
                    word.Add(Pieces[i]);
                    wordW += W(Pieces[i]);
                    continue;
                }
                if (word.Count > 0)
                {
                    int need = (cur.Pieces.Count > 0 && havePending ? pendingSpaceW : 0) + wordW;
                    if (cur.Pieces.Count > 0 && cur.Width + need > width)
                    {
                        lines.Add(cur);
                        cur = new Line();
                    }
                    else if (cur.Pieces.Count > 0 && havePending)
                    {
                        cur.Pieces.Add(pendingSpace);
                        cur.Width += pendingSpaceW;
                    }
                    cur.Pieces.AddRange(word);
                    cur.Width += wordW;
                    word.Clear();
                    wordW = 0;
                    havePending = false;
                }
                if (!end)
                {
                    pendingSpace = Pieces[i];
                    pendingSpaceW = W(Pieces[i]);
                    havePending = true;
                }
            }
            if (cur.Pieces.Count > 0) lines.Add(cur);
            wrapped = lines;
            wrappedWidth = width;
            return lines;
        }

        public int LineCount(int width)
        {
            return Math.Max(1, Wrap(width).Count);
        }
    }
}
