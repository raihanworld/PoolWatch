// The Monitor view (spec 5.7): six strips as ledger rows sharing one time axis, and from 1080 px
// of width the bill pane on the right. The plots themselves are the child window GraphsView.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class MonitorView : ViewBase
    {
        const int Count = StripsView.Count;
        public const int BillWidth = 372, BillFrom = 1080, GutterWidth = 212, ScaleWidth = 44;

        public readonly GraphsView Graphs;
        public readonly PushButton GutterMove;       // outlined, when the bill pane is hidden
        public readonly PushButton BillMove;         // primary
        // While a move by hand asks first (spec 6): "Move anyway" in the pressed button's style
        // and place, and "Cancel" 8 px to its right.
        public readonly PushButton GutterAsk, BillAsk, AskCancel;
        public readonly LinkButton CopyLink, ScheduleLink, TagsLink, WorkaroundLink;

        readonly Rectangle[] strip = new Rectangle[Count];
        readonly Rectangle[] plot = new Rectangle[Count];
        Rectangle axisRow, gutterCol, bill;
        bool billVisible;
        int paneRight, contentRight, plotLeft;

        // Bill pane geometry (absolute y positions), computed by Arrange.
        int bx, bw, yTitle, yHero, ySentence, sentenceLines, yLedger, ledgerRowH, yMeterLabel, yMeter, yButton, yLine1, yLine2, yLine3;
        int yParts, partsRowH, yTagsHead, tagRows, tagRowH, yTagsLink, yLeakHead, yLeakLedger, yWork, fixLines;
        bool partsShown, tagsShown, leakShown;
        Rectangle gutterButton, billButton;
        string sigTop = "", sigRuns = "", sigTags = "", sigLeak = "";
        readonly string[] gutterSig = new string[StripsView.Count * Lines];
        double meterShare = -1, meterFrom = -1;
        readonly object meterKey = new object();

        public MonitorView(AppState app) : base(app, "monitor", "Monitor")
        {
            Graphs = new GraphsView(app);
            Graphs.HoverChanged += delegate { Invalidate(gutterCol); };
            GutterMove = new PushButton(app.Skin, "Move out of RAM", false);
            BillMove = new PushButton(app.Skin, "Move out of RAM", true);
            GutterAsk = new PushButton(app.Skin, "Move anyway", false);
            BillAsk = new PushButton(app.Skin, "Move anyway", true);
            AskCancel = new PushButton(app.Skin, "Cancel", false);
            CopyLink = new LinkButton(app.Skin, "Copy readings");
            ScheduleLink = new LinkButton(app.Skin, "Change the schedule");
            TagsLink = new LinkButton(app.Skin, "All pool tags");
            WorkaroundLink = new LinkButton(app.Skin, "Workaround settings");
            // Tab order (5.13): the plots, then the bill pane's controls from top to bottom.
            Controls.Add(Graphs);
            Controls.Add(GutterMove);
            Controls.Add(GutterAsk);
            Controls.Add(CopyLink);
            Controls.Add(BillMove);
            Controls.Add(BillAsk);
            Controls.Add(AskCancel);
            Controls.Add(ScheduleLink);
            Controls.Add(TagsLink);
            Controls.Add(WorkaroundLink);
        }

        public bool BillVisible { get { return billVisible; } }

        // The bill pane's Memory in use part is laid out (MainForm refreshes it only then).
        public bool PartsShown { get { return billVisible && partsShown; } }

        bool AskingHere { get { return app.AskView == 0; } }

        bool AskInGutter { get { return AskingHere && !app.AskInBill && !billVisible; } }

        bool AskInBill { get { return AskingHere && app.AskInBill && billVisible; } }

        protected override int StatusRight { get { return contentRight; } }

        // --- layout -----------------------------------------------------------------------------

        public override void Arrange()
        {
            if (Stats.On) Stats.Layouts++;
            Ui ui = U;
            if (ui == null) return;
            int w = Width, h = Height;
            billVisible = w >= ui.Px(BillFrom);
            paneRight = billVisible ? w - ui.Px(BillWidth) : w;
            bill = billVisible ? Rectangle.FromLTRB(paneRight, 0, w, h) : Rectangle.Empty;
            int left = ui.Px(24), top = ui.Px(18), bottom = ui.Px(26);
            contentRight = paneRight - ui.Px(20);
            plotLeft = left + ui.Px(GutterWidth) + ui.Px(ScaleWidth);
            int axis = ui.Px(22);
            int avail = h - top - bottom - axis;
            int each = (int)Math.Floor(avail / 6.6);
            int paged = avail - 5 * each;
            int y = top;
            int hair = ui.Hair;
            for (int i = 0; i < Count; i++)
            {
                int sh = i == StripsView.Paged ? paged : each;
                strip[i] = Rectangle.FromLTRB(left, y, contentRight, y + sh);
                plot[i] = Rectangle.FromLTRB(plotLeft, y + ui.Px(8), Math.Max(plotLeft + 1, contentRight), y + sh - hair);
                y += sh;
            }
            axisRow = Rectangle.FromLTRB(left, y, contentRight, y + axis);
            // The words and readouts; the scale text right of them changes only with a scale.
            gutterCol = Rectangle.FromLTRB(0, strip[0].Top, left + ui.Px(GutterWidth), strip[Count - 1].Bottom);
            for (int i = 0; i < gutterSig.Length; i++) gutterSig[i] = null;
            Graphs.Configure(strip, plot);

            // The outlined button sits in the paged pool gutter, 6 px below its last note.
            GutterMove.Back = GutterAsk.Back = BillAsk.Back = AskCancel.Back = ui.P.Surface;
            Size gb = GutterMove.Preferred(ui);
            int gy = NoteTop(ui, StripsView.Paged, 1) + ui.Note.LineHeight + ui.Px(6);
            gy = Math.Min(gy, strip[StripsView.Paged].Bottom - gb.Height - ui.Px(6));
            gutterButton = billVisible ? Rectangle.Empty : new Rectangle(left, gy, gb.Width, gb.Height);

            ArrangeBill(ui);
            PlaceMoveButtons(ui);
            ResetBillSignatures();
            Invalidate(true);
        }

        void ArrangeBill(Ui ui)
        {
            if (!billVisible)
            {
                Place(CopyLink, Rectangle.Empty, false);
                billButton = Rectangle.Empty;
                Place(ScheduleLink, Rectangle.Empty, false);
                Place(TagsLink, Rectangle.Empty, false);
                Place(WorkaroundLink, Rectangle.Empty, false);
                partsShown = tagsShown = leakShown = false;
                tagRows = 0;
                return;
            }
            bx = bill.Left + ui.Px(24);
            bw = bill.Width - 2 * ui.Px(24);
            int right = bx + bw;
            int y = ui.Px(18);
            yTitle = y;
            Size cl = CopyLink.Preferred(ui);
            CopyLink.Back = ui.P.Surface;
            int titleBase = ui.Title.Baseline(yTitle);
            Place(CopyLink, new Rectangle(right - cl.Width, titleBase - CopyLink.BaselineOffset(ui), cl.Width, cl.Height), true);
            y += ui.Title.LineHeight;
            yHero = y;
            y += ui.Hero.LineHeight + ui.Px(4);
            ySentence = y;
            // Laid out with the widest amount, so the parts below never move with the value.
            sentenceLines = Sentence(ui, "88.8 GB").LineCount(bw);
            y += sentenceLines * ui.Body.LineHeight + ui.Px(14);
            yLedger = y;
            ledgerRowH = ui.Body.LineHeight + 2 * ui.Px(9);
            y += 4 * ledgerRowH + 3 * ui.Hair + ui.Hair + 3 * ui.Hair;   // rules between, ink above total, double below
            y += ui.Px(16);
            yMeterLabel = y;
            y += ui.Body.LineHeight + ui.Px(6);
            yMeter = y;
            y += ui.Px(6) + ui.Px(14);
            yButton = y;
            BillMove.Back = ui.P.Surface;
            Size mb = BillMove.PreferredWithRing(ui);
            billButton = new Rectangle(bx, yButton, mb.Width, mb.Height);
            y += mb.Height + ui.Px(8);
            yLine1 = y;
            yLine2 = yLine1 + ui.Note.LineHeight + ui.Px(4);
            yLine3 = yLine2 + ui.Note.LineHeight + ui.Px(4);
            y = yLine3 + ui.Note.LineHeight;

            // Part 7: where memory in use goes, shown only whole; the parts after it need it shown.
            int bottomLimit = Height - ui.Px(28);
            partsRowH = ui.Body.LineHeight + 2 * ui.Px(5);
            yParts = y + ui.Px(26);
            int partsEnd = PartsRowsTop + MemoryParts.RowCount * partsRowH + (MemoryParts.RowCount - 1) * ui.Hair;
            partsShown = partsEnd <= bottomLimit;
            if (partsShown) y = partsEnd;

            tagRowH = ui.Px(6) + ui.Body.LineHeight + ui.Note.LineHeight + ui.Px(5) + ui.Px(4) + ui.Px(6) + ui.Hair;
            yTagsHead = y + ui.Px(26);
            int rowsTop = yTagsHead + ui.Semi.LineHeight;
            int linkH = ui.Px(6) + ui.Body.LineHeight;
            int fit = (bottomLimit - rowsTop - linkH) / tagRowH;
            tagRows = partsShown ? Math.Max(0, Math.Min(6, fit)) : 0;
            tagsShown = tagRows >= 2;
            if (tagsShown)
            {
                yTagsLink = rowsTop + tagRows * tagRowH + ui.Px(6);
                Size tl = TagsLink.Preferred(ui);
                TagsLink.Back = ui.P.Surface;
                Place(TagsLink, new Rectangle(bx, yTagsLink, tl.Width, tl.Height), true);
                y = yTagsLink + ui.Body.LineHeight;
            }
            else Place(TagsLink, Rectangle.Empty, false);

            yLeakHead = y + ui.Px(26);
            yLeakLedger = yLeakHead + ui.Semi.LineHeight;
            int leakRowH = ui.Body.LineHeight + 2 * ui.Px(9);
            yWork = yLeakLedger + 3 * leakRowH + 2 * ui.Hair + ui.Px(8);
            fixLines = string.IsNullOrEmpty(app.FixLine) ? 0 : Math.Min(2, FixRich(ui).LineCount(bw));
            leakShown = tagsShown && tagRows == 6 && LeakBottom <= bottomLimit;
            PlaceWorkaroundLink(ui);
        }

        // "Workaround settings" follows the words before it. On and off share one place, so the
        // link does not move when the workaround is switched.
        void PlaceWorkaroundLink(Ui ui)
        {
            if (!leakShown)
            {
                Place(WorkaroundLink, Rectangle.Empty, false);
                return;
            }
            WorkaroundLink.FaceOverride = ui.Note;
            WorkaroundLink.Back = ui.P.Surface;
            Size wl = WorkaroundLink.Preferred(ui);
            int words = Math.Max(ui.Note.Width("Workaround off."), ui.Note.Width(WorkText()));
            Place(WorkaroundLink, new Rectangle(bx + words + ui.Px(6), yWork, wl.Width, wl.Height), true);
        }

        // The move buttons, or while a move by hand asks first (spec 6) "Move anyway" and "Cancel"
        // in their place; the schedule link gives way to the question in the bill pane.
        void PlaceMoveButtons(Ui ui)
        {
            bool askGutter = AskInGutter, askBill = AskInBill;
            Place(GutterMove, gutterButton, !billVisible && !askGutter);
            Place(BillMove, billButton, billVisible && !askBill);
            Size ga = GutterAsk.Preferred(ui), ba = BillAsk.Preferred(ui), ca = AskCancel.Preferred(ui);
            Place(GutterAsk, new Rectangle(gutterButton.Left, gutterButton.Top, ga.Width, gutterButton.Height), askGutter);
            Place(BillAsk, new Rectangle(billButton.Left, billButton.Top, ba.Width, billButton.Height), askBill);
            Rectangle cancel = Rectangle.Empty;
            if (askGutter) cancel = new Rectangle(gutterButton.Left + ga.Width + Px(8), gutterButton.Top, ca.Width, gutterButton.Height);
            if (askBill) cancel = new Rectangle(billButton.Left + ba.Width + Px(8), billButton.Top, ca.Width, billButton.Height);
            Place(AskCancel, cancel, askGutter || askBill);
            if (askBill) Place(ScheduleLink, Rectangle.Empty, false);
            else PlaceScheduleLink(ui);
        }

        // "Change the schedule" follows the schedule line when it fits there, else takes the next line.
        void PlaceScheduleLink(Ui ui)
        {
            if (!billVisible) return;
            ScheduleLink.FaceOverride = ui.Note;
            ScheduleLink.Back = ui.P.Surface;
            Size sl = ScheduleLink.Preferred(ui);
            bool hasLast = app.LastRun != null;
            int lineY = hasLast ? yLine2 : yLine1;
            int x = bx + ui.Note.Width(ScheduleText()) + ui.Note.Width(" ");
            if (x + sl.Width > bx + bw)
            {
                x = bx;
                lineY = hasLast ? yLine3 : yLine2;
            }
            Place(ScheduleLink, new Rectangle(x, lineY, sl.Width, sl.Height), true);
        }

        // The question of a move by hand that asks first, in the bill pane (5.7, part 6).
        Rich AskRich(Ui ui, string text)
        {
            return Rich.Get(text, ui.Body, ui.P.Ink, ui.Fig14, ui.P.Ink);
        }

        Rich FixRich(Ui ui)
        {
            return Rich.Get(app.FixLine, ui.Note, ui.P.Ink3, ui.FigNote, ui.P.Ink2);
        }

        int PartsRowsTop { get { return yParts + U.Semi.LineHeight; } }

        int PartsRowTop(int r) { return PartsRowsTop + r * (partsRowH + U.Hair); }

        int LeakBottom
        {
            get { return yWork + U.Note.LineHeight + (fixLines > 0 ? U.Px(4) + fixLines * U.Note.LineHeight : 0); }
        }

        Rich Sentence(Ui ui, string amount)
        {
            return Rich.Get("Memory held by Windows and its drivers. " + amount + " of it is in RAM.", ui.Body, ui.P.Ink2, ui.Fig14, ui.P.Ink);
        }

        string ScheduleText()
        {
            DateTime now = app.Now;
            return Words.BillSchedule(app.TaskActive && app.Auto.On, app.Auto, app.NextRun, now);
        }

        // --- per tick -------------------------------------------------------------------------

        public override void OnTick()
        {
            if (Graphs.UpdateScales()) Invalidate(true);
            else
            {
                Graphs.Invalidate();
                // Only the gutter lines whose words or figures changed.
                int idx = Graphs.DisplayIndex();
                Ui ui = U;
                for (int i = 0; i < Count; i++)
                {
                    for (int k = 0; k < Lines; k++)
                    {
                        string s = LineSignature(i, k, idx);
                        if (s == gutterSig[i * Lines + k]) continue;
                        gutterSig[i * Lines + k] = s;
                        Invalidate(LineRect(ui, i, k));
                    }
                }
            }
            if (billVisible) BillTick();
        }

        public override void SyncState()
        {
            if (Stats.On) Stats.SyncStates++;
            Ui ui = U;
            if (ui == null) return;
            bool busy = app.MovePending;
            GutterMove.Busy = busy;
            BillMove.Busy = busy;
            if (!IsCurrent)
            {
                stale = true;
                return;
            }
            stale = false;
            PlaceMoveButtons(ui);
            if (billVisible) PlaceWorkaroundLink(ui);
            // Each part repaints only if one of its strings changed.
            if (billVisible) BillTick();
        }

        void UpdateMeter()
        {
            int i = app.History.Count - 1;
            if (i < 0) return;
            double paged = app.History.Value(History.SPaged, i), res = app.History.Value(History.SResident, i);
            double share = paged > 0 && !double.IsNaN(res) ? Math.Max(0, Math.Min(1, res / paged)) : 0;
            if (meterShare < 0) { meterShare = share; return; }
            double target = share;
            if (Math.Abs(target - meterShare) > 0.02 && !app.Skin.Anim.IsRunning(meterKey))
            {
                double from = meterShare;
                meterFrom = from;
                app.Skin.Anim.Run(meterKey, 600, delegate(double p)
                {
                    meterShare = from + (target - from) * p;
                    Invalidate(MeterRect);
                });
            }
            else if (!app.Skin.Anim.IsRunning(meterKey)) meterShare = target;
        }

        Rectangle MeterRect
        {
            get { return new Rectangle(bx, yMeter, bw, Px(6)); }
        }

        // Compares each part's painted strings with the last paint's and invalidates only what changed.
        readonly string[] sigLedger = new string[4], sigTagRow = new string[6], sigPartRow = new string[MemoryParts.RowCount];
        string sigHero = "", sigSentence = "", sigMeter = "", sigPartsHead = "";

        void ResetBillSignatures()
        {
            sigTop = sigRuns = sigTags = sigLeak = sigHero = sigSentence = sigMeter = sigPartsHead = "";
            for (int k = 0; k < sigLedger.Length; k++) sigLedger[k] = null;
            for (int k = 0; k < sigTagRow.Length; k++) sigTagRow[k] = null;
            for (int k = 0; k < sigPartRow.Length; k++) sigPartRow[k] = null;
        }

        void Part(ref string sig, string now, Rectangle r)
        {
            if (now == sig) return;
            sig = now;
            Invalidate(r);
        }

        void BillTick()
        {
            int i = app.History.Count - 1;
            if (i < 0) return;
            double paged = V(History.SPaged, i), res = V(History.SResident, i), np = V(History.SNonPaged, i);
            double kernel = paged + np;
            Part(ref sigHero, Fmt.Bytes(kernel), PartHero);
            Part(ref sigSentence, Fmt.Bytes(KernelInRam(res, np)), PartSentence);
            double[] amounts = { res, paged - res, np };
            for (int r = 0; r < 3; r++)
                Part(ref sigLedger[r], (kernel > 0 ? Fmt.Percent(amounts[r] / kernel * 100) : Fmt.Dash) + Fmt.Bytes(amounts[r]), LedgerRow(r));
            Part(ref sigLedger[3], Fmt.Bytes(kernel), LedgerRow(3));
            string meter = PagedInRamPercent(paged, res);
            if (meter != sigMeter) UpdateMeter();
            Part(ref sigMeter, meter, PartMeter);
            Part(ref sigRuns, AskInBill ? app.AskText : ScheduleText() + "|" + LastRunText(), PartRuns);
            if (partsShown)
            {
                MemoryParts mp = app.Parts;
                Part(ref sigPartsHead, Fmt.Bytes(mp.InUse), PartPartsHead);
                for (int r = 0; r < MemoryParts.RowCount; r++)
                    Part(ref sigPartRow[r], mp.Label(r) + "|" + Fmt.Bytes(mp.Amounts[r]) + "|" + PartShare(mp, r), PartsRowRect(r));
            }
            if (tagsShown)
            {
                long most = app.LargestShown(tagRows);
                for (int r = 0; r < tagRows && r < sigTagRow.Length; r++)
                {
                    string s = r < app.RowCount ? app.Rows[r].Key + " " + Fmt.Bytes(app.Rows[r].Bytes) + " " + TagSecond(app.Rows[r]) + " " +
                                                  AppState.ShareLength(app.Rows[r].Bytes, most, bw, Px(2)) : "";
                    Part(ref sigTagRow[r], s, TagRowRect(r));
                }
            }
            if (leakShown) Part(ref sigLeak, string.Join("|", LeakValues(i)) + WorkText(), PartLeak);
        }

        string LastRunText()
        {
            RunEntry e = app.LastRun;
            return e == null ? "" : Words.BillLastRun(e, app.Now);
        }

        double V(int series, int idx)
        {
            return idx < 0 ? double.NaN : app.History.Value(series, idx);
        }

        string LeakText(int idx)
        {
            double rate = V(History.STokReadout, idx);
            return double.IsNaN(rate) ? Fmt.Dash : Fmt.Rate(TokenRate.Display(rate));
        }

        // --- gutter geometry ----------------------------------------------------------------------

        int NameTop(int i) { return strip[i].Top + Px(6); }

        int ReadoutTop(Ui ui, int i) { return NameTop(i) + ui.Semi.LineHeight; }

        Face ReadoutFace(Ui ui, int i) { return i == StripsView.Paged ? ui.ReadoutBig : ui.Readout; }

        int NoteTop(Ui ui, int i, int k)
        {
            return ReadoutTop(ui, i) + ReadoutFace(ui, i).LineHeight + (k - 1) * ui.Note.LineHeight;
        }

        bool NoteFits(Ui ui, int i, int k)
        {
            return NoteTop(ui, i, k) + ui.Note.LineHeight <= strip[i].Bottom - ui.Hair;
        }

        // --- painting -------------------------------------------------------------------------

        protected override void PaintShapes(Graphics g, Rectangle clip)
        {
            Ui ui = U;
            int hair = ui.Hair;
            // Ledger rows: the bottom edge of each strip, in rule under the words and scale text
            // (under the plot the cache draws the baseline).
            for (int i = 0; i < Count; i++)
            {
                Rectangle s = strip[i];
                g.FillRectangle(ui.Rule, s.Left, s.Bottom - hair, plotLeft - s.Left, hair);
            }
            if (Dirty(clip, gutterCol))
            {
                int idx = Graphs.DisplayIndex();
                for (int i = 0; i < Count; i++) GutterShapes(g, ui, i, idx, LinesOn(ui, i, clip, false));
            }
            if (billVisible && Dirty(clip, bill)) BillShapes(g, ui, clip);
        }

        protected override void PaintText(Painter p, Rectangle clip)
        {
            Ui ui = U;
            int idx = Graphs.DisplayIndex();
            // A tick repaints the gutters only; text outside the update region is not drawn at all
            // (unless the strings are being recorded for Describe).
            bool all = p.Record != null;
            System.Diagnostics.Stopwatch sw = Stats.On ? System.Diagnostics.Stopwatch.StartNew() : null;
            for (int i = 0; i < Count; i++)
                if (all || Dirty(clip, strip[i])) GutterText(p, ui, i, idx, LinesOn(ui, i, clip, all));
            if (sw != null) { Stats.GutterMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }
            for (int i = 0; i < Count; i++)
                if (all || Dirty(clip, Rectangle.FromLTRB(gutterCol.Right, strip[i].Top, plotLeft, strip[i].Bottom)))
                    ScaleText(p, ui, i);
            if (all || Dirty(clip, axisRow)) AxisText(p, ui);
            if (sw != null) { Stats.ScaleMs += sw.Elapsed.TotalMilliseconds; sw.Restart(); }
            if (billVisible && (all || Dirty(clip, bill))) BillText(p, ui, clip, all);
            if (sw != null) Stats.BillMs += sw.Elapsed.TotalMilliseconds;
        }

        protected override void PaintOver(Graphics g, Rectangle clip)
        {
            Ui ui = U;
            if (Graphs.Focused && app.Skin.KeyboardCues) FocusRing.Draw(g, ui, Graphs.Bounds, 0);
        }

        // Keys (5.7): an area key is a 10 x 10 square, radius 2, 22% fill with a 1.5 px top line; a
        // line key is a 10 x 2 bar centred on the x-height of the text it names.
        void AreaKey(Graphics g, Ui ui, int x, int baseline, Face f)
        {
            int s = Px(10);
            int cy = baseline - (int)Math.Round(f.Ascent * 0.36);
            RectangleF r = new RectangleF(x, cy - s / 2f, s, s);
            Ui.FillRound(g, ui.Area1, r, Px(2));
            g.FillRectangle(ui.Series1, r.X + Px(1), r.Y, r.Width - 2 * Px(1), Math.Max(1, Px(1.5)));
        }

        void LineKey(Graphics g, Brush b, int x, int baseline, Face f)
        {
            int cy = baseline - (int)Math.Round(f.Ascent * 0.36);
            int t = Math.Max(2, Px(2));
            g.FillRectangle(b, x, cy - t / 2, Px(10), t);
        }

        int KeyIndent { get { return Px(16); } }

        // A gutter has five lines: the name (with the token leak's mark), the readout, and three
        // notes. Each is repainted only when its own strings change.
        public const int Lines = 5;

        // The Memory in use strip's third note shows from this much modified memory (5.7).
        public const double ModifiedNoteFrom = 1024.0 * 1024.0 * 1024.0;

        static string ModifiedNote(double modified)
        {
            return !double.IsNaN(modified) && modified >= ModifiedNoteFrom ? Words.Modified(modified) : "";
        }

        Rectangle LineRect(Ui ui, int i, int line)
        {
            int top, h;
            switch (line)
            {
                case 0: top = NameTop(i); h = ui.Semi.LineHeight; break;
                case 1: top = ReadoutTop(ui, i); h = ReadoutFace(ui, i).LineHeight; break;
                default: top = NoteTop(ui, i, line - 1); h = ui.Note.LineHeight; break;
            }
            return Rectangle.FromLTRB(gutterCol.Left, top, gutterCol.Right, Math.Min(top + h, strip[i].Bottom - ui.Hair));
        }

        bool[] LinesOn(Ui ui, int i, Rectangle clip, bool all)
        {
            bool[] on = new bool[Lines];
            for (int k = 0; k < Lines; k++) on[k] = all || Dirty(clip, LineRect(ui, i, k));
            return on;
        }

        // The token leak mark (5.7): -1 none yet, 0 not leaking, 1 slow leak, 2 leaking, and 3 for the
        // first 10 minutes after sign-in, when the readout is not judged ("Starting up").
        public const int StartingUpLevel = 3;

        int MarkLevel(int idx)
        {
            if (app.StartingUp) return StartingUpLevel;
            return TokenRate.Level(V(History.STokReadout, idx), V(History.STokAge, idx));
        }

        public static string MarkWord(int level)
        {
            switch (level)
            {
                case 2: return "Leaking";
                case 1: return "Slow leak";
                case StartingUpLevel: return "Starting up";
                default: return "Not leaking";
            }
        }

        // The strings each line of a strip's gutter paints; a change means a repaint of that line.
        string LineSignature(int i, int line, int idx)
        {
            switch (i * Lines + line)
            {
                case StripsView.Paged * Lines + 1: return Fmt.Bytes(V(History.SPaged, idx));
                case StripsView.Paged * Lines + 2: return Fmt.Bytes(V(History.SResident, idx));
                case StripsView.NonPaged * Lines + 1: return Fmt.Bytes(V(History.SNonPaged, idx));
                case StripsView.Token * Lines + 0: return MarkLevel(idx).ToString();
                case StripsView.Token * Lines + 1:
                    return LeakText(idx) + TokenRate.Provisional(V(History.STokReadout, idx), V(History.STokAge, idx));
                case StripsView.Token * Lines + 2: return Fmt.Rate(V(History.SProcStarts, idx));
                case StripsView.Token * Lines + 3: return Fmt.Count(V(History.STokHeld, idx));
                case StripsView.Memory * Lines + 1: return Fmt.Bytes(V(History.SInUse, idx));
                case StripsView.Memory * Lines + 2: return Fmt.Bytes(V(History.SAvail, idx));
                case StripsView.Memory * Lines + 3: return Fmt.Bytes(V(History.SCached, idx));
                case StripsView.Memory * Lines + 4: return ModifiedNote(V(History.SModified, idx));
                case StripsView.Commit * Lines + 1: return Fmt.Bytes(V(History.SCommit, idx)) + Fmt.Bytes(V(History.SCommitLimit, idx));
                case StripsView.Cpu * Lines + 1: return Fmt.Percent(V(History.SCpu, idx));
                case StripsView.Cpu * Lines + 2: return Fmt.Percent(V(History.SCpuKernel, idx));
            }
            return "";
        }

        void GutterShapes(Graphics g, Ui ui, int i, int idx, bool[] on)
        {
            int x = strip[i].Left;
            Face rf = ReadoutFace(ui, i);
            int rb = rf.Baseline(ReadoutTop(ui, i));
            int n1 = ui.Note.Baseline(NoteTop(ui, i, 1));
            switch (i)
            {
                case StripsView.Paged:
                    if (on[2] && NoteFits(ui, i, 1)) AreaKey(g, ui, x, n1, ui.Note);
                    break;
                case StripsView.Token:
                {
                    if (on[1]) LineKey(g, ui.Series2, x, rb, rf);
                    if (on[2] && NoteFits(ui, i, 1)) LineKey(g, ui.Series1, x, n1, ui.Note);
                    int level = MarkLevel(idx);
                    if (on[0] && level >= 0)
                    {
                        int nb = ui.Semi.Baseline(NameTop(i));
                        int mx = x + ui.Semi.Width("Token leak") + Px(10);
                        ui.StatusGlyph(g, level, mx, nb - ui.Note.Ascent * 0.36f, Px(12));
                    }
                    break;
                }
                case StripsView.Cpu:
                    if (on[2] && NoteFits(ui, i, 1)) AreaKey(g, ui, x, n1, ui.Note);
                    break;
            }
        }

        static readonly string[] names = { "Paged pool", "Non-paged pool", "Token leak", "Memory in use", "Commit", "CPU" };

        void GutterText(Painter p, Ui ui, int i, int idx, bool[] on)
        {
            Rectangle s = strip[i];
            int x = s.Left;
            int maxW = Px(GutterWidth) - Px(8);
            Color ink = ui.P.Ink, ink2 = ui.P.Ink2, ink3 = ui.P.Ink3;
            int nb = ui.Semi.Baseline(NameTop(i));
            if (on[0]) p.Text(names[i], ui.Semi, x, nb, ink);
            Face rf = ReadoutFace(ui, i);
            int rb = rf.Baseline(ReadoutTop(ui, i));
            switch (i)
            {
                case StripsView.Paged:
                    if (on[1]) p.Text(Fmt.Bytes(V(History.SPaged, idx)), rf, x, rb, ink);
                    if (on[2] && NoteFits(ui, i, 1))
                    {
                        string res = app.ResidentAvailable ? Fmt.Bytes(V(History.SResident, idx)) + " in RAM" : "In RAM not available";
                        Note(p, ui, res, x + KeyIndent, NoteBase(ui, i, 1), maxW - KeyIndent);
                    }
                    break;
                case StripsView.NonPaged:
                    if (on[1]) p.Text(Fmt.Bytes(V(History.SNonPaged, idx)), rf, x, rb, ink);
                    if (on[2] && NoteFits(ui, i, 1)) Note(p, ui, "always in RAM", x, NoteBase(ui, i, 1), maxW);
                    break;
                case StripsView.Token:
                {
                    double rate = V(History.STokReadout, idx);
                    int level = MarkLevel(idx);
                    if (on[0] && level >= 0)
                    {
                        string word = MarkWord(level);
                        int mx = x + ui.Semi.Width("Token leak") + Px(10) + Px(12) + Px(5);
                        p.Text(word, ui.Note, mx, nb, ink2);
                    }
                    // A dash for the first 20 s, never a negative number; secondary ink until the full
                    // 60 s comparison exists (70 s of history).
                    int rx = x + KeyIndent;
                    if (on[1])
                    {
                        bool provisional = TokenRate.Provisional(rate, V(History.STokAge, idx));
                        string leak = double.IsNaN(rate) ? Fmt.Dash : Fmt.Rate(TokenRate.Display(rate));
                        int lw = p.Text(leak, rf, rx, rb, provisional || double.IsNaN(rate) ? ink2 : ink);
                        if (!double.IsNaN(rate)) p.Text("per second", ui.Body, rx + lw + Px(6), rb, ink2);
                    }
                    if (on[2] && NoteFits(ui, i, 1))
                        Note(p, ui, Fmt.Rate(V(History.SProcStarts, idx)) + " process starts per second", rx, NoteBase(ui, i, 1), maxW - KeyIndent);
                    if (on[3] && NoteFits(ui, i, 2))
                        Note(p, ui, Fmt.Count(V(History.STokHeld, idx)) + " tokens held", x, NoteBase(ui, i, 2), maxW);
                    break;
                }
                case StripsView.Memory:
                {
                    if (on[1])
                    {
                        int vw = p.Text(Fmt.Bytes(V(History.SInUse, idx)), rf, x, rb, ink);
                        p.Text("of " + Fmt.Bytes(app.PhysTotalBytes), ui.Body, x + vw + Px(6), rb, ink2);
                    }
                    if (on[2] && NoteFits(ui, i, 1)) Note(p, ui, Fmt.Bytes(V(History.SAvail, idx)) + " available", x, NoteBase(ui, i, 1), maxW);
                    if (on[3] && NoteFits(ui, i, 2)) Note(p, ui, Fmt.Bytes(V(History.SCached, idx)) + " cached", x, NoteBase(ui, i, 2), maxW);
                    if (on[4] && NoteFits(ui, i, 3))
                    {
                        string modified = ModifiedNote(V(History.SModified, idx));
                        if (modified.Length > 0) Note(p, ui, modified, x, NoteBase(ui, i, 3), maxW);
                    }
                    break;
                }
                case StripsView.Commit:
                {
                    if (on[1])
                    {
                        int vw = p.Text(Fmt.Bytes(V(History.SCommit, idx)), rf, x, rb, ink);
                        p.Text("of " + Fmt.Bytes(V(History.SCommitLimit, idx)), ui.Body, x + vw + Px(6), rb, ink2);
                    }
                    break;
                }
                case StripsView.Cpu:
                    if (on[1]) p.Text(Fmt.Percent(V(History.SCpu, idx)), rf, x, rb, ink);
                    if (on[2] && NoteFits(ui, i, 1)) Note(p, ui, "kernel " + Fmt.Percent(V(History.SCpuKernel, idx)), x + KeyIndent, NoteBase(ui, i, 1), maxW - KeyIndent);
                    break;
            }
        }

        int NoteBase(Ui ui, int i, int k) { return ui.Note.Baseline(NoteTop(ui, i, k)); }

        // Notes: 12 px words in ink-3 with 12.5 px figures in ink-2.
        void Note(Painter p, Ui ui, string s, int x, int baseline, int maxW)
        {
            p.Mixed(Rich.Get(s, ui.Note, ui.P.Ink3, ui.FigNote, ui.P.Ink2), x, baseline);
        }

        void ScaleText(Painter p, Ui ui, int i)
        {
            Rectangle pl = plot[i], s = strip[i];
            Face f = ui.Axis11;
            int right = plotLeft - Px(8);
            string top, half;
            switch (i)
            {
                case StripsView.Token: top = Fmt.Count(Graphs.ScaleOf(i)); half = Fmt.Count(Graphs.ScaleOf(i) / 2); break;
                case StripsView.Cpu: top = "100%"; half = "50%"; break;
                default: top = Fmt.ScaleBytes(Graphs.ScaleOf(i)); half = Fmt.ScaleBytes(Graphs.ScaleOf(i) / 2); break;
            }
            int capHalf = (int)Math.Round(f.Ascent * 0.36);
            int minBase = s.Top + f.Ascent;
            int maxBase = s.Bottom - ui.Hair - f.Descent;
            int tb = Math.Max(minBase, pl.Top + capHalf);
            p.TextRight(top, f, right, tb, ui.P.Ink3);
            if (pl.Height >= Px(56))
            {
                int yHalf = pl.Bottom - (int)Math.Round(pl.Height * 0.5);
                p.TextRight(half, f, right, yHalf + capHalf, ui.P.Ink3);
            }
            p.TextRight("0", f, right, Math.Min(maxBase, pl.Bottom + capHalf), ui.P.Ink3);
        }

        void AxisText(Painter p, Ui ui)
        {
            Face f = ui.Axis11;
            string[] labels = Graphs.TickLabels();
            double step;
            int n = Graphs.TickCount(out step);
            int baseline = f.BaselineIn(axisRow.Top + Px(3), f.LineHeight);
            Color c = ui.P.Ink3;
            p.Text(labels[0], f, plotLeft, baseline, c);
            for (int k = 1; k < n; k++) p.TextCenter(labels[n - k], f, Graphs.TickX(k, step), baseline, c);
            p.TextRight("now", f, contentRight, baseline, c);
        }

        // --- bill pane ------------------------------------------------------------------------

        // The bill pane repaints by parts, each part (a ledger row, a tag row) only when one of its
        // own strings changed.
        Rectangle BillBand(int top, int bottom) { return Rectangle.FromLTRB(bill.Left + U.Hair, top, bill.Right, bottom); }
        Rectangle PartTitle { get { return BillBand(yTitle, yTitle + U.Title.LineHeight); } }
        Rectangle PartHero { get { return BillBand(yHero, yHero + U.Hero.LineHeight); } }
        Rectangle PartSentence { get { return BillBand(ySentence, ySentence + sentenceLines * U.Body.LineHeight); } }
        Rectangle LedgerRow(int r) { int y = yLedger + r * (ledgerRowH + U.Hair); return BillBand(y, y + ledgerRowH + 3 * U.Hair); }
        Rectangle PartMeter { get { return BillBand(yMeterLabel, yMeter + Px(6)); } }
        Rectangle PartRuns { get { return BillBand(yLine1, yLine3 + U.Note.LineHeight); } }
        Rectangle PartPartsHead { get { return partsShown ? BillBand(yParts, yParts + U.Semi.LineHeight) : Rectangle.Empty; } }
        Rectangle PartsRowRect(int r) { int y = PartsRowTop(r); return BillBand(y, y + partsRowH); }
        Rectangle PartTagsHead { get { return tagsShown ? BillBand(yTagsHead, yTagsHead + U.Semi.LineHeight) : Rectangle.Empty; } }
        Rectangle TagRowRect(int r) { int y = yTagsHead + U.Semi.LineHeight + r * tagRowH; return BillBand(y, y + tagRowH); }
        Rectangle PartLeak { get { return leakShown ? BillBand(yLeakHead, LeakBottom) : Rectangle.Empty; } }

        // For the timing harness: the parts as one rectangle (kept for its reflection).
        Rectangle PartTop { get { return BillBand(0, yButton); } }
        Rectangle PartTags { get { return tagsShown ? BillBand(yTagsHead, yTagsLink) : Rectangle.Empty; } }

        void BillShapes(Graphics g, Ui ui, Rectangle clip)
        {
            int hair = ui.Hair;
            g.FillRectangle(ui.Rule, bill.Left, clip.Top, hair, clip.Height);
            if (Dirty(clip, BillBand(yLedger, yLedger + 4 * (ledgerRowH + hair) + 3 * hair)))
            {
                // Ledger rules: between rows in rule, ink above the total, a double ink rule below it.
                int y = yLedger;
                for (int r = 0; r < 3; r++)
                {
                    y += ledgerRowH;
                    if (r < 2) g.FillRectangle(ui.Rule, bx, y, bw, hair);
                    else g.FillRectangle(ui.Ink, bx, y, bw, hair);
                    y += hair;
                }
                y += ledgerRowH;
                g.FillRectangle(ui.Ink, bx, y, bw, hair);
                g.FillRectangle(ui.Ink, bx, y + 2 * hair, bw, hair);
            }
            if (Dirty(clip, PartMeter))
            {
                Rectangle m = MeterRect;
                Ui.FillRound(g, ui.MeterTrack, m, Px(3));
                if (meterShare < 0) UpdateMeter();
                double share = meterShare < 0 ? 0 : meterShare;
                int fw = (int)Math.Round(m.Width * share);
                if (fw > 0) Ui.FillRound(g, ui.MeterFill, new RectangleF(m.X, m.Y, fw, m.Height), Px(3));
            }
            if (partsShown)
            {
                for (int r = 1; r < MemoryParts.RowCount; r++)
                    if (Dirty(clip, PartsRowRect(r))) g.FillRectangle(ui.Rule, bx, PartsRowTop(r) - hair, bw, hair);
            }
            if (tagsShown)
            {
                int rowsTop = yTagsHead + ui.Semi.LineHeight;
                long most = app.LargestShown(tagRows);
                for (int r = 0; r < tagRows; r++)
                {
                    if (!Dirty(clip, TagRowRect(r))) continue;
                    int ry = rowsTop + r * tagRowH;
                    if (r > 0) g.FillRectangle(ui.Rule, bx, ry, bw, hair);
                    if (r >= app.RowCount || most <= 0) continue;
                    int barY = ry + Px(6) + ui.Body.LineHeight + ui.Note.LineHeight + Px(5);
                    ShareBar(g, ui, bx, barY, AppState.ShareLength(app.Rows[r].Bytes, most, bw, Px(2)));
                }
            }
            if (leakShown && Dirty(clip, PartLeak))
            {
                int rowH = ui.Body.LineHeight + 2 * Px(9);
                for (int r = 1; r < 3; r++) g.FillRectangle(ui.Rule, bx, yLeakLedger + r * rowH + (r - 1) * hair, bw, hair);
            }
        }

        // A 4 px share bar in series-1: square at the left, 2 px corners at the right.
        public static void ShareBar(Graphics g, Ui ui, int x, int y, int len)
        {
            int h = ui.Px(4);
            int r = Math.Min(ui.Px(2), len);
            g.FillRectangle(ui.Series1, x, y, Math.Max(0, len - r), h);
            Ui.FillRound(g, ui.Series1, new RectangleF(x + len - 2 * r, y, 2 * r, h), r);
        }

        void BillText(Painter p, Ui ui, Rectangle clip, bool all)
        {
            int i = app.History.Count - 1;
            int right = bx + bw;
            Color ink = ui.P.Ink, ink2 = ui.P.Ink2, ink3 = ui.P.Ink3;
            double paged = V(History.SPaged, i), res = V(History.SResident, i), np = V(History.SNonPaged, i);
            double kernel = paged + np;
            if (all || Dirty(clip, PartTitle)) p.Text("Kernel pool", ui.Title, bx, ui.Title.Baseline(yTitle), ink);
            if (all || Dirty(clip, PartHero)) p.Text(Fmt.Bytes(kernel), ui.Hero, bx - Px(2), ui.Hero.Baseline(yHero), ink);
            if (all || Dirty(clip, PartSentence))
                p.Paragraph(Sentence(ui, Fmt.Bytes(KernelInRam(res, np))), bx, ySentence, bw, ui.Body.LineHeight, sentenceLines + 1);
            string[] labels = { "Paged pool, in RAM", "Paged pool, not in RAM", "Non-paged pool" };
            double[] amounts = { res, paged - res, np };
            for (int r = 0; r < 4; r++)
            {
                if (!all && !Dirty(clip, LedgerRow(r))) continue;
                int b = ui.Body.BaselineIn(yLedger + r * (ledgerRowH + ui.Hair), ledgerRowH);
                if (r < 3)
                {
                    p.Text(labels[r], ui.Body, bx, b, ink);
                    p.TextRight(kernel > 0 ? Fmt.Percent(amounts[r] / kernel * 100) : Fmt.Dash, ui.Fig12, right - Px(96), b, ink3);
                    p.TextRight(Fmt.Bytes(amounts[r]), ui.Amount, right, b, ink);
                }
                else
                {
                    p.Text("Total", ui.Semi, bx, b, ink);
                    p.TextRight(Fmt.Bytes(kernel), ui.Total, right, b, ink);
                }
            }
            if (all || Dirty(clip, PartMeter))
                p.Mixed(Rich.Get("Paged pool in RAM " + PagedInRamPercent(paged, res), ui.Body, ink2, ui.Fig14, ink), bx, ui.Body.Baseline(yMeterLabel));
            if (all || Dirty(clip, PartRuns))
            {
                if (AskInBill) p.Paragraph(AskRich(ui, app.AskText), bx, yLine1, bw, ui.Body.LineHeight, 3);
                else
                {
                    bool hasLast = app.LastRun != null;
                    if (hasLast) NoteLine(p, ui, LastRunText(), bx, yLine1, bw);
                    NoteLine(p, ui, ScheduleText(), bx, hasLast ? yLine2 : yLine1, bw);
                }
            }
            if (partsShown) PartsText(p, ui, clip, all);
            if (tagsShown)
            {
                if (all || Dirty(clip, PartTagsHead)) p.Text("Largest pool tags", ui.Semi, bx, ui.Semi.Baseline(yTagsHead), ink);
                int rowsTop = yTagsHead + ui.Semi.LineHeight;
                for (int r = 0; r < tagRows && r < app.RowCount; r++)
                {
                    if (!all && !Dirty(clip, TagRowRect(r))) continue;
                    TagRow row = app.Rows[r];
                    int ry = rowsTop + r * tagRowH + Px(6);
                    int b1 = ui.Body.Baseline(ry);
                    string size = Fmt.Bytes(row.Bytes);
                    int sw = ui.Fig14.Width(size);
                    p.TextFit(TagWhat(row.Key), ui.Body, bx, b1, bw - sw - Px(12), ink);
                    p.TextRight(size, ui.Fig14, right, b1, ink);
                    NoteLine(p, ui, TagSecond(row), bx, ry + ui.Body.LineHeight, bw);
                }
            }
            if (leakShown && (all || Dirty(clip, PartLeak)))
            {
                p.Text("Token leak", ui.Semi, bx, ui.Semi.Baseline(yLeakHead), ink);
                int rowH = ui.Body.LineHeight + 2 * Px(9);
                string[] l2 = { "Tokens leaked", "Process starts", "Tokens held" };
                string[] v2 = LeakValues(i);
                for (int r = 0; r < 3; r++)
                {
                    int b = ui.Body.BaselineIn(yLeakLedger + r * (rowH + ui.Hair), rowH);
                    p.Text(l2[r], ui.Body, bx, b, ink);
                    Rich rv = RightRich(ui, v2[r]);
                    p.Mixed(rv, right - rv.Width(), b);
                }
                p.Text(WorkText(), ui.Note, bx, ui.Note.Baseline(yWork), ink3);
                if (fixLines > 0) p.Paragraph(FixRich(ui), bx, yWork + ui.Note.LineHeight + Px(4), bw, ui.Note.LineHeight, fixLines);
            }
        }

        // Part 7: a heading with memory in use at its last refresh, then eight compact ledger rows.
        void PartsText(Painter p, Ui ui, Rectangle clip, bool all)
        {
            MemoryParts mp = app.Parts;
            int right = bx + bw;
            Color ink = ui.P.Ink, ink3 = ui.P.Ink3;
            if (all || Dirty(clip, PartPartsHead))
            {
                int hb = ui.Semi.Baseline(yParts);
                p.Text("Memory in use", ui.Semi, bx, hb, ink);
                p.TextRight(Fmt.Bytes(mp.InUse), ui.Fig14, right, hb, ink);
            }
            int shareRight = right - Px(96);
            int labelW = shareRight - ui.Fig12.Width("100%") - Px(12) - bx;
            for (int r = 0; r < MemoryParts.RowCount; r++)
            {
                if (!all && !Dirty(clip, PartsRowRect(r))) continue;
                int b = ui.Body.BaselineIn(PartsRowTop(r), partsRowH);
                p.TextFit(mp.Label(r), ui.Body, bx, b, labelW, ink);
                p.TextRight(PartShare(mp, r), ui.Fig12, shareRight, b, ink3);
                p.TextRight(Fmt.Bytes(mp.Amounts[r]), ui.Fig14, right, b, ink);
            }
        }

        static string PartShare(MemoryParts mp, int r)
        {
            double a = mp.Amounts[r];
            return mp.InUse > 0 && !double.IsNaN(a) ? Fmt.Percent(a / mp.InUse * 100) : Fmt.Dash;
        }

        // Kernel pool in RAM (spec 4): the paged pool's part in RAM plus all of the non-paged pool.
        public static double KernelInRam(double pagedResident, double nonPaged)
        {
            return pagedResident + nonPaged;
        }

        static string PagedInRamPercent(double paged, double res)
        {
            return paged > 0 ? Fmt.Percent(res / paged * 100) : Fmt.Dash;
        }

        static string TagWhat(uint key)
        {
            string what = Tags.Describe(key);
            return string.IsNullOrEmpty(what) ? Tags.Name(key).TrimEnd() : what;
        }

        static string TagSecond(TagRow row)
        {
            string second = Tags.Name(row.Key).TrimEnd() + ", " + (row.Pool == 0 ? "paged" : "non-paged");
            if (Math.Round(row.ChangePerMinute) != 0) second += ", " + Fmt.Change(row.ChangePerMinute) + " objects per minute";
            return second;
        }

        string[] LeakValues(int i)
        {
            string leak = LeakText(i);
            return new string[] { leak == Fmt.Dash ? leak : leak + " per second", Fmt.Rate(V(History.SProcStarts, i)) + " per second",
                                  Fmt.Count(V(History.STokHeld, i)) };
        }

        string WorkText()
        {
            return !app.FltKnown ? "Workaround state unknown." : (app.FltLive == 0 ? "Workaround on." : "Workaround off.");
        }

        Rich RightRich(Ui ui, string s)
        {
            return Rich.Get(s, ui.Body, ui.P.Ink2, ui.Amount, ui.P.Ink);
        }

        void NoteLine(Painter p, Ui ui, string s, int x, int top, int width)
        {
            Rich r = Rich.Get(Painter.Fit(s, ui.Note, width), ui.Note, ui.P.Ink3, ui.FigNote, ui.P.Ink2);
            p.Mixed(r, x, ui.Note.Baseline(top));
        }

        public override string Overflow()
        {
            Ui ui = U;
            string bad = "";
            int g = Px(GutterWidth) - Px(8);
            Rich starts = Rich.Get("888 process starts per second", ui.Note, ui.P.Ink3, ui.FigNote, ui.P.Ink2);
            Rich held = Rich.Get("88,888,888 tokens held", ui.Note, ui.P.Ink3, ui.FigNote, ui.P.Ink2);
            int widestWord = 0;
            for (int l = 0; l <= StartingUpLevel; l++) widestWord = Math.Max(widestWord, ui.Note.Width(MarkWord(l)));
            Rich modified = Rich.Get(Words.Modified(88.8 * ModifiedNoteFrom), ui.Note, ui.P.Ink3, ui.FigNote, ui.P.Ink2);
            int[] w = { ui.ReadoutBig.Width("88.8 GB"), ui.Semi.Width("Token leak") + Px(10) + Px(12) + Px(5) + widestWord,
                        KeyIndent + ui.Readout.Width("88.8") + Px(6) + ui.Body.Width("per second"), KeyIndent + starts.Width(), held.Width(),
                        ui.Readout.Width("88.8 GB") + Px(6) + ui.Body.Width("of 88.8 GB"), GutterMove.Preferred(ui).Width, modified.Width(),
                        GutterAsk.Preferred(ui).Width + Px(8) + AskCancel.Preferred(ui).Width };
            string[] what = { "paged readout", "token name and mark", "token readout", "process starts", "tokens held", "memory readout", "button",
                              "modified note", "move anyway and cancel" };
            for (int k = 0; k < w.Length; k++) if (w[k] > g) bad += what[k] + " " + w[k] + ">" + g + "; ";
            if (ui.Axis11.Width("88.8 GB") > Px(ScaleWidth)) bad += "scale text; ";
            for (int i = 1; i < Count; i++) if (strip[i].Height < Px(72)) bad += "strip " + i + " is " + strip[i].Height + " high; ";
            if (axisRow.Bottom > Height - Px(26)) bad += "time axis below the pane's padding; ";
            if (!billVisible && GutterMove.Bottom > strip[StripsView.Paged].Bottom) bad += "gutter button below its strip; ";
            if (billVisible && yLine3 + ui.Note.LineHeight > Height - Px(28)) bad += "bill parts 1 to 6 do not fit; ";
            if (billVisible && tagsShown && yTagsLink + ui.Body.LineHeight > Height - Px(28)) bad += "tag rows do not fit; ";
            if (billVisible && leakShown && LeakBottom > Height - Px(28)) bad += "token leak part does not fit; ";
            // The question (spec 6) with the widest amount: three lines at most in the bill pane, in
            // the room of the three note lines; one status line in the strips pane.
            string question = Words.AskLittleInRam(888.8 * 1024 * 1024);
            if (billVisible)
            {
                int lines = AskRich(ui, question).LineCount(bw);
                if (lines > 3 || lines * ui.Body.LineHeight > yLine3 + ui.Note.LineHeight - yLine1) bad += "the question takes " + lines + " lines; ";
                if (BillAsk.Preferred(ui).Width + Px(8) + AskCancel.Preferred(ui).Width > bw) bad += "move anyway and cancel in the bill pane; ";
            }
            else
            {
                int room = StatusRoom(false);
                if (ui.Note.Width(question) > room) bad += "the question does not fit the status line (" + ui.Note.Width(question) + " > " + room + "); ";
            }
            return bad;
        }

        public override string LayoutSignature()
        {
            return base.LayoutSignature() + " " + Graphs.LayoutSignature() + " bill " + bill + " parts " + partsShown + " tags " + tagRows + " leak " + leakShown;
        }
    }
}
