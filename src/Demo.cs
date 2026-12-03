// Fixed synthetic data for --shot --demo: two hours of history, one trim marker, a tag table and a
// status line, plus a fixed clock and automatic-run state, so screenshots are reproducible and show every element.
using System;

namespace PoolWatch
{
    // Tag source over plain arrays, for --demo and the self-test.
    internal sealed class ArrayTagSource : ITagSource
    {
        public uint[] Key, PA, PF, NA, NF;
        public long[] PU, NU;

        public ArrayTagSource(int n)
        {
            Key = new uint[n]; PA = new uint[n]; PF = new uint[n]; NA = new uint[n]; NF = new uint[n];
            PU = new long[n]; NU = new long[n];
        }

        public int TagEntryCount { get { return Key.Length; } }
        public uint TagKey(int i) { return Key[i]; }
        public uint PagedAllocs(int i) { return PA[i]; }
        public uint PagedFrees(int i) { return PF[i]; }
        public long PagedBytes(int i) { return PU[i]; }
        public uint NonPagedAllocs(int i) { return NA[i]; }
        public uint NonPagedFrees(int i) { return NF[i]; }
        public long NonPagedBytes(int i) { return NU[i]; }

        public void Set(int i, string tag, int pool, uint objects, long bytes)
        {
            Key[i] = Tags.Make(tag);
            uint frees = 1000000u + (uint)i * 7919u;
            if (pool == 0) { PF[i] = frees; PA[i] = unchecked(frees + objects); PU[i] = bytes; }
            else { NF[i] = frees; NA[i] = unchecked(frees + objects); NU[i] = bytes; }
        }
    }

    internal static class Demo
    {
        const double GB = 1024.0 * 1024 * 1024, MB = 1024.0 * 1024;

        static uint seed;

        static double Noise()
        {
            seed = unchecked(seed * 1664525u + 1013904223u);
            return ((seed >> 8) / 16777216.0) * 2 - 1;
        }

