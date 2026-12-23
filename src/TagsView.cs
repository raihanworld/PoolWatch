// The Pool tags view (spec 5.8): a row of readings as on the tracker's Breakdown view, then the
// table of the largest tags with an ink header rule and thin share bars.
using System;
using System.Drawing;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class TagsView : ViewBase
    {
        public readonly SegmentGroup Sort;
        int left, right, yReadings, readingsH, yHead, yTable, headerH, rowH, rows, readingCount;
        readonly int[] colX = new int[7];
        const int BarWidth = 150;
        readonly int[] colW = { 70, 0, 100, 120, 150, 110, BarWidth };
        static readonly string[] headers = { "Tag", "What it is", "Pool", "Objects", "Change per minute", "Size", "" };
        readonly int[] readingX = new int[5];
        string sig = "";

        public TagsView(AppState app) : base(app, "tags", "Pool tags")
        {
            Sort = new SegmentGroup(app.Skin, "Sort by", "Size", "Growth");
            Controls.Add(Sort);
        }

        public override void Arrange()
        {
            if (Stats.On) Stats.Layouts++;
            Ui ui = U;
            if (ui == null) return;
            left = Px(24);
            right = Width - Px(24);
            yReadings = Px(18);
            // Label line, hero figure, note line.
            readingsH = ui.Body.LineHeight + ui.Hero.LineHeight + Px(4) + ui.Note.LineHeight;
            ArrangeReadings(ui);
            yHead = yReadings + readingsH + Px(30);
            Sort.Back = ui.P.Surface;
            Size sg = Sort.Preferred(ui);
            int headBase = ui.Semi.Baseline(yHead);
            int sgTop = yHead + (ui.Semi.LineHeight - sg.Height) / 2;
            Sort.Bounds = new Rectangle(right - sg.Width, sgTop, sg.Width, sg.Height);
            Sort.Arrange(ui);
            yTable = Math.Max(yHead + ui.Semi.LineHeight, Sort.Bottom) + Px(8);
            headerH = ui.Note.LineHeight + 2 * Px(7) + ui.Hair;
            rowH = Math.Max(ui.Body.LineHeight, ui.Fig14.LineHeight) + 2 * Px(7) + ui.Hair;
            int bottom = Height - Px(24) - Px(8);
            rows = Math.Max(0, Math.Min(app.Rows.Length, (bottom - yTable - headerH) / rowH));
            // Columns: fixed widths, "What it is" takes the rest, 14 px between columns.
            int gap = Px(14);
            int fixedW = 0;
            for (int c = 0; c < 7; c++) if (c != 1) fixedW += Px(colW[c]);
            int whatW = Math.Max(Px(80), (right - left) - fixedW - 6 * gap);
            int x = left;
            for (int c = 0; c < 7; c++)
            {
                colX[c] = x;
                x += (c == 1 ? whatW : Px(colW[c])) + gap;
            }
            sig = "";
            for (int r = 0; r < rowSig.Length; r++) rowSig[r] = null;
            Invalidate(true);
        }

        // Readings that do not fit the width are dropped from the right.
        void ArrangeReadings(Ui ui)
        {
            int x = left;
            readingCount = 0;
            string[] widest = { "Kernel pool", "Non-paged pool", "Non-paged pool", "kernel memory labels", "Toke, token objects" };
            for (int k = 0; k < 5; k++)
            {
                int w;
                if (k == 0) w = Math.Max(ui.Hero.Width("88.8 GB"), ui.Note.Width("paged and non-paged"));
                else w = Math.Max(Math.Max(ui.Body.Width(widest[k]), ui.Readout.Width("88.8 GB")), ui.Note.Width(k == 4 ? widest[k] : "88.8 GB in RAM"));
                int start = k == 0 ? x : x + Px(26) + ui.Hair + Px(26);
                if (start + w > right) break;
                readingX[k] = start;
                x = start + w;
                readingCount++;
            }
        }

        readonly string[] rowSig = new string[40 * 7];
        const int Cells = 7;

        Rectangle CellRect(int r, int c)
        {
            Rectangle row = RowRect(r);
            int x0 = c == 0 ? left : colX[c] - Px(7);
            int x1 = c == Cells - 1 ? right : colX[c + 1] - Px(7);
            return Rectangle.FromLTRB(x0, row.Top, x1, row.Bottom);
        }

        // The string (or bar length) each cell of a row paints.
        string CellText(int r, int c)
        {
            if (r >= app.RowCount) return "";
            TagRow row = app.Rows[r];
            switch (c)
            {
                case 0: return Tags.Name(row.Key);
                case 1: return Tags.Describe(row.Key) ?? "";
                case 2: return row.Pool == 0 ? "paged" : "non-paged";
                case 3: return Fmt.Count(row.Objects);
                case 4: return app.RowsProvisional ? Fmt.Dash : Fmt.Change(row.ChangePerMinute);
                case 5: return Fmt.Bytes(row.Bytes);
                default: return BarLength(row, largest).ToString();
            }
        }

        long largest;       // among the rows shown, as of the last tick

        public int BarLength(TagRow row, long of)
        {
            return AppState.ShareLength(row.Bytes, of, Px(BarWidth), Px(2));
        }

        Rectangle ReadingsRect { get { return new Rectangle(0, yReadings, Width, readingsH); } }

        Rectangle RowRect(int r)
        {
            return Rectangle.FromLTRB(left, yTable + headerH + r * rowH, right, yTable + headerH + (r + 1) * rowH);
        }

        public override void OnTick()
        {
            string s = ReadingsSignature();
            if (s != sig)
            {
                sig = s;
                Invalidate(ReadingsRect);
            }
            largest = app.LargestShown(rows);
            for (int r = 0; r < rows && r * Cells < rowSig.Length; r++)
            {
                for (int c = 0; c < Cells; c++)
                {
                    string cs = CellText(r, c);
                    if (cs == rowSig[r * Cells + c]) continue;
                    rowSig[r * Cells + c] = cs;
                    Invalidate(CellRect(r, c));
                }
            }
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
            Sort.Select(app.SortGrowth ? 1 : 0, false, false);
            OnTick();
        }

        string ReadingsSignature()
        {
            int i = app.History.Count - 1;
            if (i < 0) return "";
            return Fmt.Bytes(app.History.Value(History.SPaged, i) + app.History.Value(History.SNonPaged, i)) + "|" +
                   Fmt.Bytes(app.History.Value(History.SPaged, i)) + "|" + Fmt.Bytes(app.History.Value(History.SResident, i)) + "|" +
                   Fmt.Bytes(app.History.Value(History.SNonPaged, i)) + "|" + Fmt.Count(app.TagsInUse) + "|" +
                   Fmt.Bytes(app.LargestBytes) + "|" + app.LargestKey;
        }

        protected override void PaintShapes(Graphics g, Rectangle clip)
        {
            Ui ui = U;
            int hair = ui.Hair;
            if (Dirty(clip, ReadingsRect))
            {
                for (int k = 1; k < readingCount; k++)
                {
                    int rx = readingX[k] - Px(26) - hair;
                    g.FillRectangle(ui.Rule, rx, yReadings + Px(4), hair, readingsH - Px(4));
                }
            }
            g.FillRectangle(ui.Ink, left, yTable + headerH - hair, right - left, hair);
            long most = app.LargestShown(rows);
            for (int r = 0; r < rows; r++)
            {
                int y = yTable + headerH + r * rowH;
                if (r >= app.RowCount) break;
                if (!Dirty(clip, RowRect(r))) continue;
                g.FillRectangle(ui.Rule, left, y + rowH - hair, right - left, hair);
                if (most > 0 && Dirty(clip, CellRect(r, Cells - 1)))
                {
                    int len = BarLength(app.Rows[r], most);
                    int barY = y + (rowH - hair) / 2 - Px(2);
                    using (System.Drawing.Drawing2D.GraphicsPath p = Ui.Round(new RectangleF(colX[6], barY, len, Px(4)), Px(2)))
                    {
                        System.Drawing.Drawing2D.SmoothingMode m = g.SmoothingMode;
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.FillPath(ui.Series1, p);
                        g.SmoothingMode = m;
                    }
                }
            }
        }

        protected override void PaintText(Painter p, Rectangle clip)
        {
            Ui ui = U;
            Color ink = ui.P.Ink, ink2 = ui.P.Ink2, ink3 = ui.P.Ink3;
            int i = app.History.Count - 1;
            double paged = i >= 0 ? app.History.Value(History.SPaged, i) : double.NaN;
            double res = i >= 0 ? app.History.Value(History.SResident, i) : double.NaN;
            double np = i >= 0 ? app.History.Value(History.SNonPaged, i) : double.NaN;
            bool all = p.Record != null;
            int labelBase = ui.Body.Baseline(yReadings);
            int heroBase = ui.Hero.Baseline(yReadings + ui.Body.LineHeight);
            int noteTop = yReadings + ui.Body.LineHeight + ui.Hero.LineHeight + Px(4);
            int noteBase = ui.Note.Baseline(noteTop);
            // The smaller readings stand bottom-aligned with the hero: their figure shares its baseline.
            int smallBase = heroBase;
            int smallLabel = smallBase - ui.Readout.Ascent - Px(6) - ui.Body.Descent;
            for (int k = 0; k < readingCount && (all || Dirty(clip, ReadingsRect)); k++)
            {
                int x = readingX[k];
                switch (k)
                {
                    case 0:
                        p.Text("Kernel pool", ui.Body, x, labelBase, ink2);
                        p.Text(Fmt.Bytes(paged + np), ui.Hero, x - Px(2), heroBase, ink);
                        p.Text("paged and non-paged", ui.Note, x, noteBase, ink3);
                        break;
                    case 1:
                        p.Text("Paged pool", ui.Body, x, smallLabel, ink2);
                        p.Text(Fmt.Bytes(paged), ui.Readout, x, smallBase, ink);
                        p.Mixed(Rich.Get((app.ResidentAvailable ? Fmt.Bytes(res) : Fmt.Dash) + " in RAM", ui.Note, ink3, ui.FigNote, ink2), x, noteBase);
                        break;
                    case 2:
                        p.Text("Non-paged pool", ui.Body, x, smallLabel, ink2);
                        p.Text(Fmt.Bytes(np), ui.Readout, x, smallBase, ink);
                        p.Text("always in RAM", ui.Note, x, noteBase, ink3);
                        break;
                    case 3:
                        p.Text("Tags in use", ui.Body, x, smallLabel, ink2);
                        p.Text(Fmt.Count(app.TagsInUse), ui.Readout, x, smallBase, ink);
                        p.Text("kernel memory labels", ui.Note, x, noteBase, ink3);
                        break;
                    case 4:
                    {
                        p.Text("Largest tag", ui.Body, x, smallLabel, ink2);
                        p.Text(app.LargestBytes > 0 ? Fmt.Bytes(app.LargestBytes) : Fmt.Dash, ui.Readout, x, smallBase, ink);
                        string tag = Tags.Name(app.LargestKey).TrimEnd();
                        string what = Tags.Describe(app.LargestKey);
                        string note = app.LargestBytes > 0 ? (string.IsNullOrEmpty(what) ? tag : tag + ", " + what.ToLowerInvariant()) : "";
                        p.TextFit(note, ui.Note, x, noteBase, right - x, ink3);
                        break;
                    }
                }
            }
            if (all || Dirty(clip, Rectangle.FromLTRB(left, yHead, right, yTable)))
            {
                p.Text("Largest pool tags", ui.Semi, left, ui.Semi.Baseline(yHead), ink);
                p.TextRight("Sort by", ui.Body, Sort.Left - Px(8), ui.Body.BaselineIn(Sort.Top, Sort.Height), ink3);
            }
            int hb = ui.Note.BaselineIn(yTable, headerH - ui.Hair);
            for (int c = 0; c < 6 && (all || Dirty(clip, new Rectangle(left, yTable, right - left, headerH))); c++)
            {
                bool num = c >= 3;
                if (num) p.TextRight(headers[c], ui.Note, colX[c] + ColWidth(c), hb, ink2);
                else p.Text(headers[c], ui.Note, colX[c], hb, ink2);
            }
            for (int r = 0; r < rows && r < app.RowCount; r++)
            {
                if (!all && !Dirty(clip, RowRect(r))) continue;
                TagRow row = app.Rows[r];
                int y = yTable + headerH + r * rowH;
                int b = ui.Body.BaselineIn(y, rowH - ui.Hair);
                if (all || Dirty(clip, CellRect(r, 0))) p.Text(Tags.Name(row.Key).TrimEnd(), ui.Semi, colX[0], b, ink);
                if (all || Dirty(clip, CellRect(r, 1))) p.TextFit(Tags.Describe(row.Key) ?? "", ui.Body, colX[1], b, ColWidth(1), ink);
                if (all || Dirty(clip, CellRect(r, 2))) p.Text(row.Pool == 0 ? "paged" : "non-paged", ui.Body, colX[2], b, ink2);
                if (all || Dirty(clip, CellRect(r, 3))) p.TextRight(Fmt.Count(row.Objects), ui.Fig14, colX[3] + ColWidth(3), b, ink);
                if (all || Dirty(clip, CellRect(r, 4)))
                    p.TextRight(app.RowsProvisional ? Fmt.Dash : Fmt.Change(row.ChangePerMinute), ui.Fig14, colX[4] + ColWidth(4), b, ink);
                if (all || Dirty(clip, CellRect(r, 5))) p.TextRight(Fmt.Bytes(row.Bytes), ui.Fig14, colX[5] + ColWidth(5), b, ink);
            }
        }

        int ColWidth(int c)
        {
            return colX[c + 1] - colX[c] - Px(14);
        }

        public int VisibleRows { get { return rows; } }

        public override string Overflow()
        {
            string bad = "";
            if (readingCount < 1) bad += "no readings; ";
            if (yTable + headerH + rows * rowH > StatusTop) bad += "table runs into the status line; ";
            if (Sort.Left < left + U.Semi.Width("Largest pool tags") + Px(16) + U.Body.Width("Sort by") + Px(8)) bad += "sort control crowds the heading; ";
            if (colX[1] + Px(80) > colX[2]) bad += "what-it-is column too narrow; ";
            if (colX[6] + Px(BarWidth) > right + Px(1)) bad += "share column past the right padding; ";
            return bad;
        }

        public override string LayoutSignature()
        {
            return base.LayoutSignature() + " readings " + readingCount + " rows " + rows + " table " + yTable;
        }
    }
}
