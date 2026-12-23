// --selftest: checks the live data sources against documented APIs and the pure logic against
// known answers. Each line is "PASS name" or "FAIL name: detail".
using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PoolWatch
{
    internal static unsafe class SelfTest
    {
        static StringBuilder sb;
        static int failures;
        static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-US");
        const double GB = 1024.0 * 1024 * 1024, MB = 1024.0 * 1024;

        public static int Run(string file)
        {
            sb = new StringBuilder();
            failures = 0;
            Guard("live_sources", LiveChecks);
            Guard("unit_checks", UnitChecks);
            Guard("layout_checks", LayoutChecks);
            Guard("plot_cache", CacheChecks);
            Guard("figure_checks", FigureChecks);
            Guard("bill_checks", BillChecks);
            Guard("v21_live_checks", V21LiveChecks);
            Guard("v21_render_checks", V21RenderChecks);
            Guard("share_bar_checks", ShareBarChecks);
            Guard("workaround_link_checks", WorkaroundLinkChecks);
            Guard("focus_gate_checks", FocusGateChecks);
            Guard("activation_call_checks", ActivationCallChecks);
            Guard("marker_word_checks", MarkerWordChecks);
            Guard("tray_checks", TrayChecks);
            Guard("keep_checks", KeepChecks);
            Guard("flt_checks", FltChecks);
            Guard("held_off_checks", HeldOffChecks);
            Guard("auto_checks", AutoTests.Run);
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            return failures == 0 ? 0 : 1;
        }

        static void Guard(string name, Action a)
        {
            try { a(); }
            catch (Exception ex) { Check(name, false, ex.GetType().Name + ": " + ex.Message); }
        }

        internal static void Check(string name, bool ok, string detail)
        {
            if (ok) sb.Append("PASS ").Append(name).Append("\r\n");
            else
            {
                failures++;
                sb.Append("FAIL ").Append(name).Append(": ").Append(detail).Append("\r\n");
            }
        }

        static string I(double v) { return v.ToString("0.####", CultureInfo.InvariantCulture); }

        // --- live data sources --------------------------------------------------------------------

        static void LiveChecks()
        {
            using (Sampler s = new Sampler())
            {
                Check("startup_check_resident_available", s.ResidentAvailable, s.StartupCheck);
                Check("gdiplus_count_based_drawing", GdiPlus.FastPathAvailable, "internal NativeGraphics/NativePen/NativeBrush not found; drawing allocates per frame");

                // Class 2 against GetPerformanceInfo, read back to back.
                bool gpi = s.RefreshGpi();
                bool perf = s.QueryPerf();
                Check("class2_query", perf, "status 0x" + s.PerfStatus.ToString("X8") + " length 0x" + s.PerfLength.ToString("X"));
                Check("getperformanceinfo", gpi, "GetPerformanceInfo failed");
                if (perf && gpi)
                {
                    Offset("offset_0x2C_available_vs_PhysicalAvailable", s.PerfField(Sampler.OffAvailable), s.GpiField(Native.PiPhysicalAvailable), 0.02);
                    Offset("offset_0x30_committed_vs_CommitTotal", s.PerfField(Sampler.OffCommitted), s.GpiField(Native.PiCommitTotal), 0.02);
                    Offset("offset_0x34_commit_limit_vs_CommitLimit", s.PerfField(Sampler.OffCommitLimit), s.GpiField(Native.PiCommitLimit), 0.02);
                    Offset("offset_0x70_paged_pool_vs_KernelPaged", s.PerfField(Sampler.OffPagedPool), s.GpiField(Native.PiKernelPaged), 0.02);
                    Offset("offset_0x74_nonpaged_pool_vs_KernelNonpaged", s.PerfField(Sampler.OffNonPagedPool), s.GpiField(Native.PiKernelNonpaged), 0.02);
                    long resident = s.PerfField(Sampler.OffPagedResident), paged = s.PerfField(Sampler.OffPagedPool);
                    Check("offset_0xA8_paged_resident_within_paged_pool", resident > 0 && resident <= paged,
                          "resident pages " + resident + ", paged pool pages " + paged);
                    Check("page_size_4096", s.PageSize == 4096, "page size " + s.PageSize);
                }

                // Class 80: zero + free + standby should equal the available count.
                bool ml = s.QueryMemList();
                s.QueryPerf();
                Check("class80_query", ml, "status 0x" + s.MemListStatus.ToString("X8") + " length 0x" + s.MemListLength.ToString("X"));
                if (ml)
                {
                    long standby = 0;
                    for (int i = 0; i < 8; i++) standby += s.MemListField(40 + i * 8);
                    long sum = s.MemListField(0) + s.MemListField(8) + standby;
                    long avail = s.PerfField(Sampler.OffAvailable);
                    double d = Sampler.Mismatch(sum, avail);
                    Check("class80_zero_free_standby_vs_available", d <= 0.03,
                          "zero+free+standby " + sum + " pages, available " + avail + " pages, " + I(d * 100) + "% apart");
                }

                // Class 22 (as left by the last Sample()).
                s.Sample();
                bool tagsOk = s.TagStatus == 0 && s.TagEntryCount > 100 && 8 + s.TagEntryCount * 40 <= s.TagLength;
                Check("class22_parse", tagsOk, "status 0x" + s.TagStatus.ToString("X8") + " entries " + s.TagEntryCount + " length " + s.TagLength);
                Check("class22_toke_and_proc_present", s.TokeFound && s.ProcFound, "Toke " + s.TokeFound + ", Proc " + s.ProcFound);
                if (tagsOk)
                {
                    double pagedSum = 0, nonSum = 0;
                    for (int i = 0; i < s.TagEntryCount; i++)
                    {
                        pagedSum += s.PagedBytes(i);
                        nonSum += s.NonPagedBytes(i);
                    }
                    double paged = s.Current.PagedBytes, non = s.Current.NonPagedBytes;
                    // Tags count the bytes handed out, the pool sizes whole pages; how full the pages
                    // are varies (58% to 75% seen). A wrong structure or unit is off by far more.
                    double dp = pagedSum / paged, dn = nonSum / non;
                    Check("class22_paged_bytes_20_to_105pct_of_paged_pool", dp >= 0.2 && dp <= 1.05,
                          "tags " + I(pagedSum / GB) + " GB, pool " + I(paged / GB) + " GB, " + I(dp * 100) + "%");
                    Check("class22_nonpaged_bytes_20_to_105pct_of_nonpaged_pool", dn >= 0.2 && dn <= 1.05,
                          "tags " + I(nonSum / GB) + " GB, pool " + I(non / GB) + " GB, " + I(dn * 100) + "%");
                }

                // A second sample has every derived value.
                Thread.Sleep(300);
                s.Sample();
                Sample c = s.Current;
                bool cpuOk = !double.IsNaN(c.CpuTotalPct) && c.CpuTotalPct >= 0 && c.CpuTotalPct <= 100 &&
                             !double.IsNaN(c.CpuKernelPct) && c.CpuKernelPct >= 0 && c.CpuKernelPct <= c.CpuTotalPct + 1e-9;
                Check("sampler_cpu_percentages", cpuOk, "total " + I(c.CpuTotalPct) + ", kernel " + I(c.CpuKernelPct));
                // Under 20 s of history the leak rate has no value yet (spec 4).
                Check("sampler_rates_present", !double.IsNaN(c.ProcessStartsPerSec) && c.ProcessStartsPerSec >= 0 && c.TokensHeld > 0 &&
                      double.IsNaN(c.TokensLeakedReadout) && double.IsNaN(c.TokensLeakedGraph),
                      "process starts " + I(c.ProcessStartsPerSec) + ", tokens held " + I(c.TokensHeld) + ", leak readout " + I(c.TokensLeakedReadout));
                Check("sampler_memory_values", c.InUseBytes > 0 && c.AvailableBytes > 0 && c.CachedBytes >= 0 && c.CommitBytes > 0 && c.CommitLimitBytes >= c.CommitBytes,
                      "in use " + I(c.InUseBytes) + ", available " + I(c.AvailableBytes) + ", cached " + I(c.CachedBytes));
            }
        }

        static void Offset(string name, long a, long b, double tolerance)
        {
            double d = Sampler.Mismatch(a, b);
            Check(name, d <= tolerance, "class 2 says " + a + " pages, GetPerformanceInfo " + b + " pages, " + I(d * 100) + "% apart");
        }

        // --- pure logic ---------------------------------------------------------------------------

        static void UnitChecks()
        {
            // Wrapping 32-bit counters.
            bool wrap = Tags.Delta(5u, 0xFFFFFFFEu) == 7u && Tags.Outstanding(3u, 0xFFFFFFFFu) == 4u &&
                        Tags.Delta(100u, 40u) == 60u && Tags.Outstanding(0u, 0u) == 0u;
            Check("uint_wrap", wrap, "Delta(5, 0xFFFFFFFE) = " + Tags.Delta(5u, 0xFFFFFFFEu) + ", Outstanding(3, 0xFFFFFFFF) = " + Tags.Outstanding(3u, 0xFFFFFFFFu));

            // Scale rounding.
            // Steps 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8.
            double[] inV = { 0.7, 1, 1.01, 1.3, 2.2, 2.6, 3.5, 4.5, 5.5, 7, 9, 11, 0.03, 120 };
            double[] outV = { 0.8, 1, 1.2, 1.5, 2.5, 3, 4, 5, 6, 8, 10, 12, 0.03, 120 };
            string bad = "";
            for (int i = 0; i < inV.Length; i++)
            {
                double r = NiceScale.Ceil(inV[i]);
                if (Math.Abs(r - outV[i]) > 1e-9 * outV[i]) bad += " Ceil(" + I(inV[i]) + ")=" + I(r);
            }
            Check("scale_rounding_steps", bad.Length == 0, bad.Trim());
            // The scale is the smallest step at least 10% above the visible maximum.
            double[] inA = { 11.1, 5.8, 20, 9, 100 };
            double[] outA = { 15, 8, 25, 10, 120 };
            bad = "";
            for (int i = 0; i < inA.Length; i++)
            {
                double r = NiceScale.Above(inA[i]);
                if (Math.Abs(r - outA[i]) > 1e-9 * outA[i]) bad += " Above(" + I(inA[i]) + ")=" + I(r);
            }
            Check("scale_10pct_headroom", bad.Length == 0, bad.Trim());
            double[] inB = { 11.1 * GB, 5.8 * GB, 874 * MB, 2.31 * GB, 300 * MB, 61.6 * GB, 950 * MB };
            double[] outB = { 15 * GB, 8 * GB, 1 * GB, 3 * GB, 400 * MB, 80 * GB, 1.2 * GB };
            bad = "";
            for (int i = 0; i < inB.Length; i++)
            {
                double r = NiceScale.AboveBytes(inB[i]);
                if (Math.Abs(r - outB[i]) > 1) bad += " " + Fmt.Bytes(inB[i], En, false) + "->" + Fmt.Bytes(r, En, true);
            }
            Check("scale_rounding_bytes_11.1GB_on_15GB_5.8GB_on_8GB", bad.Length == 0, bad.Trim());
            bool hyst = NiceScale.Update(15, 14, NiceScale.Above(14)) == 20 &&
                        NiceScale.Update(15, 12, NiceScale.Above(12)) == 15 &&
                        NiceScale.Update(15, 8.9, NiceScale.Above(8.9)) == 10 &&
                        NiceScale.Update(15, 9.1, NiceScale.Above(9.1)) == 15 &&
                        NiceScale.Update(0, 3, NiceScale.Above(3)) == 4;
            Check("scale_grow_now_shrink_below_60pct", hyst, "hysteresis rule gave an unexpected scale");

            // Formatting examples from spec 5.6.
            Expect("format_bytes_874_MB", Fmt.Bytes(874 * MB, En, false), "874 MB");
            Expect("format_bytes_2.31_GB", Fmt.Bytes(2.31 * GB, En, false), "2.31 GB");
            Expect("format_bytes_11.1_GB", Fmt.Bytes(11.1 * GB, En, false), "11.1 GB");
            Expect("format_bytes_61.6_GB", Fmt.Bytes(61.6 * GB, En, false), "61.6 GB");
            Expect("format_bytes_no_1000_MB", Fmt.Bytes(999.7 * MB, En, false), "0.98 GB");
            Expect("format_scale_label_20_GB", Fmt.Bytes(20 * GB, En, true), "20 GB");
            Expect("format_count_3,710,455", Fmt.Count(3710455, En), "3,710,455");
            Expect("format_rate_2.4", Fmt.Rate(2.43, En), "2.4");
            Expect("format_rate_21", Fmt.Rate(21.4, En), "21");
            Expect("format_rate_9.96_is_10", Fmt.Rate(9.96, En), "10");
            Expect("format_percent_23", Fmt.Percent(23.4, En), "23%");
            Expect("format_change_+120", Fmt.Change(120, En), "+120");
            Expect("format_change_minus_38", Fmt.Change(-38, En), Fmt.Minus + "38");
            Expect("format_change_0", Fmt.Change(0.3, En), "0");

            // Ring buffer wrap.
            History h = new History(8);
            double[] v = new double[History.SeriesCount];
            for (int i = 0; i < 20; i++) { v[0] = i * 10; h.AddRaw(i, v); }
            bool ring = h.Count == 8 && h.Time(0) == 12 && h.Time(7) == 19 && h.Value(0, 0) == 120 && h.Value(0, 7) == 190 &&
                        h.FirstAtOrAfter(15.5) == 4 && h.Nearest(15.4) == 3 && h.LogicalOf(h.SequenceOf(5)) == 5 && h.TotalAdded == 20;
            Check("ring_buffer_wrap", ring, "count " + h.Count + ", oldest t " + I(h.Time(0)) + ", newest t " + I(h.Time(h.Count - 1)));

            // Per-pixel decimation: 800 samples, 8 per pixel column, value = index; each column's
            // point must be the largest value in it (8c + 7), at the column centre.
            History d = new History(2000);
            for (int i = 0; i < 800; i++) { v[0] = i; d.AddRaw(i, v); }
            PointF[] pts = new PointF[16];
            int[] starts = new int[1];
            int paths;
            int n = PlotCache.Build(d, 0, 0.125, 0, 0, true, 1000, 1, false, ref pts, ref starts, out paths);
            bool dec = n == 100;
            for (int c = 0; dec && c < 100; c++)
                dec = Math.Abs(pts[c].Y - (1000 - (8 * c + 7) + 1.0 / 32)) < 1e-4 && Math.Abs(pts[c].X - (c + 0.5f)) < 1e-3;
            Check("decimation_one_point_per_column_at_max", dec, "points " + n + (n > 0 ? ", first y " + I(pts[0].Y) : ""));

            // Fewer samples than pixels: exact positions, starting four points before the left edge.
            History sp = new History(64);
            for (int i = 0; i < 50; i++) { v[0] = i; sp.AddRaw(i, v); }
            n = PlotCache.Build(sp, 0, 8, 80, 0, false, 100, 1, false, ref pts, ref starts, out paths);
            bool sparse = n == 44 && Math.Abs(pts[0].X - (-32f)) < 1e-3 && Math.Abs(pts[n - 1].X - 312f) < 1e-3;
            Check("decimation_sparse_exact_positions", sparse, "points " + n + ", first x " + I(pts[0].X) + ", last x " + I(n > 0 ? pts[n - 1].X : 0));

            // Collinear drop: interior points of a flat run go, the bump and its neighbours stay.
            History fl = new History(64);
            for (int i = 0; i < 30; i++) { v[0] = i == 15 ? 9 : 5; fl.AddRaw(i, v); }
            n = PlotCache.Build(fl, 0, 4, 0, -100, false, 100, 1, false, ref pts, ref starts, out paths);
            bool flat = n == 5 && pts[0].X == 0 && pts[1].X == 56 && pts[2].X == 60 && pts[3].X == 64 && pts[4].X == 116;
            Check("collinear_points_dropped", flat, "points " + n);

            GapChecks();
            TokenChecks();

            // Change per minute: objects grow 2 per second; snapshots every 10 s.
            TagBook book = new TagBook();
            ArrayTagSource src = new ArrayTagSource(2);
            TagRow[] rows = new TagRow[10];
            bool provisional = false;
            int count = 0;
            string tagDetail = "";
            for (int t = 0; t <= 75; t++)
            {
                src.Set(0, "Toke", 0, (uint)(1000 + 2 * t), 1000000 + 2000L * t);
                src.Set(1, "File", 1, 5000u, 9000000);
                book.MaybeSnapshot(src, t);
                if (t == 30)
                {
                    count = book.BuildTop(src, t, false, rows, out provisional);
                    // Under a minute of history: change since start, scaled to per minute.
                    bool ok30 = provisional && count == 2 && Tags.Name(rows[0].Key) == "File" && rows[0].Pool == 1 &&
                                Math.Abs(rows[0].ChangePerMinute) < 1e-9 && Tags.Name(rows[1].Key) == "Toke" &&
                                Math.Abs(rows[1].ChangePerMinute - 120) < 1e-6;
                    if (!ok30)
                        tagDetail += " t=30: provisional " + provisional + " rows " + count + " first " + Tags.Name(rows[0].Key) +
                                     " second change " + I(rows[1].ChangePerMinute);
                }
            }
            count = book.BuildTop(src, 75, true, rows, out provisional);
            if (!(!provisional && count == 2 && Tags.Name(rows[0].Key) == "Toke" && Math.Abs(rows[0].ChangePerMinute - 120) < 1e-6 &&
                  Math.Abs(rows[0].BytesPerMinute - 120000) < 1e-6 && Math.Abs(rows[1].ChangePerMinute) < 1e-9))
                tagDetail += " t=75: provisional " + provisional + " first " + Tags.Name(rows[0].Key) + " change " + I(rows[0].ChangePerMinute) + " bytes " + I(rows[0].BytesPerMinute);
            Check("tag_change_per_minute", tagDetail.Length == 0, tagDetail.Trim());

            Check("tag_names_keep_trailing_space", Tags.Name(Tags.Make("D2d ")) == "D2d " && Tags.Describe(Tags.Make("D2d ")) == "Device name strings",
                  "D2d tag name or description wrong");
        }

        static void Expect(string name, string got, string want)
        {
            Check(name, got == want, "got \"" + got + "\", want \"" + want + "\"");
        }

        // --- token leak rate (spec 4) ---------------------------------------------------------------

        // Live tokens on top of the leak: bursts of 20 to 60 that last three samples in every seven.
        static long Burst(long k)
        {
            return (k % 7) < 3 ? 20 + (k * 13) % 41 : 0;
        }

        // A window that starts inside a burst finds its floor up to 3 s later, so the two floors can
        // be up to 3 s of leak apart in time: the method's own error is 3 * leak / gap, plus one
        // whole token of rounding over the gap.
        static double Tol(double leak, double gap)
        {
            return (3 * leak + 1) / gap + 1e-9;
        }

        // Feeds held(t) = basis + floor(leak * t) + bursts at the given sample interval and checks
        // every readout and graph value from the first full window to the end.
        static string LeakRun(double leak, double interval, double seconds, uint basis, bool bursts,
                              double tolReadout, double tolGraph, bool expectNotLeaking)
        {
            TokenRate r = new TokenRate(4096);
            string bad = "";
            double worstR = 0, worstG = 0;
            long k = 0;
            for (double t = 0; t <= seconds + 1e-9; t += interval, k++)
            {
                long held = (long)Math.Floor(leak * t) + (bursts ? Burst(k) : 0);
                r.Add(t, unchecked(basis + (uint)held));
                double ro = r.Rate(TokenRate.ReadoutGap, TokenRate.ReadoutWindow);
                double gr = r.Rate(TokenRate.GraphGap, TokenRate.GraphWindow);
                if (t >= 70) worstR = Math.Max(worstR, Math.Abs(ro - leak));
                if (t >= 25) worstG = Math.Max(worstG, Math.Abs(gr - leak));
                if (t >= 20 && t < TokenRate.FullHistorySeconds - 1 && TokenRate.Level(ro, r.HistorySeconds) != -1)
                    bad += " status mark before the full 60 s comparison at t=" + I(t) + ";";
                if (t >= TokenRate.FullHistorySeconds && expectNotLeaking && TokenRate.Level(ro, r.HistorySeconds) != 0)
                    bad += " status not 'Not leaking' at t=" + I(t) + " (readout " + I(ro) + ")";
            }
            if (worstR > tolReadout) bad += " readout off by " + I(worstR);
            if (worstG > tolGraph) bad += " graph off by " + I(worstG);
            return bad.Trim();
        }

        static void TokenChecks()
        {
            // A steady 0.5 per second under bursty live tokens: the floors recover the steady
            // leak, and the status never leaves "Not leaking".
            string bad = LeakRun(0.5, 1, 300, 1000000, true, Tol(0.5, 60), Tol(0.5, 20), true);
            Check("token_rate_steady_leak_under_bursts", bad.Length == 0, bad);
            bad = LeakRun(0, 1, 300, 1000000, true, 1e-9, 1e-9, true);
            Check("token_rate_bursts_without_leak_read_zero", bad.Length == 0, bad);
            // The 32-bit counter wraps 50 s into the run.
            bad = LeakRun(2, 1, 200, unchecked(0u - 100u), true, Tol(2, 60), Tol(2, 20), false);
            Check("token_rate_across_32bit_wrap", bad.Length == 0, bad);
            // Both update-speed extremes give the same reading.
            bad = LeakRun(3, 0.5, 300, 5000, true, Tol(3, 60), Tol(3, 20), false);
            Check("token_rate_at_0.5s_updates", bad.Length == 0, bad);
            bad = LeakRun(3, 5, 400, 5000, false, 1e-9, 1e-9, false);
            TokenRate five = new TokenRate(256);
            long kk = 0;
            for (double t = 0; t <= 400; t += 5, kk++)
                five.Add(t, (uint)(5000 + 3 * (long)t + ((kk % 4) == 3 ? 40 : 0)));
            double fr = five.Rate(TokenRate.ReadoutGap, TokenRate.ReadoutWindow);
            if (Math.Abs(fr - 3) > 1e-9) bad += " with a burst on every fourth sample: " + I(fr);
            Check("token_rate_at_5s_updates", bad.Length == 0, bad.Trim());

            // Short history: nothing under 20 s; then the oldest complete window and the real time
            // between the window ends; no status mark until 30 s.
            // Short history: nothing under 20 s; from 20 s to under 70 s a provisional figure (the
            // oldest complete window, divided by the real time between the window ends) with no
            // status mark; from 70 s the full comparison with its mark.
            TokenRate s = new TokenRate(128);
            string sh = "", pv = "";
            for (int t = 0; t <= 75; t++)
            {
                s.Add(t, (uint)(100 + t));
                double ro = s.Rate(TokenRate.ReadoutGap, TokenRate.ReadoutWindow);
                double gr = s.Rate(TokenRate.GraphGap, TokenRate.GraphWindow);
                int level = TokenRate.Level(ro, s.HistorySeconds);
                bool provisional = TokenRate.Provisional(ro, s.HistorySeconds);
                if (t < 20 && !double.IsNaN(ro)) sh += " readout at " + t + " s";
                if (t >= 20 && Math.Abs(ro - 1) > 1e-9) sh += " readout " + I(ro) + " at " + t + " s";
                if (t < 10 && !double.IsNaN(gr)) sh += " graph at " + t + " s";
                if (t >= 10 && Math.Abs(gr - 1) > 1e-9) sh += " graph " + I(gr) + " at " + t + " s";
                if (t < 70 && level != -1) pv += " mark at " + t + " s";
                if (t >= 70 && level != 1) pv += " level " + level + " at " + t + " s";
                if (t >= 20 && t < 70 && !provisional) pv += " not provisional at " + t + " s";
                if ((t < 20 || t >= 70) && provisional) pv += " provisional at " + t + " s";
            }
            Check("token_rate_short_history", sh.Length == 0, sh.Trim());
            Check("token_readout_provisional_20_to_70s_without_mark", pv.Length == 0, pv.Trim());

            // Falling counts read 0, never a negative number.
            TokenRate f = new TokenRate(256);
            for (int t = 0; t <= 100; t++) f.Add(t, (uint)(100000 - 2 * t));
            double fall = f.Rate(TokenRate.ReadoutGap, TokenRate.ReadoutWindow);
            Check("token_readout_never_negative", fall < 0 && TokenRate.Display(fall) == 0 && Fmt.Rate(TokenRate.Display(fall), En) == "0.0" &&
                  TokenRate.Level(fall, 100) == 0, "raw " + I(fall));

            bool thresholds = TokenRate.Level(0.99, 100) == 0 && TokenRate.Level(1, 100) == 1 && TokenRate.Level(4.99, 100) == 1 &&
                              TokenRate.Level(5, 100) == 2 && TokenRate.Level(8, 69.9) == -1 && TokenRate.Level(8, 70) == 2 &&
                              TokenRate.Level(double.NaN, 100) == -1;
            Check("token_status_thresholds_1_and_5", thresholds, "a level is wrong");
        }

        // --- plot cache (spec 10) ---------------------------------------------------------------------

        static uint cacheSeed;

        static double R()
        {
            cacheSeed = unchecked(cacheSeed * 1664525u + 1013904223u);
            return (cacheSeed >> 8) / 16777216.0;
        }

        static void CacheChecks()
        {
            CacheRun("plot_cache_matches_full_redraw_5min_1s", 300, 1000, 1.25f, 700, 420, 600);
            CacheRun("plot_cache_matches_full_redraw_30min_1s", 1800, 1000, 1.25f, 2400, 1500, 2200);
            CacheRun("plot_cache_matches_full_redraw_5min_0.5s", 300, 500, 1.25f, 1400, 900, 1200);
            CacheRun("plot_cache_matches_full_redraw_5min_1s_at_200pct", 300, 1000, 2f, 700, 420, 600);
        }


        struct Diff
        {
            public int Worst, Over, X, Y;
        }

        // Largest channel difference between two caches, and how many pixels differ by more than 2.
        static Diff Compare(PlotCache a, PlotCache b)
        {
            Diff d = new Diff();
            d.X = d.Y = -1;
            for (int y = 0; y < a.Height; y++)
            {
                for (int x = 0; x < a.Width; x++)
                {
                    int p = a.PixelAt(x, y), q = b.PixelAt(x, y);
                    if (p == q) continue;
                    int m = 0;
                    for (int sh = 0; sh < 32; sh += 8) m = Math.Max(m, Math.Abs(((p >> sh) & 0xFF) - ((q >> sh) & 0xFF)));
                    if (m > d.Worst) d.Worst = m;
                    if (m > 2) { d.Over++; if (d.X < 0) { d.X = x; d.Y = y; } }
                }
            }
            return d;
        }

        // Where a line ends and starts again (5.7): "paths/points" for a history of one series.
        static string Paths(double[] times, double[] vals, double pps, bool bucket)
        {
            History h = new History(256);
            double[] v = new double[History.SeriesCount];
            for (int i = 0; i < times.Length; i++) { v[0] = vals[i]; h.AddRaw(times[i], v); }
            PointF[] pts = new PointF[4];
            int[] starts = new int[1];
            int paths;
            int n = PlotCache.Build(h, 0, pps, 0, -1e6, bucket, 100, 1, false, ref pts, ref starts, out paths);
            string s = paths + "/" + n + " at";
            for (int p = 0; p < paths; p++) s += " " + starts[p];
            return s;
        }

        static void GapChecks()
        {
            double x = double.NaN;
            double[] t = { 0, 1, 2, 3, 4, 5, 6, 7 }, ramp = { 1, 2, 3, 4, 5, 6, 7, 8 };
            Expect("gap_none", Paths(t, ramp, 4, false), "1/8 at 0");
            Expect("gap_one_missing_value", Paths(t, new double[] { 1, 2, 3, x, 5, 6, 7, 8 }, 4, false), "2/7 at 0 3");
            Expect("gap_missing_values_at_both_ends", Paths(t, new double[] { x, x, 3, 4, 5, 6, 7, x }, 4, false), "1/5 at 0");
            Expect("gap_all_missing", Paths(t, new double[] { x, x, x, x, x, x, x, x }, 4, false), "0/0 at");
            // Level on both sides: no point is dropped across the gap, only inside each part.
            Expect("gap_between_flat_runs", Paths(t, new double[] { 5, 5, 5, x, 5, 5, 5, 5 }, 4, false), "2/4 at 0 2");
            Expect("gap_20s_without_samples_is_joined", Paths(new double[] { 0, 1, 2, 3, 23, 24, 25, 26 }, ramp, 4, false), "1/8 at 0");
            Expect("gap_more_than_20s_without_samples", Paths(new double[] { 0, 1, 2, 3, 24, 25, 26, 27 }, ramp, 4, false), "2/8 at 0 4");
            // Two samples per pixel column.
            Expect("gap_columns_none", Paths(t, ramp, 0.5, true), "1/4 at 0");
            Expect("gap_columns_missing_beside_a_value", Paths(t, new double[] { 1, 2, 3, x, x, 6, 7, 8 }, 0.5, true), "1/4 at 0");
            Expect("gap_columns_one_left_empty", Paths(t, new double[] { 1, 2, x, x, 5, 6, 7, 8 }, 0.5, true), "2/3 at 0 1");
            Expect("gap_columns_time", Paths(new double[] { 0, 1, 2, 3, 40, 41, 42, 43 }, ramp, 0.5, true), "2/4 at 0 2");

            // The picture: between two samples 60 s apart only the surface and the gridlines show.
            using (Ui ui = new Ui(1f, true))
            {
                AppState app = new AppState();
                app.Skin.Ui = ui;
                app.SpanSeconds = 300;
                app.PhysTotalBytes = 61.6 * GB;
                double[] v = new double[History.SeriesCount];
                for (int s = 0; s < v.Length; s++) v[s] = 10 * GB;
                v[History.SProcStarts] = v[History.STokGraph] = 4;
                v[History.SCpu] = 60;
                v[History.SCpuKernel] = 30;
                for (int k = 0; k <= 300; k++) if (k <= 120 || k >= 180) app.History.AddRaw(1000 + k, v);
                using (MonitorView m = new MonitorView(app))
                {
                    m.Bounds = new Rectangle(0, 0, 1040, 560);
                    m.Arrange();
                    m.Graphs.UpdateScales();
                    m.Graphs.EnsureCache();
                    PlotCache c = m.Graphs.Cache;
                    int inGap = Colours(c, c.Width / 2), beside = Colours(c, c.Width / 4);
                    Check("gap_paints_nothing", inGap <= 3 && beside > 3, inGap + " colours in the gap, " + beside + " beside it");
                }
                app.Skin.Ui = null;
            }
        }

        static int Colours(PlotCache c, int x)
        {
            System.Collections.Generic.HashSet<int> seen = new System.Collections.Generic.HashSet<int>();
            for (int y = 0; y < c.Height; y++) seen.Add(c.PixelAt(x, y));
            return seen.Count;
        }

        // Feeds a synthetic history tick by tick through the incremental path and compares the
        // cache with a from-scratch render of the same history, every 50th tick and at the end. The
        // run contains a jump that grows the paged pool scale, a trim marker, flat stretches,
        // noise, missing values, 90 s without samples, values clamped at zero, skipped paints and
        // timer jitter.
        static void CacheRun(string name, double span, int intervalMs, float scaleFactor, int ticks, int jumpAt, int trimAt)
        {
            cacheSeed = 7;
            using (Ui ui = new Ui(scaleFactor, true))
            {
                AppState app = new AppState();
                app.Skin.Ui = ui;
                app.SpanSeconds = span;
                app.IntervalMs = intervalMs;
                app.PhysTotalBytes = 61.6 * GB;
                app.ResidentAvailable = true;
                Size size = new Size((int)Math.Round(1040 * scaleFactor), (int)Math.Round(560 * scaleFactor));
                using (MonitorView ma = new MonitorView(app))
                using (MonitorView mb = new MonitorView(app))
                {
                    ma.Bounds = new Rectangle(Point.Empty, size);
                    ma.Arrange();
                    GraphsView a = ma.Graphs, b = mb.Graphs;
                    double dt = intervalMs / 1000.0;
                    int sleepAt = ticks * 2 / 3;
                    double[] v = new double[History.SeriesCount];
                    History h = app.History;
                    int ensureCalls = 0;
                    Diff worstDuring = new Diff();
                    int worstTick = -1;
                    for (int k = 0; k < ticks; k++)
                    {
                        double t = 1000 + k * dt + (R() - 0.5) * 0.08 * dt + (k >= sleepAt ? 90 : 0);
                        double jump = k >= jumpAt ? 1.6 : 1.0;
                        v[History.SPaged] = (11.1 + 0.02 * Math.Sin(k / 50.0) + 0.0005 * R()) * GB * jump;
                        v[History.SResident] = (2.3 + 0.3 * Math.Sin(k / 80.0)) * GB;
                        v[History.SNonPaged] = (5.8 + 0.001 * (k / 120)) * GB;
                        v[History.SProcStarts] = (k % 97) < 3 ? 60 + 40 * R() : 8 * R();
                        v[History.STokGraph] = (k % 41) < 5 ? -0.3 : 0.5 + 0.4 * R();
                        v[History.STokReadout] = 0.5;
                        v[History.STokAge] = 100;
                        v[History.STokHeld] = 3700000 + k;
                        v[History.SInUse] = (30.4 + 0.2 * R()) * GB;
                        v[History.SAvail] = app.PhysTotalBytes - v[History.SInUse];
                        v[History.SCached] = 9.7 * GB;
                        v[History.SCommit] = (k < ticks / 2 ? 74.2 : 74.2 + 0.002 * (k - ticks / 2)) * GB;
                        v[History.SCommitLimit] = 87.1 * GB;
                        double cpu = k == ticks / 3 ? double.NaN : 5 + 50 * R();
                        v[History.SCpu] = cpu;
                        v[History.SCpuKernel] = double.IsNaN(cpu) ? double.NaN : cpu * R();
                        // Readings that failed: a stretch in every series, and every other one for a while.
                        if ((k >= ticks / 2 && k < ticks / 2 + 7) || (k >= ticks - 90 && k < ticks - 70 && k % 2 == 0) || k == ticks - 40)
                            for (int s = 0; s < History.SeriesCount; s++) v[s] = double.NaN;
                        h.AddRaw(t, v);
                        if (k == trimAt) h.AddMarker(t);
                        a.UpdateScales();
                        // Most ticks are painted once; sometimes two ticks pass before a paint.
                        if (k % 13 != 5) { a.EnsureCache(); ensureCalls++; }
                        // Also compare along the way: a wrong pixel that later scrolls off the left
                        // edge would escape a comparison made only at the end.
                        if (k % 50 == 49 && k % 13 != 5)
                        {
                            using (MonitorView mc = new MonitorView(app))
                            {
                                mc.Bounds = ma.Bounds;
                                mc.Arrange();
                                GraphsView c = mc.Graphs;
                                c.CopyScalesFrom(a);
                                c.EnsureCache();
                                Diff d = Compare(a.Cache, c.Cache);
                                if (d.Worst > worstDuring.Worst) { worstDuring = d; worstTick = k; }
                            }
                        }
                    }
                    a.EnsureCache();
                    PlotCache ca = a.Cache;
                    int fullDuringRun = ca.FullRenders;
                    int incremental = ca.IncrementalRenders;

                    // Pointer or keyboard hover repaints without new samples never redraw the cache.
                    a.EnsureCache();
                    bool hoverFree = ca.FullRenders == fullDuringRun && ca.IncrementalRenders == incremental;

                    mb.Bounds = ma.Bounds;
                    mb.Arrange();
                    b.CopyScalesFrom(a);
                    b.EnsureCache();
                    Diff end = Compare(ca, b.Cache);
                    int markerX = ca.MarkerX(h.Markers[0]);
                    bool ok = end.Worst <= 2 && worstDuring.Worst <= 2 && incremental > ticks / 2 && fullDuringRun >= 2 &&
                              hoverFree && markerX >= 0 && markerX < ca.Width;
                    Check(name, ok, "at the end: largest channel difference " + end.Worst + ", " + end.Over + " pixels over 2" +
                          (end.X >= 0 ? " (first at " + end.X + "," + end.Y + ")" : "") +
                          "; during the run (every 50th tick): largest " + worstDuring.Worst +
                          (worstDuring.Worst > 0 ? " at tick " + worstTick + " (" + worstDuring.X + "," + worstDuring.Y + ")" : "") +
                          "; incremental renders " + incremental + ", full renders " + fullDuringRun + ", hover-free " + hoverFree +
                          ", marker x " + markerX);
                    app.Skin.Ui = null;
                }
            }
        }

        // --- tabular figures (5.3) ------------------------------------------------------------

        static void FigureChecks()
        {
            float[] scales = { 1f, 1.25f, 1.5f, 2f };
            string bad = "", bahn = "";
            foreach (float s in scales)
            {
                using (Ui ui = new Ui(s, true))
                {
                    foreach (Face f in ui.Faces)
                    {
                        if (!f.Figure) continue;
                        if (!f.Font.Name.StartsWith("Bahnschrift", StringComparison.OrdinalIgnoreCase)) bahn += " " + f.Font.Name;
                        string[] same = { "0000", "1111", "4444", "8888", "1234", "9871" };
                        int w0 = f.Width(same[0]);
                        foreach (string t in same)
                        {
                            if (f.Width(t) != w0) bad += " " + f.Font.Name + " " + f.Font.Size + "px \"" + t + "\" " + f.Width(t) + "!=" + w0 + ";";
                        }
                        if (f.Width("111.1") != f.Width("888.8")) bad += " " + f.Font.Name + " " + f.Font.Size + "px 111.1/888.8 " + f.Width("111.1") + "!=" + f.Width("888.8") + ";";
                        if (f.Width("1,234,567") != f.Width("8,888,888")) bad += " " + f.Font.Name + " " + f.Font.Size + "px counts differ;";
                    }
                }
            }
            Check("tabular_figures_equal_widths_all_faces_all_scales", bad.Length == 0, bad.Trim());
            // The cell is the whole-pixel advance of the digit 0 (5.3), not the widest digit.
            string cellBad = "";
            foreach (float s in scales)
            {
                using (Ui ui = new Ui(s, true))
                {
                    foreach (Face f in ui.Faces)
                    {
                        if (!f.Figure) continue;
                        if (f.DigitCell != f.Advance('0') || f.Width("8888") != 4 * f.Advance('0'))
                            cellBad += " " + f.Font.Name + " " + f.Font.Size + "px cell " + f.DigitCell + ", 0 is " + f.Advance('0') + ", 8888 is " + f.Width("8888") + ";";
                    }
                }
            }
            Check("tabular_figures_cell_is_the_advance_of_0", cellBad.Length == 0, cellBad.Trim());
            MinusChecks();
            Check("figure_faces_are_bahnschrift", bahn.Length == 0, "fell back to" + bahn);
            using (Ui ui = new Ui(1f, false))
            {
                // Bahnschrift's own digits are proportional (spec 5.3), so the layout must add space.
                int lead;
                int[] dx = new int[4];
                int w1 = ui.Readout.Layout("1111", 0, 4, dx, out lead);
                bool spread = lead > 0 && w1 == 4 * ui.Readout.DigitCell;
                Check("tabular_figures_centre_narrow_digits", spread, "lead " + lead + ", width " + w1 + ", cell " + ui.Readout.DigitCell);
            }
        }

        // A figure's minus sign (Bahnschrift has no glyph for U+2212) is the bar of the face's own
        // plus sign: same rows of ink, nothing near the baseline, and the figure's colour.
        static unsafe void MinusChecks()
        {
            string bad = "";
            float[] scales = { 1f, 1.25f, 2f };
            foreach (float s in scales)
            {
                using (Ui ui = new Ui(s, false))
                {
                    foreach (Face f in ui.Faces)
                    {
                        if (!f.Figure) continue;
                        int[] plus = InkRows(f, "+90"), minus = InkRows(f, Fmt.Minus + "90");
                        int h = plus.Length, max = 0;
                        for (int y = 0; y < h; y++) max = Math.Max(max, plus[y]);
                        int barTop = -1, barBottom = -1, mTop = -1, mBottom = -1;
                        for (int y = 0; y < h; y++)
                        {
                            if (plus[y] >= max * 0.7) { if (barTop < 0) barTop = y; barBottom = y; }
                            if (minus[y] > 0) { if (mTop < 0) mTop = y; mBottom = y; }
                        }
                        if (mTop < 0 || mTop < barTop - 1 || mBottom > barBottom + 1)
                            bad += " " + f.Font.Name + " " + f.Font.Size + "px: plus bar rows " + barTop + "-" + barBottom + ", minus rows " + mTop + "-" + mBottom + ";";
                        if (f.Width(Fmt.Minus + "90") != f.Width("+90")) bad += " " + f.Font.Name + " " + f.Font.Size + "px: minus and plus differ in width;";
                    }
                }
            }
            Check("minus_sign_is_the_plus_bar_in_every_figure_face", bad.Length == 0, bad.Trim());
        }

        // Ink per row of the first character of s, drawn by the Painter at a fixed baseline.
        static unsafe int[] InkRows(Face f, string s)
        {
            int w = f.Advance('+') + 8, h = f.Ascent + f.Descent + 8, baseline = f.Ascent + 4;
            int[] rows = new int[h];
            using (Bitmap bmp = new Bitmap(w + 40, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    Painter p = new Painter();
                    p.Begin(g);
                    try { p.Run(s, 0, s.Length, f, 4, baseline, Color.Black); }
                    finally { p.End(); }
                }
                System.Drawing.Imaging.BitmapData bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, h), System.Drawing.Imaging.ImageLockMode.ReadOnly,
                                                                    System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                try
                {
                    int right = 4 + f.Advance('+');
                    for (int y = 0; y < h; y++)
                    {
                        byte* row = (byte*)bd.Scan0 + y * bd.Stride;
                        for (int x = 0; x < right; x++)
                        {
                            int m = Math.Min(row[x * 4], Math.Min(row[x * 4 + 1], row[x * 4 + 2]));
                            if (255 - m >= 128) rows[y]++;
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
            }
            return rows;
        }

        // The bill pane's sentence names the kernel pool in RAM (paged pool in RAM + non-paged pool),
        // read from the strings the view really paints.
        static void BillChecks()
        {
            using (Ui ui = new Ui(1f, false))
            using (Window w = new Window(ui, true))
            {
                w.Layout(new Size(1180, 860));
                MonitorView m = (MonitorView)w.Views[0];
                System.Collections.Generic.List<string> painted = new System.Collections.Generic.List<string>();
                m.Record = painted;
                using (Bitmap bmp = new Bitmap(m.Width, m.Height))
                using (Graphics g = Graphics.FromImage(bmp))
                    m.RenderInto(g);
                m.Record = null;
                History h = w.App.History;
                int i = h.Count - 1;
                double res = h.Value(History.SResident, i), np = h.Value(History.SNonPaged, i);
                string want = "Memory held by Windows and its drivers. " + Fmt.Bytes(res + np) + " of it is in RAM.";
                Check("bill_sentence_is_kernel_pool_in_ram", painted.Contains(want),
                      "want \"" + want + "\"; painted " + string.Join(" | ", painted.FindAll(delegate(string t) { return t.StartsWith("Memory held"); }).ToArray()));
            }
        }

        // --- 2.1 -----------------------------------------------------------------------------------

        // Section 4 and 3.6 on this PC: memory in use leaves out modified memory; class 5 parses.
        static void V21LiveChecks()
        {
            using (Sampler s = new Sampler())
            {
                Thread.Sleep(200);
                s.Sample();
                Sample c = s.Current;
                double sum = c.InUseBytes + c.AvailableBytes + c.ModifiedBytes;
                Check("v21_live_in_use_plus_available_plus_modified_is_total", Math.Abs(sum - s.PhysicalTotalBytes) <= 4096,
                      "in use " + I(c.InUseBytes / MB) + " MB + available " + I(c.AvailableBytes / MB) + " MB + modified " + I(c.ModifiedBytes / MB) +
                      " MB = " + I(sum / MB) + " MB, total " + I(s.PhysicalTotalBytes / MB) + " MB");
                Check("v21_live_modified_plausible", c.ModifiedBytes >= 0 && c.ModifiedBytes < s.PhysicalTotalBytes, "modified " + I(c.ModifiedBytes / MB) + " MB");
                Check("v21_live_cached_has_modified", Math.Abs(c.CachedBytes - c.StandbyBytes - c.ModifiedBytes) < 1, "");
                Check("v21_live_file_cache_plausible", c.FileCacheBytes > 0 && c.FileCacheBytes < c.InUseBytes,
                      "file cache " + I(c.FileCacheBytes / MB) + " MB, in use " + I(c.InUseBytes / MB) + " MB");
                using (ProgramMemory pm = new ProgramMemory())
                {
                    bool ok = pm.Refresh();
                    Check("v21_live_class5_query", ok && pm.Processes > 10, "status 0x" + pm.Status.ToString("X8") + ", length " + pm.Length + ", processes " + pm.Processes);
                    if (ok)
                    {
                        long own;
                        using (System.Diagnostics.Process me = System.Diagnostics.Process.GetCurrentProcess())
                        {
                            me.Refresh();
                            own = me.WorkingSet64;
                            long ws = pm.WorkingSetOf(me.Id);
                            double d = own > 0 ? Math.Abs(ws - own) / (double)own : 1;
                            Check("v21_live_class5_own_working_set", ws > 0 && d <= 0.25,
                                  "class 5 says " + I(ws / MB) + " MB, Process.WorkingSet64 " + I(own / MB) + " MB");
                        }
                        Check("v21_live_class5_private_sum_below_in_use", pm.PrivateTotal > 0 && pm.PrivateTotal < c.InUseBytes + c.ModifiedBytes,
                              "private sum " + I(pm.PrivateTotal / MB) + " MB, in use " + I(c.InUseBytes / MB) + " MB");
                        Check("v21_live_class5_top_program", pm.TopName(0) != null && pm.TopBytes(0) > 0 && pm.TopBytes(0) >= pm.TopBytes(1), "");
                    }
                }
            }
        }

        // What the 2.1 parts paint, and where the question and its buttons go (5.7, 5.9, 5.10, 6).
        static void V21RenderChecks()
        {
            using (Ui ui = new Ui(1f, false))
            using (Window w = new Window(ui, true))
            {
                MonitorView m = (MonitorView)w.Views[0];
                w.Layout(new Size(1180, 860));
                System.Collections.Generic.List<string> painted = Painted(m);
                MemoryParts mp = w.App.Parts;
                bool rows = painted.Contains("Memory in use") && painted.Contains("WSL and Docker") && painted.Contains("All other programs") &&
                            painted.Contains("File cache") && painted.Contains("Other") && painted.Contains(Fmt.Bytes(mp.InUse));
                Check("v21_bill_memory_part_painted", rows, string.Join(" | ", painted.ToArray()));

                // A third memory note from 1 GB of modified memory, none below.
                History h = w.App.History;
                double[] v = new double[History.SeriesCount];
                int last = h.Count - 1;
                for (int k = 0; k < v.Length; k++) v[k] = h.Value(k, last);
                v[History.SModified] = 11.9 * GB;
                h.AddRaw(h.Time(last) + 1, v);
                painted = Painted(m);
                Check("v21_memory_note_modified_shown", painted.Contains("11.9 GB waiting to be written to disk"),
                      string.Join(" | ", painted.FindAll(delegate(string t) { return t.Contains("waiting") || t.Contains("cached"); }).ToArray()));
                v[History.SModified] = 0.9 * GB;
                h.AddRaw(h.Time(h.Count - 1) + 1, v);
                painted = Painted(m);
                Check("v21_memory_note_modified_hidden_below_1_gb", !painted.Exists(delegate(string t) { return t.Contains("waiting to be written"); }), "");

                // The question in the bill pane, with "Move anyway" and "Cancel" in place of the button.
                w.App.AskView = 0;
                w.App.AskInBill = true;
                w.App.AskResident = 1.2 * GB;
                m.SyncState();
                painted = Painted(m);
                Check("v21_ask_bill_question_painted", painted.Contains(w.App.AskText), string.Join(" | ", painted.ToArray()));
                Check("v21_ask_bill_buttons", m.BillAsk.Visible && m.AskCancel.Visible && !m.BillMove.Visible && !m.ScheduleLink.Visible &&
                      m.AskCancel.Left > m.BillAsk.Right, "");
                string bad = ControlsBad(w.Bar, m, new Size(1180, 860));
                Check("v21_ask_bill_controls_inside_and_apart", bad.Length == 0, bad);

                // In the gutter when the bill pane is hidden (the question goes to the status line).
                w.App.AskInBill = false;
                w.Layout(new Size(960, 620));
                Check("v21_ask_gutter_buttons", m.GutterAsk.Visible && m.AskCancel.Visible && !m.GutterMove.Visible && !m.BillAsk.Visible, "");
                bad = ControlsBad(w.Bar, m, new Size(960, 620));
                Check("v21_ask_gutter_controls_inside_and_apart", bad.Length == 0, bad);
                w.App.AskView = -1;
                m.SyncState();
                Check("v21_ask_closed_restores_button", m.GutterMove.Visible && !m.GutterAsk.Visible && !m.AskCancel.Visible, "");

                // The Schedule view's pair ends where "Move out of RAM now" ended.
                ScheduleView sv = (ScheduleView)w.Views[2];
                w.Layout(new Size(960, 620));
                int right = sv.MoveNow.Right;
                w.App.AskView = 2;
                sv.SyncState();
                Check("v21_ask_schedule_buttons", sv.AskMove.Visible && sv.AskCancel.Visible && !sv.MoveNow.Visible && sv.AskCancel.Right == right &&
                      sv.AskCancel.Left > sv.AskMove.Right, "cancel ends at " + sv.AskCancel.Right + ", the button ended at " + right);
                bad = ControlsBad(w.Bar, sv, new Size(960, 620));
                Check("v21_ask_schedule_controls_inside_and_apart", bad.Length == 0, bad);
                w.App.AskView = -1;
                sv.SyncState();

                // Settings: the line about Microsoft's fix, on the Token leak heading's line.
                SettingsView st = (SettingsView)w.Views[3];
                painted = Painted(st);
                Check("v21_settings_fix_line_painted", painted.Contains(w.App.FixLine) && w.App.FixLine.Length > 0, w.App.FixLine);
            }
        }

        // Share bars stay inside their column when the first row is not the largest (5.7, 5.8).
        static void ShareBarChecks()
        {
            using (Ui ui = new Ui(1f, false))
            using (Window w = new Window(ui, true))
            {
                AppState app = w.App;
                double[] sizes = { 0.1, 500, 40, 3000, 7, 90 };
                app.SortGrowth = true;
                app.RowCount = sizes.Length;
                for (int r = 0; r < sizes.Length; r++) app.Rows[r].Bytes = (long)(sizes[r] * MB);
                Check("share_largest_among_rows_shown", app.LargestShown(3) == (long)(500 * MB) && app.LargestShown(40) == (long)(3000 * MB) && app.LargestShown(0) == 0, "");
                Check("share_length_bounds", AppState.ShareLength(3000, 3000, 150, 2) == 150 && AppState.ShareLength(9000, 3000, 150, 2) == 150 &&
                      AppState.ShareLength(1500, 3000, 150, 2) == 75 && AppState.ShareLength(1, 3000, 150, 2) == 2 && AppState.ShareLength(5, 0, 150, 2) == 0, "");
                w.Layout(new Size(1500, 1500));
                for (int v = 0; v < 2; v++)
                {
                    w.Views[v].SyncState();
                    // Nothing may be painted in the padding right of the bars, and the largest row's
                    // bar must reach the edge of its column.
                    Color bar = ((SolidBrush)ui.Series1).Color;
                    int inPadding = 0, atEdge = 0;
                    using (Bitmap bmp = Picture(w.Views[v]))
                    {
                        int edge = bmp.Width - 24;
                        for (int y = 0; y < bmp.Height; y++)
                        {
                            for (int x = edge + 1; x < bmp.Width; x++) if (bmp.GetPixel(x, y).ToArgb() == bar.ToArgb()) inPadding++;
                            if (bmp.GetPixel(edge - 6, y).ToArgb() == bar.ToArgb()) atEdge++;
                        }
                    }
                    Check("share_bars_inside_their_column_" + (v == 0 ? "monitor" : "tags"), inPadding == 0 && atEdge >= 3 && atEdge <= 5,
                          inPadding + " bar pixels in the padding, " + atEdge + " at the edge");
                }
            }
        }

        // The words about the workaround and the link after them (5.7, part 9), in every state.
        static void WorkaroundLinkChecks()
        {
            float[] scales = { 1f, 1.25f, 1.5f, 2f };
            string bad = "";
            foreach (float s in scales)
            {
                using (Ui ui = new Ui(s, false))
                using (Window w = new Window(ui, true))
                {
                    MonitorView m = (MonitorView)w.Views[0];
                    w.Layout(new Size(Px(1500, s), Px(1500, s)));
                    for (int k = 0; k < 4; k++)
                    {
                        // On, off, unknown, and on again: the link must follow without a new layout.
                        w.App.FltKnown = k != 2;
                        w.App.FltLive = k == 1 ? 200000u : 0u;
                        m.SyncState();
                        string words = Painted(m).Find(delegate(string t) { return t.StartsWith("Workaround "); });
                        int gap = words == null ? -1 : m.WorkaroundLink.Left - m.TagsLink.Left - ui.Note.Width(words);
                        if (!m.WorkaroundLink.Visible || gap < ui.Px(6) || m.WorkaroundLink.Right > m.Width - ui.Px(24)) bad += s + ": \"" + words + "\" gap " + gap + "; ";
                    }
                }
            }
            Check("workaround_link_clear_of_its_words", bad.Length == 0, bad);
        }

        static Bitmap Picture(ViewBase v)
        {
            Bitmap bmp = new Bitmap(v.Width, v.Height);
            using (Graphics g = Graphics.FromImage(bmp)) v.RenderInto(g);
            return bmp;
        }

        static System.Collections.Generic.List<string> Painted(ViewBase v)
        {
            System.Collections.Generic.List<string> painted = new System.Collections.Generic.List<string>();
            v.Record = painted;
            using (Bitmap bmp = new Bitmap(Math.Max(1, v.Width), Math.Max(1, v.Height)))
            using (Graphics g = Graphics.FromImage(bmp))
                v.RenderInto(g);
            v.Record = null;
            return painted;
        }

        // --background: before the person activates the window no control can be selected, so
        // neither Windows Forms' own selection nor any code of ours can move the focus (which would
        // activate the window); after activation the controls are selectable again.
        static void FocusGateChecks()
        {
            FocusGate.Set(false, null);
            try
            {
                using (Ui ui = new Ui(1f, false))
                using (Window w = new Window(ui, true))
                {
                    w.Layout(new Size(1180, 860));
                    System.Collections.Generic.List<string> before = new System.Collections.Generic.List<string>();
                    Selectable(w.Bar, before);
                    foreach (ViewBase v in w.Views) Selectable(v, before);
                    bool mayFocus = FocusGate.MayFocus(w.Bar.Tabs[0]);
                    Check("background_no_control_can_take_focus_before_activation", before.Count == 0 && !mayFocus,
                          "selectable: " + string.Join(", ", before.ToArray()) + (mayFocus ? "; MayFocus is true" : ""));
                    FocusGate.Set(true, w.Bar);
                    foreach (ViewBase v in w.Views) FocusGate.Set(true, v);
                    System.Collections.Generic.List<string> after = new System.Collections.Generic.List<string>();
                    Selectable(w.Bar, after);
                    foreach (ViewBase v in w.Views) Selectable(v, after);
                    Check("background_controls_selectable_after_activation", after.Contains("Monitor") && after.Contains("Run automatically") &&
                          after.Contains("Graphs"), "selectable after: " + string.Join(", ", after.ToArray()));
                }
            }
            finally
            {
                FocusGate.Set(true, null);
            }
        }

        // Windows Forms members that end in SetWindowPos or ShowWindow without a no-activate flag, or
        // that activate outright (checked in System.Windows.Forms' IL, 2026-11-28): PoolWatch must not
        // call them, except a second launch bringing the window forward (ShowFromSignal). Scans
        // PoolWatch's own IL, so a regression shows here without a window on screen.
        static void ActivationCallChecks()
        {
            string[] banned = { "Form.set_MinimumSize", "Form.set_MaximumSize", "Control.set_MinimumSize", "Control.set_MaximumSize",
                                "Form.set_TopMost", "Control.BringToFront", "Control.SendToBack", "Form.Activate", "Form.set_WindowState",
                                "Form.ShowDialog", "Form.Show", "Control.Show" };
            System.Collections.Generic.Dictionary<short, System.Reflection.Emit.OpCode> ops = new System.Collections.Generic.Dictionary<short, System.Reflection.Emit.OpCode>();
            foreach (System.Reflection.FieldInfo f in typeof(System.Reflection.Emit.OpCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            {
                System.Reflection.Emit.OpCode o = (System.Reflection.Emit.OpCode)f.GetValue(null);
                ops[o.Value] = o;
            }
            const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
            string bad = "";
            int scanned = 0;
            foreach (Type t in typeof(SelfTest).Assembly.GetTypes())
            {
                System.Collections.Generic.List<System.Reflection.MethodBase> methods = new System.Collections.Generic.List<System.Reflection.MethodBase>();
                methods.AddRange(t.GetMethods(all));
                methods.AddRange(t.GetConstructors(all));
                foreach (System.Reflection.MethodBase m in methods)
                {
                    System.Reflection.MethodBody body = m.GetMethodBody();
                    if (body == null) continue;
                    scanned++;
                    byte[] il = body.GetILAsByteArray();
                    int i = 0;
                    while (i < il.Length)
                    {
                        short v = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
                        i += il[i] == 0xFE ? 2 : 1;
                        System.Reflection.Emit.OpCode o;
                        if (!ops.TryGetValue(v, out o)) break;
                        switch (o.OperandType)
                        {
                            case System.Reflection.Emit.OperandType.InlineNone: break;
                            case System.Reflection.Emit.OperandType.ShortInlineI:
                            case System.Reflection.Emit.OperandType.ShortInlineVar:
                            case System.Reflection.Emit.OperandType.ShortInlineBrTarget: i += 1; break;
                            case System.Reflection.Emit.OperandType.InlineVar: i += 2; break;
                            case System.Reflection.Emit.OperandType.InlineI8:
                            case System.Reflection.Emit.OperandType.InlineR: i += 8; break;
                            case System.Reflection.Emit.OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                            case System.Reflection.Emit.OperandType.InlineMethod:
                            {
                                int tok = BitConverter.ToInt32(il, i);
                                i += 4;
                                System.Reflection.MethodBase callee;
                                try
                                {
                                    callee = m.Module.ResolveMethod(tok, t.IsGenericType ? t.GetGenericArguments() : null,
                                                                    m.IsGenericMethod ? m.GetGenericArguments() : null);
                                }
                                catch (Exception)
                                {
                                    break;
                                }
                                string name = callee.DeclaringType.Name + "." + callee.Name;
                                // The person's own actions may bring the window forward: a second plain
                                // launch, and "Open" (a click on the notification-area icon or its menu).
                                bool personal = t == typeof(MainForm) && (m.Name == "ShowFromSignal" || m.Name == "OpenFromTray");
                                if (Array.IndexOf(banned, name) >= 0 && !personal)
                                    bad += t.Name + "." + m.Name + " calls " + name + "; ";
                                break;
                            }
                            default: i += 4; break;
                        }
                    }
                }
            }
            Check("no_windows_forms_calls_that_activate_the_window", bad.Length == 0 && scanned > 100, bad + "(" + scanned + " methods scanned)");
        }

        // Two moves close together: one "moved" word (the newer marker's), both lines; far apart: two.
        static void MarkerWordChecks()
        {
            using (Ui ui = new Ui(1.25f, false))
            using (Window w = new Window(ui, true))
            {
                w.Layout(new Size(1180, 860));
                MonitorView m = (MonitorView)w.Views[0];
                GraphsView g = m.Graphs;
                History h = w.App.History;
                g.UpdateScales();
                g.EnsureCache();
                int one = g.MarkerWords(ui).Count;
                h.AddMarker(h.Markers[h.MarkerCount - 1] + 3);      // 3 s after the demo's move
                g.EnsureCache();
                System.Collections.Generic.List<int> close = g.MarkerWords(ui);
                int newestX = g.Cache.MarkerX(h.Markers[h.MarkerCount - 1]);
                bool newestKept = close.Count == 1 && Math.Abs(close[0] - newestX) <= ui.Px(4) + ui.MovedWidth;
                h.AddMarker(h.NewestTime - 10);                      // far from both
                g.EnsureCache();
                int far = g.MarkerWords(ui).Count;
                Check("marker_words_never_overlap_newest_kept", one == 1 && newestKept && far == 2,
                      "one marker: " + one + " word(s); two 3 s apart: " + close.Count + " (newest kept " + newestKept + "); a third far away: " + far);
            }
        }

        // 5.18 and 12: the tooltip fits Windows' 63 characters for the largest plausible readings;
        // the one Run value's command for each combination of the two switches; the icon's dot in
        // the right colour, and the icons made for it released again.
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern int GetGuiResources(IntPtr process, int flags);

        static void TrayChecks()
        {
            int longest = 0;
            string longestText = "";
            double[] samples = { 0, 999, 1023 * 1024, 999.5 * MB, 1023.9 * MB, 9.99 * GB, 88.8 * GB, 99.95 * GB, 999.4 * GB, 1023.9 * GB, 9999 * GB };
            foreach (bool test in new bool[] { false, true })
                foreach (double k in samples)
                    foreach (double r in samples)
                    {
                        string s = Tray.TooltipText(test, k, r);
                        if (s.Length > longest) { longest = s.Length; longestText = s; }
                    }
            string normal = Tray.TooltipText(false, 17.2 * GB, 2.66 * GB), tst = Tray.TooltipText(true, 17.2 * GB, 2.66 * GB);
            Check("tray_tooltip_at_most_63_characters", longest <= Tray.MaxTooltip &&
                  normal == "PoolWatch: pool 17.2 GB, 2.66 GB of paged pool in RAM" && tst == "PoolWatch test: pool 17.2 GB, 2.66 GB of paged pool in RAM",
                  "longest " + longest + ": \"" + longestText + "\"; example \"" + normal + "\"");

            string exe = @"C:\Users\Some One\PoolWatch\PoolWatch.exe";
            string both = RunKey.Desired(true, true, exe), tray = RunKey.Desired(true, false, exe), logon = RunKey.Desired(false, true, exe),
                   none = RunKey.Desired(false, false, exe);
            Check("run_value_command_for_each_switch_combination",
                  both == "\"" + exe + "\" --tray" && tray == both && logon == "\"" + exe + "\" --logon" && none == null,
                  "both on: " + both + "; start only: " + tray + "; sign-in only: " + logon + "; neither: " + (none ?? "(no value)"));

            using (Ui ui = new Ui(1f, false))
            using (Bitmap plain = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(plain))
            {
                g.Clear(Color.FromArgb(0, 137, 111));
                IntPtr h = plain.GetHicon();
                using (Icon app = Icon.FromHandle(h))
                {
                    Color bad, warn, none2;
                    using (Bitmap b = Tray.Compose(app, 2, ui.P.Bad)) bad = b.GetPixel(24, 24);
                    using (Bitmap b = Tray.Compose(app, 1, ui.P.Warn)) warn = b.GetPixel(24, 24);
                    using (Bitmap b = Tray.Compose(app, 0, ui.P.Bad)) none2 = b.GetPixel(24, 24);
                    bool colours = Near(bad, ui.P.Bad) && Near(warn, ui.P.Warn) && Near(none2, Color.FromArgb(0, 137, 111));
                    // Building and releasing many dot icons must not leave user objects behind.
                    IntPtr me = System.Diagnostics.Process.GetCurrentProcess().Handle;
                    int before = GetGuiResources(me, 1);
                    for (int k = 0; k < 50; k++)
                    {
                        using (Bitmap b = Tray.Compose(app, 1 + k % 2, ui.P.Bad))
                        {
                            IntPtr hi = b.GetHicon();
                            Tray.DestroyIcon(hi);
                        }
                    }
                    int after = GetGuiResources(me, 1);
                    Check("tray_dot_colours_and_icons_released", colours && after - before <= 2,
                          "bad " + bad + ", warn " + warn + ", none " + none2 + "; user objects " + before + " -> " + after);
                }
                Tray.DestroyIcon(h);
            }
        }

        // Setting the value (section 8): the credit rule for one step, the order of the steps and
        // where they stop (driven through the stand-ins: no child is started and the live value is
        // never touched), and the method names.
        static void FltChecks()
        {
            const uint Off = 2147483647, Default = Flt.DefaultOff;
            string bad = "";
            Flt.StepVerdict C = Flt.StepVerdict.Credited, A = Flt.StepVerdict.AlreadyThere, N = Flt.StepVerdict.NotAccepted, U = Flt.StepVerdict.Unreadable;
            // wanted, before known, before, after known, after, the step says its call changed it -> verdict
            object[][] cases =
            {
                new object[] { 0u, true, Off, true, 0u, true, C, "the step set it" },
                new object[] { 0u, true, 0u, true, 0u, true, A, "already on before the step" },
                new object[] { 0u, true, Off, true, Off, true, N, "refused" },
                new object[] { 0u, true, Off, true, 0u, false, A, "somebody else set it during the step (01:06:09)" },
                new object[] { 0u, true, Off, true, Default, true, N, "changed, but not to the wanted value" },
                new object[] { 0u, false, 0u, true, 0u, true, U, "before unreadable" },
                new object[] { 0u, true, Off, false, 0u, true, U, "after unreadable" },
                new object[] { Default, true, 0u, true, Default, true, C, "switched off" },
                new object[] { Default, true, Default, true, Default, true, A, "already off" },
            };
            foreach (object[] c in cases)
            {
                Flt.StepVerdict v = Flt.Judge((uint)c[0], (bool)c[1], (uint)c[2], (bool)c[3], (uint)c[4], (bool)c[5]);
                if (v != (Flt.StepVerdict)c[6]) bad += c[7] + ": " + v + "; ";
            }
            Check("flt_step_attribution", bad.Length == 0, bad);

            bad = "";
            FakeFlt f = new FakeFlt();
            try
            {
                FltResult r;
                // Direct accepted: no child.
                r = f.Run(Off, "direct");
                if (r.Method != "direct" || r.FoundThere || f.Steps != "direct" || r.Before != Off || r.After != 0) bad += "direct: " + f.Describe(r) + "; ";
                // Direct refused, the plain child accepted: no debugged child.
                r = f.Run(Off, "child");
                if (r.Method != "child" || f.Steps != "direct,child") bad += "child: " + f.Describe(r) + "; ";
                // Both refused, the debugged child accepted.
                r = f.Run(Off, "debugged-child");
                if (r.Method != "debugged-child" || f.Steps != "direct,child,debugged-child") bad += "debugged child: " + f.Describe(r) + "; ";
                // All refused.
                r = f.Run(Off, "");
                if (r.Method != "" || r.FoundThere || r.Done || r.After != Off || f.Steps != "direct,child,debugged-child") bad += "refused: " + f.Describe(r) + "; ";
                // Somebody else sets 0 while the plain child runs (the child itself is refused): not
                // credited, found, and no debugged child after it.
                f.OthersDuringChild = true;
                r = f.Run(Off, "");
                f.OthersDuringChild = false;
                if (r.Method != "" || !r.FoundThere || r.After != 0 || f.Steps != "direct,child") bad += "others during the child: " + f.Describe(r) + "; ";
                // Somebody else sets 0 between the direct call and the child: no child at all.
                f.OthersAfterDirect = true;
                r = f.Run(Off, "");
                f.OthersAfterDirect = false;
                if (r.Method != "" || !r.FoundThere || f.Steps != "direct") bad += "others between steps: " + f.Describe(r) + "; ";
                // Already on: no step at all.
                r = f.Run(0, "direct");
                if (r.Method != "" || !r.FoundThere || f.Steps != "") bad += "already on: " + f.Describe(r) + "; ";
                // Stopped (Keep it on switched off) after the direct call: no child.
                f.StopAfterDirect = true;
                r = f.Run(Off, "child");
                f.StopAfterDirect = false;
                if (r.Method != "" || f.Steps != "direct") bad += "stopped: " + f.Describe(r) + "; ";
            }
            finally
            {
                f.Dispose();
            }
            Check("flt_steps_in_order_and_credit", bad.Length == 0, bad);

            string exe = @"C:\Users\x\PoolWatch\PoolWatch.exe";
            string names = Flt.MethodName(Flt.StepDirect) + "," + Flt.MethodName(Flt.StepChild) + "," + Flt.MethodName(Flt.StepDebuggedChild) + "|" +
                           Flt.LogMethod("direct") + "," + Flt.LogMethod("child") + "," + Flt.LogMethod("debugged-child");
            string normal = Flt.ChildCommand(exe, 0, false), test = Flt.ChildCommand(exe, 0, true);
            bool codes = Flt.ChildChanged == 0 && Flt.ChildRefused == 1 && Flt.ChildAlreadyThere != ErrorLog.ExitCode &&
                         Flt.ChildAlreadyThere != 0 && Flt.ChildAlreadyThere != 1 && Flt.ChildAlreadyThere != 2;
            Check("flt_method_names",
                  names == "direct,child,debugged-child|direct,child,debugged child" &&
                  normal == "\"" + exe + "\" --flt-child 0" && test == "\"" + exe + "\" --test-mode --flt-child 0" &&
                  Flt.ResultLine(0, 0, true, "child") == "live=0 requested=0 applied=True method=child" && codes,
                  names + " | " + normal + " | " + test);
        }

        // When Windows will not let PoolWatch switch it on (section 8, 5.18): the call at the very
        // start, the one notification per stretch of waiting, the warn dot and the tooltip, and the
        // log's limit on refused attempts.
        static void HeldOffChecks()
        {
            const uint Off = 2147483647;
            string modes = "";
            foreach (string m in new string[] { null, "--background", "--TRAY", "--shot", "--workaround", "--logon", "--flt-child", "--quit", "--selftest" })
                if (FltAtStart.ForMode(m)) modes += (m ?? "plain") + " ";
            bool tries = FltAtStart.ShouldTry(true, true, Off, false) && !FltAtStart.ShouldTry(false, true, Off, false) &&
                         !FltAtStart.ShouldTry(true, true, 0, false) && !FltAtStart.ShouldTry(true, false, Off, false) &&
                         !FltAtStart.ShouldTry(true, true, Off, true);
            Check("apply_at_start_decision", modes == "plain --background --TRAY " && tries, "modes: " + modes + "; decisions " + tries);

            // Waiting 10..99 (off): the notice at 40 only; a second stretch 150..199: at 180; a stretch
            // that ends after 29 s (300..329): none.
            OffNotice n = new OffNotice();
            System.Collections.Generic.List<int> sent = new System.Collections.Generic.List<int>();
            for (int t = 0; t < 400; t++)
            {
                bool waiting = (t >= 10 && t < 100) || (t >= 150 && t < 200) || (t >= 300 && t < 330);
                if (n.Step(waiting, waiting, t)) sent.Add(t);
            }
            string ns = string.Join(",", sent.ConvertAll(x => x.ToString()).ToArray());
            Check("workaround_off_notice_decision", ns == "40,180" && Words.WorkaroundOffNotice ==
                  "The token-leak workaround is off, and Windows will not let PoolWatch switch it on from the background. Open PoolWatch and it will switch it on.",
                  "notices at " + ns);

            int longest = 0;
            string longestText = "", wrong = "";
            double[] samples = { 0, 999, 1023 * 1024, 999.5 * MB, 1023.9 * MB, 9.99 * GB, 88.8 * GB, 99.95 * GB, 999.4 * GB, 1023.9 * GB, 9999 * GB };
            foreach (bool test in new bool[] { false, true })
                foreach (double k in samples)
                    foreach (double r in samples)
                    {
                        string s = Tray.TooltipText(test, k, r, true);
                        if (s.Length > longest) { longest = s.Length; longestText = s; }
                        if (!s.EndsWith(Tray.OffSuffix)) wrong = s;
                    }
            string normal = Tray.TooltipText(false, 17.2 * GB, 2.66 * GB, true), tst = Tray.TooltipText(true, 17.2 * GB, 2.66 * GB, true);
            string dots = "";
            foreach (bool held in new bool[] { true, false })
                for (int leak = -1; leak <= 2; leak++) dots += Tray.DotLevel(leak, held);
            Check("tray_warn_dot_and_tooltip_while_workaround_off",
                  longest <= Tray.MaxTooltip && wrong.Length == 0 &&
                  normal == "PoolWatch: pool 17.2 GB, 2.66 GB paged in RAM, workaround off" &&
                  tst == "PoolWatch test: pool 17.2 GB, 2.66 GB in RAM, workaround off" &&
                  Tray.TooltipText(false, double.NaN, double.NaN, true) == "PoolWatch: workaround off" &&
                  Tray.TooltipText(false, 17.2 * GB, 2.66 * GB, false) == "PoolWatch: pool 17.2 GB, 2.66 GB of paged pool in RAM" &&
                  dots == "11120012",
                  "longest " + longest + ": \"" + longestText + "\"; \"" + normal + "\"; \"" + tst + "\"; dots " + dots + (wrong.Length > 0 ? "; no suffix: " + wrong : ""));

            // Refused full attempts: the first six, then at most one every 10 minutes (attempts as the
            // waiting makes them: 15, 35, 75, 135, then every 60 s); a new stretch logs again.
            KeepState ks = new KeepState();
            System.Collections.Generic.List<string> logged = new System.Collections.Generic.List<string>();
            System.Collections.Generic.List<int> times = new System.Collections.Generic.List<int> { 0, 1, 2, 3, 4, 5, 15, 35, 75 };
            for (int t = 135; t < 1900; t += 60) times.Add(t);
            foreach (int t in times) if (ks.LogRefusal(t)) logged.Add(t.ToString());
            bool waitingSaid;
            ks.Step(true, true, 0, 1990, out waitingSaid);     // found 0: the stretch ends
            string first = string.Join(",", logged.ToArray());
            logged.Clear();
            foreach (int t in new int[] { 2000, 2001 }) if (ks.LogRefusal(t)) logged.Add(t.ToString());
            string again = string.Join(",", logged.ToArray());
            Check("refused_attempt_log_throttle", first == "0,1,2,3,4,5,615,1215,1815" && again == "2000,2001",
                  "logged at " + first + " | after the value was found 0: " + again);
        }

        // The stand-ins behind flt_steps_in_order_and_credit: a value of its own, a direct call and
        // children that accept or refuse as told, and somebody else who may set 0 at a chosen moment.
        sealed class FakeFlt : IDisposable
        {
            public uint Value;
            public string Accepts = "";
            public bool OthersDuringChild, OthersAfterDirect, StopAfterDirect;
            readonly System.Collections.Generic.List<string> steps = new System.Collections.Generic.List<string>();
            bool directDone;

            public string Steps { get { return string.Join(",", steps.ToArray()); } }

            public FakeFlt()
            {
                Flt.HarnessLive = delegate
                {
                    if (OthersAfterDirect && directDone && steps.Count == 1 && readsAfterDirect++ == 1) Value = 0;
                    return Value;
                };
                Flt.HarnessSet = delegate(uint v)
                {
                    steps.Add("direct");
                    directDone = true;
                    if (Accepts == "direct") Value = v;
                };
                Flt.HarnessChild = delegate(int step, uint v)
                {
                    string name = Flt.MethodName(step);
                    steps.Add(name);
                    if (OthersDuringChild && step == Flt.StepChild)
                    {
                        Value = 0;
                        return Flt.ChildRefused;
                    }
                    if (Accepts != name) return Flt.ChildRefused;
                    Value = v;
                    return Flt.ChildChanged;
                };
            }

            int readsAfterDirect;

            public FltResult Run(uint start, string accepts)
            {
                Value = start;
                Accepts = accepts;
                steps.Clear();
                directDone = false;
                readsAfterDirect = 0;
                return Flt.Apply(0, Flt.StepDirect, Flt.StepDebuggedChild, delegate { return StopAfterDirect && directDone; });
            }

            public string Describe(FltResult r)
            {
                return "method \"" + r.Method + "\", found " + r.FoundThere + ", " + WorkaroundLog.Value(r.Before) + " -> " +
                       WorkaroundLog.Value(r.After) + ", steps " + Steps;
            }

            public void Dispose()
            {
                Flt.HarnessLive = null;
                Flt.HarnessSet = null;
                Flt.HarnessChild = null;
            }
        }

        // Keep it on (section 8): the watcher's decisions for value sequences, the log line and its
        // size bound, the Starting-up window of 5.7, and the session structure behind it.
        static void KeepChecks()
        {
            const uint Off = 2147483647;
            string bad = "";
            bool waitingSaid;
            KeepAction a;

            // Always 0: never anything.
            KeepState s = new KeepState();
            for (int t = 0; t < 30; t++) if (s.Step(true, true, 0, t, out waitingSaid) != KeepAction.None) { bad += "action while on; "; break; }

            // Off once, the attempt holds: one attempt, the check at the next tick, then quiet.
            s = new KeepState();
            int attempts = 0, others = 0;
            uint[] seq = { Off, 0, 0, 0, 0 };
            for (int t = 0; t < seq.Length; t++)
            {
                a = s.Step(true, true, seq[t], t, out waitingSaid);
                if (a == KeepAction.Attempt) { attempts++; s.AttemptDone(); }
                else if (a != KeepAction.None) others++;
            }
            if (attempts != 1 || others != 0 || s.FailedInRow != 0 || s.Waiting) bad += "hold: " + attempts + " attempts, " + others + " other; ";

            // Held off for 150 ticks (Windows refusing): six full attempts in a row, "waiting" once,
            // then full attempts 10, 20, 40 and 60 s apart (at 15, 35, 75, 135) and the direct call
            // alone on every other tick; the value found 0 ends the waiting.
            s = new KeepState();
            int said = 0;
            System.Collections.Generic.List<int> full = new System.Collections.Generic.List<int>();
            string directGaps = "";
            for (int t = 0; t < 200; t++)
            {
                uint live = t < 150 ? Off : 0;
                a = s.Step(true, true, live, t, out waitingSaid);
                if (waitingSaid) said++;
                if (a == KeepAction.Attempt) { full.Add(t); s.AttemptDone(); }
                bool wantDirect = t >= 6 && t < 150 && t != 15 && t != 35 && t != 75 && t != 135;
                if ((a == KeepAction.DirectTry) != wantDirect) directGaps += t + " ";
            }
            string ws = string.Join(",", full.ConvertAll(x => x.ToString()).ToArray());
            if (ws != "0,1,2,3,4,5,15,35,75,135" || said != 1 || directGaps.Length > 0 || s.Waiting || s.FailedInRow != 0)
                bad += "waiting: full attempts at " + ws + ", \"waiting\" " + said + " times, direct tries wrong at " + directGaps + "; ";

            // A direct try that holds ends the waiting; a later stretch starts again with full
            // attempts and says "waiting" again.
            s = new KeepState();
            said = 0;
            full.Clear();
            for (int t = 0; t < 40; t++)
            {
                uint live = (t <= 20 || t >= 30) ? Off : 0;   // the direct try at 20 held
                a = s.Step(true, true, live, t, out waitingSaid);
                if (waitingSaid) said++;
                if (a == KeepAction.Attempt) { full.Add(t); s.AttemptDone(); }
                if (t == 25 && s.Waiting) bad += "still waiting after the value was found 0; ";
            }
            ws = string.Join(",", full.ConvertAll(x => x.ToString()).ToArray());
            if (ws != "0,1,2,3,4,5,15,30,31,32,33,34,35" || said != 2) bad += "after a direct try: full attempts at " + ws + ", \"waiting\" " + said + " times; ";

            // Busy: never a second attempt, nor a direct try, while one runs (also while waiting).
            s = new KeepState();
            int busy = 0;
            for (int t = 0; t < 10; t++) if (s.Step(true, true, Off, t, out waitingSaid) != KeepAction.None) busy++;
            if (busy != 1) bad += "busy: " + busy + " actions; ";
            s = new KeepState();
            busy = 0;
            for (int t = 0; t < 30; t++)
            {
                a = s.Step(true, true, Off, t, out waitingSaid);
                if (t > 15 && a != KeepAction.None) busy++;
                if (a == KeepAction.Attempt && t < 15) s.AttemptDone();   // the attempt at 15 keeps running
            }
            if (busy != 0) bad += "busy while waiting: " + busy + " actions; ";

            // By hand: with the switch off nothing happens, and switching it off ends the waiting.
            s = new KeepState();
            for (int t = 0; t < 10; t++) if (s.Step(false, true, Off, t, out waitingSaid) != KeepAction.None) { bad += "action while off; "; break; }
            s = new KeepState();
            for (int t = 0; t < 20; t++) if (s.Step(true, true, Off, t, out waitingSaid) == KeepAction.Attempt) s.AttemptDone();
            if (!s.Waiting) bad += "not waiting after six failures; ";
            s.Step(false, true, Off, 20, out waitingSaid);
            if (s.Waiting || s.FailedInRow != 0) bad += "switch off does not reset; ";
            if (s.Step(true, true, Off, 21, out waitingSaid) != KeepAction.Attempt) bad += "switch back on does not act at once; ";
            // An unreadable value: nothing.
            s = new KeepState();
            if (s.Step(true, false, Off, 0, out waitingSaid) != KeepAction.None) bad += "action on an unreadable value; ";
            Check("keep_it_on_decisions", bad.Length == 0, bad);

            DateTime at = new DateTime(2026, 11, 29, 0, 6, 0);
            string line = WorkaroundLog.Line(at, "found off", "0", "2147483647", "chrome.exe (pid 4242)");
            string big = new string('x', 70 * 1024) + "\r\nlast line\r\n";
            string bounded = WorkaroundLog.Bound(big);
            Check("workaround_log_line_and_size_bound",
                  line == "2026-11-29 00:06:00 found off; live 0 -> 2147483647; foreground: chrome.exe (pid 4242)" &&
                  bounded.Length <= WorkaroundLog.Limit && bounded.EndsWith("last line\r\n") && WorkaroundLog.Bound("short") == "short",
                  "line \"" + line + "\", bounded to " + bounded.Length);

            DateTime signedIn = new DateTime(2026, 11, 28, 23, 53, 5);
            bool early = SignIn.StartingUp(signedIn, signedIn.AddMinutes(10).AddSeconds(-1));
            bool late = SignIn.StartingUp(signedIn, signedIn.AddMinutes(10));
            Check("starting_up_for_the_first_10_minutes", early && !late && MonitorView.MarkWord(MonitorView.StartingUpLevel) == "Starting up",
                  "9 min 59 s: " + early + ", 10 min: " + late);

            // The session structure's offsets: its own clock reads now, and the sign-in time lies
            // between the time Windows started and now.
            DateTime sessionNow = SignIn.SessionCurrentTime(), signIn = SignIn.Time(), boot = SignIn.BootTime();
            bool layout = Math.Abs((sessionNow - DateTime.Now).TotalMinutes) < 2;
            bool order = signIn <= DateTime.Now.AddMinutes(1) && signIn >= boot.AddMinutes(-2);
            Check("sign_in_time_from_the_session", layout && order,
                  "session clock " + sessionNow.ToString("u") + ", sign-in " + signIn.ToString("u") + ", Windows started " + boot.ToString("u"));
        }

        static bool Near(Color a, Color b)
        {
            return Math.Abs(a.R - b.R) <= 8 && Math.Abs(a.G - b.G) <= 8 && Math.Abs(a.B - b.B) <= 8;
        }

        static void Selectable(Control parent, System.Collections.Generic.List<string> found)
        {
            foreach (Control c in parent.Controls)
            {
                if (c.CanSelect) found.Add(c.Text.Length > 0 ? c.Text : c.GetType().Name);
                Selectable(c, found);
            }
        }

        // --- layout (5.4, 12) -------------------------------------------------------------------

        sealed class Window : IDisposable
        {
            public readonly AppState App = new AppState();
            public readonly TopBar Bar;
            public readonly ViewBase[] Views;

            public Window(Ui ui, bool demo)
            {
                App.Skin.Ui = ui;
                App.Skin.Anim.Enabled = false;
                App.PhysTotalBytes = 61.6 * GB;
                if (demo) Demo.Fill(App, false);
                Bar = new TopBar(App);
                Views = new ViewBase[] { new MonitorView(App), new TagsView(App), new ScheduleView(App), new SettingsView(App) };
                foreach (ViewBase v in Views) v.SyncState();
            }

            public void Layout(Size client)
            {
                MainForm.LayoutInto(App.Skin.Ui, Bar, Views, client, true);
            }

            public string Signature(int view)
            {
                return Bar.Bounds + " " + Views[view].LayoutSignature();
            }

            public void Dispose()
            {
                Bar.Dispose();
                foreach (ViewBase v in Views) v.Dispose();
                App.Skin.Ui = null;
            }
        }

        static readonly Size[] layoutSizes = { new Size(960, 620), new Size(1079, 700), new Size(1080, 700), new Size(1180, 860), new Size(2000, 1300) };

        static void LayoutChecks()
        {
            float[] scales = { 1f, 1.25f, 1.5f, 2f };
            string[] names = { "monitor", "tags", "schedule", "settings" };
            foreach (float s in scales)
            {
                string at = s.ToString("0.##", CultureInfo.InvariantCulture);
                using (Ui ui = new Ui(s, true))
                using (Window w = new Window(ui, true))
                {
                    for (int v = 0; v < 4; v++)
                    {
                        string bad = "", bill = "", fit = "";
                        foreach (Size z in layoutSizes)
                        {
                            Size client = new Size(Px(z.Width, s), Px(z.Height, s));
                            w.Layout(client);
                            string tag = z.Width + "x" + z.Height + ": ";
                            string b = ControlsBad(w.Bar, w.Views[v], client);
                            if (b.Length > 0) bad += tag + b;
                            if (v == 0)
                            {
                                MonitorView m = (MonitorView)w.Views[0];
                                if (m.BillVisible != (z.Width >= 1080)) bill += tag + "bill " + m.BillVisible + ";";
                            }
                            string f = w.Views[v].Overflow();
                            if (f.Length > 0) fit += tag + f;
                        }
                        Check("layout_" + names[v] + "_controls_inside_and_apart_at_" + at, bad.Length == 0, bad);
                        Check("layout_" + names[v] + "_content_fits_at_" + at, fit.Length == 0, fit);
                        if (v == 0) Check("layout_bill_pane_from_1080_px_at_" + at, bill.Length == 0, bill);
                    }

                    // Resizing through other sizes gives the same layout as going straight there.
                    Size[] seq = { new Size(1180, 860), new Size(960, 620), new Size(1180, 860), new Size(2000, 1300), new Size(1180, 860) };
                    string seqBad = "";
                    for (int v = 0; v < 4; v++)
                    {
                        foreach (Size z in seq)
                        {
                            Size client = new Size(Px(z.Width, s), Px(z.Height, s));
                            w.Layout(client);
                            string got = w.Signature(v);
                            using (Window fresh = new Window(ui, true))
                            {
                                fresh.Layout(client);
                                string want = fresh.Signature(v);
                                if (got != want) seqBad += names[v] + " " + z.Width + "x" + z.Height + " differs " + FirstDifference(got, want) + "; ";
                            }
                        }
                    }
                    Check("layout_resize_sequence_matches_fresh_layout_at_" + at, seqBad.Length == 0, seqBad);

                    // The top bar: tabs, "Show last" and the live text never collide.
                    string barBad = "";
                    foreach (Size z in layoutSizes)
                    {
                        w.Layout(new Size(Px(z.Width, s), Px(z.Height, s)));
                        string b = w.Bar.Overflow();
                        if (b.Length > 0) barBad += z.Width + "x" + z.Height + ": " + b;
                    }
                    Check("layout_top_bar_fits_at_" + at, barBad.Length == 0, barBad);

                    // 5.7 part 7 fits at the default size (the tags part may then not).
                    w.Layout(new Size(Px(1180, s), Px(860, s)));
                    Check("v21_layout_memory_part_fits_at_default_at_" + at, ((MonitorView)w.Views[0]).PartsShown, w.Views[0].LayoutSignature());
                    // The status line after a move by hand, take-back sentence included, is not cut at
                    // the default size (spec 6, step 4).
                    double big = 88.8 * GB;
                    string moved = Words.MovedByHand(big, big, big, big);
                    int movedW = ui.Note.Width(moved), room = w.Views[0].StatusRoom(true);
                    Check("v21_moved_message_fits_status_line_at_default_at_" + at, movedW <= room, movedW + " > " + room);
                }
            }
        }

        static int Px(double v, float s) { return (int)Math.Round(v * s); }

        static string FirstDifference(string a, string b)
        {
            int i = 0;
            while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
            int from = Math.Max(0, i - 40);
            return "(after resizing: ..." + a.Substring(from, Math.Min(a.Length - from, 90)) + "... fresh: ..." +
                   b.Substring(from, Math.Min(b.Length - from, 90)) + "...)";
        }

        // Every visible control (leaf windows: tabs, segments, switches, buttons, links, fields and
        // the graphs) lies inside the client area, and no two overlap.
        static string ControlsBad(TopBar bar, ViewBase view, Size client)
        {
            System.Collections.Generic.List<Rectangle> rects = new System.Collections.Generic.List<Rectangle>();
            System.Collections.Generic.List<string> names = new System.Collections.Generic.List<string>();
            Collect(bar, bar.Location, rects, names);
            Collect(view, view.Location, rects, names);
            Rectangle area = new Rectangle(Point.Empty, client);
            string bad = "";
            for (int i = 0; i < rects.Count; i++)
            {
                if (!area.Contains(rects[i])) bad += names[i] + " " + rects[i] + " outside; ";
                for (int j = i + 1; j < rects.Count; j++)
                {
                    if (rects[i].IntersectsWith(rects[j])) bad += names[i] + " overlaps " + names[j] + "; ";
                }
            }
            return bad;
        }

        static void Collect(Control parent, Point origin, System.Collections.Generic.List<Rectangle> rects, System.Collections.Generic.List<string> names)
        {
            foreach (Control c in parent.Controls)
            {
                if (!c.Visible) continue;
                Rectangle r = new Rectangle(origin.X + c.Left, origin.Y + c.Top, c.Width, c.Height);
                if (c is SegmentGroup)
                {
                    Collect(c, r.Location, rects, names);
                    continue;
                }
                if (c is PwControl || c is GraphsView)
                {
                    rects.Add(r);
                    names.Add(c.Text);
                }
            }
        }
    }
}