        public static void Fill(AppState app, bool autoOff)
        {
            app.Demo = true;
            History h = app.History;
            h.Clear();
            app.PhysTotalBytes = 61.6 * GB;
            app.ResidentAvailable = true;
            seed = 20261128;

            const int n = 7200;
            double last = n - 1;
            double tTrim = last - 130;
            double[] v = new double[History.SeriesCount];
            double held = 3710455 - 21.0 * last;
            double residentBefore = 0, inUseBefore = 0, residentAfter = 0, inUseAfter = 0;
            for (int i = 0; i < n; i++)
            {
                double t = i;
                double f = t / last;
                double paged = 11.1 - 0.85 * (1 - f) + 0.04 * (Math.Sin(t / 240) - Math.Sin(last / 240)) + 0.004 * Noise();
                // Memory in use drops by 2.4 GB at the trim and climbs back to 30.4 GB by "now".
                double resident;
                double inUse = 28.0 + 0.5 * (Math.Sin(t / 900) - Math.Sin(last / 900)) + 0.05 * Noise();
                // What a move pushes out waits on the modified list for a while (section 4).
                double modified = 0.25 + 0.02 * Noise();
                if (t < tTrim)
                {
                    resident = 2.0 + 1.35 * (t / tTrim) + 0.01 * Noise();
                    inUse += 2.4;
                }
                else
                {
                    double k = (1 - Math.Exp(-(t - tTrim) / 45)) / (1 - Math.Exp(-130 / 45.0));
                    resident = 0.95 + (2.31 - 0.95) * k + 0.005 * Noise();
                    inUse += 2.4 * k;
                    modified += 2.2 * Math.Exp(-(t - tTrim) / 40);
                }
                v[History.SPaged] = paged * GB;
                v[History.SResident] = Math.Min(paged, resident) * GB;
                v[History.SNonPaged] = (5.62 + 0.18 * f + 0.005 * Noise()) * GB;
                double burst = (i % 300) < 6 ? 40 : 0;
                v[History.SProcStarts] = Math.Max(0, 48 + 10 * Noise() + burst);
                v[History.STokGraph] = 21 + 3 * Noise() + burst * 0.4;
                v[History.STokReadout] = 21 + 0.6 * Noise();
                v[History.STokAge] = 600 + t;
                held += 21;
                v[History.STokHeld] = Math.Round(held);
                v[History.SInUse] = inUse * GB;
                v[History.SModified] = modified * GB;
                v[History.SAvail] = app.PhysTotalBytes - v[History.SInUse] - v[History.SModified];
                v[History.SCached] = (9.7 + 0.3 * Math.Sin(t / 600) + 0.02 * Noise()) * GB;
                v[History.SCommit] = (74.2 + 0.8 * (Math.Sin(t / 1100) - Math.Sin(last / 1100)) + 0.03 * Noise()) * GB;
                v[History.SCommitLimit] = 87.1 * GB;
                double cpu = Math.Max(2, Math.Min(95, 23 + 9 * Noise() + burst * 0.5));
                v[History.SCpu] = cpu;
                v[History.SCpuKernel] = Math.Min(cpu, Math.Max(1, 15 + 5 * Noise() + burst * 0.3));
                h.AddRaw(t, v);
                if (i == (int)tTrim - 1) { residentBefore = v[History.SResident]; inUseBefore = v[History.SInUse]; }
                if (i == (int)tTrim + 5) { residentAfter = v[History.SResident]; inUseAfter = v[History.SInUse]; }
            }
            h.AddMarker(tTrim);

            // The bill pane's Memory in use part (5.7, part 7), as a refresh at "now" would leave it.
            string[] programs = { "WSL and Docker", "chrome", "Code" };
            double[] programBytes = { 5.84 * GB, 3.62 * GB, 2.95 * GB };
            app.Parts.Set(v[History.SInUse], true, programs, programBytes, 6.12 * GB, v[History.SResident], v[History.SNonPaged], 1.88 * GB);
            app.FixLine = WindowsFix.Line(26200, 8655);

            // Tag table: a snapshot 60 s before "now", then the table built against it.
            string[] tags = { "Toke", "File", "SeAt", "D2d ", "SeTd", "MmSt", "Ntff", "CM31", "Proc", "Thre", "Even", "FMfn", "EtwB", "SeTl" };
            int[] pool = { 0, 1, 0, 0, 0, 0, 0, 0, 1, 1, 1, 0, 1, 1 };
            double[] size = { 6.41 * GB, 3.12 * GB, 1.2 * GB, 874 * MB, 611 * MB, 512 * MB, 391 * MB, 310 * MB, 220 * MB, 180 * MB, 95 * MB, 88 * MB, 70 * MB, 64 * MB };
            uint[] objects = { 3710455, 8380463, 3712010, 3100221, 1850340, 140220, 380118, 18004, 92100, 180330, 410020, 51210, 1204, 3710390 };
            int[] perMinute = { 1260, 0, 1262, 0, 630, -38, 12, 2, 4, 20, -3, 1, 0, 1260 };
            ArrayTagSource before = new ArrayTagSource(tags.Length);
            ArrayTagSource now = new ArrayTagSource(tags.Length);
            for (int i = 0; i < tags.Length; i++)
            {
                double bytesPerObject = objects[i] > 0 ? size[i] / objects[i] : 0;
                long dBytes = (long)Math.Round(perMinute[i] * bytesPerObject);
                now.Set(i, tags[i], pool[i], objects[i], (long)size[i]);
                before.Set(i, tags[i], pool[i], unchecked((uint)(objects[i] - perMinute[i])), (long)size[i] - dBytes);
            }
            app.TagBook.TakeSnapshot(before, last - 60);
            bool provisional;
            app.RowCount = app.TagBook.BuildTop(now, last, app.SortGrowth, app.Rows, out provisional);
            app.RowsProvisional = provisional;

            app.TagsInUse = 3564;
            app.LargestKey = Tags.Make("Toke");
            app.LargestBytes = (long)size[0];

            app.FltKnown = true;
            app.FltLive = 0;
            app.SignInChecked = true;
            app.StartWithWindows = true;
            // Long after sign-in, so the pictures show a verdict (--signed-in-ago changes it).
            app.SignInTime = app.DemoNow.AddHours(-2);
            app.Status = Words.MovedByHand(residentBefore, residentAfter, inUseBefore, inUseAfter);
            app.StatusKind = StatusKind.Success;
            app.StatusTime = app.DemoNow.AddSeconds(-125);

            // Automatic runs: on, every hour, next run 15:05, with one run log entry of each kind;
            // or off with an empty log.
            DateTime clock = app.DemoNow;
            app.Auto = new AutoSettings();
            app.Auto.On = !autoOff;
            TaskState st = new TaskState();
            st.Exists = st.Installed = st.Current = st.Enabled = true;
            st.Active = !autoOff;
            st.Triggers = autoOff ? 0 : 1;
            st.RunLevel = 1;
            st.NextRun = autoOff ? DateTime.MinValue : new DateTime(2026, 11, 28, 15, 5, 0, DateTimeKind.Local);
            app.Task = st;
            app.RunLog.Clear();
            if (!autoOff)
            {
                app.RunLog.Add(Entry(clock.AddSeconds(-130), false, RunResult.Moved, residentBefore, residentAfter, inUseBefore, inUseAfter, 0, 4096));
                app.RunLog.Add(Entry(new DateTime(2026, 11, 28, 14, 5, 2), true, RunResult.Moved, 3.31 * GB, 0.97 * GB, 30.9 * GB, 28.4 * GB, 0, 4096));
                app.RunLog.Add(Entry(new DateTime(2026, 11, 28, 13, 5, 1), true, RunResult.Low, 1.84 * GB, 1.84 * GB, 27.2 * GB, 27.2 * GB, 0, 4096));
                app.RunLog.Add(Entry(new DateTime(2026, 11, 28, 12, 5, 0), true, RunResult.FullScreen, 4.6 * GB, 4.6 * GB, 31.0 * GB, 31.0 * GB, 0, 4096));
                app.RunLog.Add(Entry(new DateTime(2026, 11, 28, 11, 5, 3), true, RunResult.Moved, 4.12 * GB, 4.15 * GB, 29.8 * GB, 29.9 * GB, 0, 4096));
                app.RunLog.Add(Entry(new DateTime(2026, 11, 27, 22, 5, 0), true, RunResult.Failed, 5.02 * GB, 5.02 * GB, 32.4 * GB, 32.4 * GB, 0xC0000061, 4096));
            }
        }

        static RunEntry Entry(DateTime local, bool auto, RunResult result, double rb, double ra, double ub, double ua, uint status, int limit)
        {
            RunEntry e = new RunEntry();
            e.Utc = DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
            e.Auto = auto;
            e.Result = result;
            e.ResBefore = (long)rb;
            e.ResAfter = (long)ra;
            e.UseBefore = (long)ub;
            e.UseAfter = (long)ua;
            e.Status = status;
            e.LimitMB = limit;
            return e;
        }
    }
}
