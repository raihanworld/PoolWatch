// Two hours of samples in preallocated ring buffers, plotted by timestamp so a change of update
// speed never bends the time axis. Also the per-pixel decimation and the scale rounding rules.
using System;
using System.Drawing;

namespace PoolWatch
{
    internal sealed class History
    {
        public const int SPaged = 0, SResident = 1, SNonPaged = 2, SProcStarts = 3, STokGraph = 4,
                         STokReadout = 5, STokHeld = 6, SInUse = 7, SAvail = 8, SCached = 9, SCommit = 10,
                         SCommitLimit = 11, SCpu = 12, SCpuKernel = 13, STokAge = 14, SModified = 15, SeriesCount = 16;

        // Two hours at the fastest update speed (0.5 s), plus a little headroom.
        public const int DefaultCapacity = 7200 * 2 + 64;

        public readonly int Capacity;
        readonly double[] time;
        readonly double[][] values;
        int head;
        public int Count;
        public long TotalAdded;

        public const int MaxMarkers = 16;
        public readonly double[] Markers = new double[MaxMarkers];
        public int MarkerCount;

        public History(int capacity)
        {
            Capacity = capacity;
            time = new double[capacity];
            values = new double[SeriesCount][];
            for (int s = 0; s < SeriesCount; s++) values[s] = new double[capacity];
        }

        public void Clear()
        {
            head = 0;
            Count = 0;
            TotalAdded = 0;
            MarkerCount = 0;
        }

        public void Add(Sample s)
        {
            int i = Slot();
            time[i] = s.Time;
            values[SPaged][i] = s.PagedBytes;
            values[SResident][i] = s.PagedResidentBytes;
            values[SNonPaged][i] = s.NonPagedBytes;
            values[SProcStarts][i] = s.ProcessStartsPerSec;
            values[STokGraph][i] = s.TokensLeakedGraph;
            values[STokReadout][i] = s.TokensLeakedReadout;
            values[STokAge][i] = s.TokenHistorySeconds;
            values[STokHeld][i] = s.TokensHeld;
            values[SInUse][i] = s.InUseBytes;
            values[SAvail][i] = s.AvailableBytes;
            values[SCached][i] = s.CachedBytes;
            values[SModified][i] = s.ModifiedBytes;
            values[SCommit][i] = s.CommitBytes;
            values[SCommitLimit][i] = s.CommitLimitBytes;
            values[SCpu][i] = s.CpuTotalPct;
            values[SCpuKernel][i] = s.CpuKernelPct;
        }

        // Used by --demo and the self-test to add synthetic points.
        public void AddRaw(double t, double[] v)
        {
            int i = Slot();
            time[i] = t;
            for (int s = 0; s < SeriesCount; s++) values[s][i] = v[s];
        }

        int Slot()
        {
            int i = (head + Count) % Capacity;
            if (Count == Capacity) head = (head + 1) % Capacity; else Count++;
            TotalAdded++;
            return i;
        }

        public double Time(int logical)
        {
            return time[(head + logical) % Capacity];
        }

        public double Value(int series, int logical)
        {
            return values[series][(head + logical) % Capacity];
        }

        public double NewestTime
        {
            get { return Count == 0 ? 0 : Time(Count - 1); }
        }

        // Sequence number of a logical index, stable while new samples arrive.
        public long SequenceOf(int logical) { return TotalAdded - Count + logical; }

        public int LogicalOf(long sequence)
        {
            long l = sequence - (TotalAdded - Count);
            return (l < 0 || l >= Count) ? -1 : (int)l;
        }

        // First logical index whose time is at or after t (Count if none).
        public int FirstAtOrAfter(double t)
        {
            int lo = 0, hi = Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (Time(mid) < t) lo = mid + 1; else hi = mid;
            }
            return lo;
        }

        public int Nearest(double t)
        {
            if (Count == 0) return -1;
            int i = FirstAtOrAfter(t);
            if (i >= Count) return Count - 1;
            if (i == 0) return 0;
            return (t - Time(i - 1) <= Time(i) - t) ? i - 1 : i;
        }

        // Largest value of a series in [tLeft, end]; 0 when nothing is known.
        public double MaxFrom(int series, double tLeft)
        {
            double m = 0;
            double[] v = values[series];
            for (int i = FirstAtOrAfter(tLeft); i < Count; i++)
            {
                double x = v[(head + i) % Capacity];
                if (x > m) m = x;
            }
            return m;
        }

        public void AddMarker(double t)
        {
            if (MarkerCount == MaxMarkers)
            {
                Array.Copy(Markers, 1, Markers, 0, MaxMarkers - 1);
                MarkerCount--;
            }
            Markers[MarkerCount++] = t;
        }
    }

    internal static class NiceScale
    {
        static readonly double[] steps = { 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 };

        // Smallest 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6 or 8 times a power of ten that is at least v.
        public static double Ceil(double v)
        {
            if (!(v > 0) || double.IsInfinity(v)) return 1;
            double p = Math.Pow(10, Math.Floor(Math.Log10(v)));
            double m = v / p;
            for (int i = 0; i < steps.Length; i++)
            {
                if (m <= steps[i] * (1 + 1e-9)) return steps[i] * p;
            }
            return 10 * p;
        }

        // The scale for a visible maximum: the smallest step at least 10% above it.
        public static double Above(double max)
        {
            return Ceil(max * 1.1);
        }

        // The same steps applied in the binary unit the label will use, so the top of a byte scale
        // reads "15 GB" rather than "14 GB". A step of 1000 units becomes 1 of the next unit.
        public static double CeilBytes(double bytes)
        {
            if (!(bytes > 0)) return 1024.0 * 1024 * 1024;
            double unit = 1;
            while (bytes / unit >= 1024 && unit < 1125899906842624.0) unit *= 1024;
            double n = Ceil(bytes / unit);
            if (n >= 1000) return unit * 1024;
            return n * unit;
        }

        public static double AboveBytes(double max)
        {
            return CeilBytes(max * 1.1);
        }

        // Grow at once when the data needs a larger scale; shrink only when everything visible is
        // below 60% of the current scale.
        public static double Update(double current, double visibleMax, double target)
        {
            if (!(current > 0)) return target;
            if (target > current) return target;
            if (visibleMax < 0.6 * current) return target;
            return current;
        }
    }
}
