// Reads the kernel's memory, pool and CPU counters. One Sample() call is the whole cost of a
// tick: three NtQuerySystemInformation calls plus GetSystemTimes, into buffers allocated once.
// The window, --dump and --selftest all use this same class.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PoolWatch
{
    // Every value is in bytes, percent or events per second. NaN means "could not be read";
    // the window shows a dash and leaves a gap rather than showing a wrong number.
    internal sealed class Sample
    {
        public double Time;
        public double PagedBytes, PagedResidentBytes, NonPagedBytes;
        // Memory in use leaves out the modified list, as Task Manager does (spec 4, changed in 2.1).
        public double AvailableBytes, InUseBytes, StandbyBytes, ModifiedBytes, FreeBytes, CachedBytes, FileCacheBytes;
        public double CommitBytes, CommitLimitBytes;
        public double CpuTotalPct, CpuKernelPct;
        public double ProcessStartsPerSec, TokensHeld;
        // Token leak per second: readout (60 s apart, 10 s floors) and graph (20 s apart, 5 s floors),
        // both raw (may be negative); TokenHistorySeconds gates the status mark.
        public double TokensLeakedReadout, TokensLeakedGraph, TokenHistorySeconds;
    }

    internal interface ITagSource
    {
        int TagEntryCount { get; }
        uint TagKey(int i);
        uint PagedAllocs(int i);
        uint PagedFrees(int i);
        long PagedBytes(int i);
        uint NonPagedAllocs(int i);
        uint NonPagedFrees(int i);
        long NonPagedBytes(int i);
    }

    internal static class Tags
    {
        public static readonly uint Toke = Make("Toke");
        public static readonly uint Proc = Make("Proc");

        // Tags are four ASCII bytes; read little-endian they form this uint.
        public static uint Make(string s)
        {
            uint v = 0;
            for (int i = 0; i < 4; i++)
            {
                uint c = i < s.Length ? (uint)(s[i] & 0xFF) : 0x20u;
                v |= c << (8 * i);
            }
            return v;
        }

        public static string Name(uint key)
        {
            char[] c = new char[4];
            for (int i = 0; i < 4; i++)
            {
                uint b = (key >> (8 * i)) & 0xFF;
                // Control bytes would break a line-based dump; nothing else is altered.
                c[i] = (b < 0x20 || b >= 0x7F) ? '?' : (char)b;
            }
            return new string(c);
        }

        // Outstanding objects: allocations minus frees, both 32-bit counters that wrap.
        public static uint Outstanding(uint allocs, uint frees)
        {
            return unchecked(allocs - frees);
        }

        // Difference of two wrapping counters read some time apart.
        public static uint Delta(uint now, uint before)
        {
            return unchecked(now - before);
        }

        static readonly Dictionary<uint, string> descriptions = BuildDescriptions();

        static Dictionary<uint, string> BuildDescriptions()
        {
            var d = new Dictionary<uint, string>();
            string[] pairs =
            {
                "Toke", "Token objects",
                "SeAt", "Token attributes",
                "SeTd", "Token dynamic parts",
                "SeDt", "Token attribute table",
                "SeTl", "Token locks",
                "File", "File objects",
                "D2d ", "Device name strings",
                "Proc", "Process objects",
                "Thre", "Thread objects",
                "MmSt", "Mapped file page tables",
                "MmCa", "Mapped file control areas",
                "FMfn", "File name cache",
                "Ntff", "NTFS file records",
                "NtfF", "NTFS file records",
                "NtxF", "NTFS file records",
                "CM16", "Registry",
                "CM25", "Registry",
                "CM31", "Registry",
                "ReTa", "Lock owner tables",
                "Even", "Event objects",
                "Vad ", "Virtual address ranges",
                "VadS", "Virtual address ranges",
                "Mdl ", "I/O buffer descriptions",
                "Key ", "Registry key objects",
                "EtwB", "Event tracing",
                "EtwR", "Event tracing",
                "Muta", "Mutex objects",
                "Sema", "Semaphore objects",
            };
            for (int i = 0; i + 1 < pairs.Length; i += 2) d[Make(pairs[i])] = pairs[i + 1];
            return d;
        }

        public static string Describe(uint key)
        {
            string s;
            return descriptions.TryGetValue(key, out s) ? s : "";
        }
    }

    // Token-leak rate (spec 4). The held count is leaked tokens plus tokens in live use, and the
    // live part jumps whenever programs start, so the rate compares the lowest value in a short
    // window now with the lowest value in a window `gap` seconds earlier. Kept separate from
    // Sampler so the self-test can feed it known series. Held counts are wrapping uints; values
    // are compared relative to the newest one as signed 32-bit differences.
    internal sealed class TokenRate
    {
        public const double ReadoutGap = 60, ReadoutWindow = 10;
        public const double GraphGap = 20, GraphWindow = 5;
        // The full readout comparison (60 s apart, 10 s windows) needs this much history; before
        // that the readout spans less time, so it is shown as provisional and without a mark.
        public const double FullHistorySeconds = ReadoutGap + ReadoutWindow;

        readonly double[] t;
        readonly uint[] held;
        int head, count;

        public TokenRate(int capacity)
        {
            t = new double[capacity];
            held = new uint[capacity];
        }

        public void Clear() { head = 0; count = 0; }

        public void Add(double time, uint value)
        {
            int i = (head + count) % t.Length;
            if (count == t.Length) head = (head + 1) % t.Length; else count++;
            t[i] = time;
            held[i] = value;
        }

        int Phys(int logical) { return (head + logical) % t.Length; }

        // Status mark (spec 5.3): -1 none yet, 0 not leaking, 1 slow leak, 2 leaking. There is no
        // mark until the full 60 s comparison exists.
        public static int Level(double readout, double historySeconds)
        {
            if (double.IsNaN(readout) || Provisional(readout, historySeconds) ) return -1;
            double r = Math.Max(0, readout);
            return r >= 5 ? 2 : (r >= 1 ? 1 : 0);
        }

        // A value from less than the full comparison (20 to 70 s of history): shown in the
        // secondary ink, without a status mark.
        public static bool Provisional(double readout, double historySeconds)
        {
            return !double.IsNaN(readout) && historySeconds < FullHistorySeconds - 1e-6;
        }

        // The readout never shows a negative number.
        public static double Display(double readout)
        {
            return double.IsNaN(readout) ? double.NaN : Math.Max(0, readout);
        }

        // Seconds between the oldest and the newest sample.
        public double HistorySeconds
        {
            get { return count < 2 ? 0 : t[Phys(count - 1)] - t[Phys(0)]; }
        }

        // (floor(now, w) - floor(now - gap, w)) / gap, where floor(e, w) is the lowest value among
        // the samples in [e - w, e]. With less than gap + w of history the reference window is the
        // oldest complete one and the divisor the real time between the window ends; with less
        // than 2w of history there is no value (NaN).
        public double Rate(double gap, double w)
        {
            if (count < 2) return double.NaN;
            int newest = Phys(count - 1);
            double now = t[newest];
            double refEnd = Math.Max(now - gap, t[Phys(0)] + w);
            double span = now - refEnd;
            if (span < w - 1e-6) return double.NaN;
            uint basis = held[newest];
            int a, b;
            if (!Floor(now, w, basis, out a) || !Floor(refEnd, w, basis, out b)) return double.NaN;
            return (a - (double)b) / span;
        }

        bool Floor(double end, double w, uint basis, out int floor)
        {
            // Last sample at or before `end` (binary search over the ring).
            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (t[Phys(mid)] <= end + 1e-6) lo = mid + 1; else hi = mid;
            }
            floor = int.MaxValue;
            bool any = false;
            for (int k = lo - 1; k >= 0; k--)
            {
                int p = Phys(k);
                if (t[p] < end - w - 1e-6) break;
                int v = unchecked((int)(held[p] - basis));
                if (v < floor) floor = v;
                any = true;
            }
            return any;
        }
    }

    internal sealed unsafe class Sampler : ITagSource, IDisposable
    {
        const int PerfBufferSize = 0x400;
        const int PerfMinimumLength = 0x138;
        const int MemListBufferSize = 0x200;
        const int MemListMinimumLength = 0xB0;
        const int TagEntrySize = 40;

        // SYSTEM_PERFORMANCE_INFORMATION offsets verified on the target build (spec 3.1).
        public const int OffAvailable = 0x2C, OffCommitted = 0x30, OffCommitLimit = 0x34,
                         OffPagedPool = 0x70, OffNonPagedPool = 0x74, OffSystemCacheResident = 0xA4, OffPagedResident = 0xA8;

        public readonly long PageSize;
        public readonly long PhysicalTotalPages;
        public readonly double PhysicalTotalBytes;

        // Startup comparison with GetPerformanceInfo (spec 3.1).
        public readonly bool ResidentAvailable;
        public readonly bool UseGpiFallback;
        public readonly string StartupCheck;

        public int PerfStatus, PerfLength, MemListStatus, MemListLength, TagStatus, TagLength;

        IntPtr perfBuf, memBuf, gpiBuf, tagBuf;
        int tagBufSize = 256 * 1024;
        int tagCount;
        byte* tagBase;

        bool havePrevCpu;
        long prevIdle, prevKernel, prevUser;
        bool havePrevProc;
        uint prevProcAllocs;
        double prevTime;
        int tokeIndex = -1, procIndex = -1;

        readonly TokenRate tokens = new TokenRate(512);
        readonly long startTimestamp;

        public readonly Sample Current = new Sample();
        public bool TokeFound, ProcFound;
        public uint TokeHeld;

        public Sampler()
        {
            perfBuf = Marshal.AllocHGlobal(PerfBufferSize);
            memBuf = Marshal.AllocHGlobal(MemListBufferSize);
            gpiBuf = Marshal.AllocHGlobal(Native.PerfInfoSize);
            tagBuf = Marshal.AllocHGlobal(tagBufSize);
            startTimestamp = Stopwatch.GetTimestamp();

            bool gpiOk = ReadGpi();
            PageSize = gpiOk ? ReadSizeT(gpiBuf, Native.PiPageSize) : 4096;
            if (PageSize <= 0) PageSize = 4096;
            PhysicalTotalPages = gpiOk ? ReadSizeT(gpiBuf, Native.PiPhysicalTotal) : 0;
            PhysicalTotalBytes = PhysicalTotalPages * (double)PageSize;

            int ret;
            int st = Native.NtQuerySystemInformation(Native.SystemPerformanceInformation, perfBuf, PerfBufferSize, out ret);
            PerfStatus = st;
            PerfLength = ret;
            if (st != 0 || ret < PerfMinimumLength || !gpiOk)
            {
                ResidentAvailable = false;
                UseGpiFallback = gpiOk;
                StartupCheck = "class 2 status 0x" + st.ToString("X8") + " length 0x" + ret.ToString("X") +
                               (gpiOk ? "" : ", GetPerformanceInfo failed");
            }
            else
            {
                double c = Mismatch(U32(perfBuf, OffCommitted), ReadSizeT(gpiBuf, Native.PiCommitTotal));
                double p = Mismatch(U32(perfBuf, OffPagedPool), ReadSizeT(gpiBuf, Native.PiKernelPaged));
                double n = Mismatch(U32(perfBuf, OffNonPagedPool), ReadSizeT(gpiBuf, Native.PiKernelNonpaged));
                bool ok = c <= 0.02 && p <= 0.02 && n <= 0.02;
                ResidentAvailable = ok;
                UseGpiFallback = !ok;
                StartupCheck = "commit " + Pct(c) + ", paged " + Pct(p) + ", non-paged " + Pct(n) + " apart";
            }
            Sample();
        }

        static string Pct(double f)
        {
            return (f * 100).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "%";
        }

        public static double Mismatch(long a, long b)
        {
            if (a == b) return 0;
            double d = Math.Max(Math.Abs((double)a), Math.Abs((double)b));
            return Math.Abs((double)a - b) / d;
        }

        bool ReadGpi()
        {
            Marshal.WriteInt32(gpiBuf, 0, Native.PerfInfoSize);
            return Native.GetPerformanceInfo(gpiBuf, Native.PerfInfoSize);
        }

        static long U32(IntPtr p, int offset)
        {
            return (long)(uint)Marshal.ReadInt32(p, offset);
        }

        static long ReadSizeT(IntPtr p, int offset)
        {
            return Marshal.ReadInt64(p, offset);
        }

        public double Now()
        {
            return (Stopwatch.GetTimestamp() - startTimestamp) / (double)Stopwatch.Frequency;
        }

        // Raw class-2 value at an offset, for the self-test.
        public long PerfField(int offset)
        {
            return U32(perfBuf, offset);
        }

        public long GpiField(int offset)
        {
            return ReadSizeT(gpiBuf, offset);
        }

        public bool RefreshGpi()
        {
            return ReadGpi();
        }

        // Class 2 alone, for the self-test's comparison with GetPerformanceInfo.
        public bool QueryPerf()
        {
            int ret;
            PerfStatus = Native.NtQuerySystemInformation(Native.SystemPerformanceInformation, perfBuf, PerfBufferSize, out ret);
            PerfLength = ret;
            return PerfStatus == 0 && ret >= PerfMinimumLength;
        }

        public bool QueryMemList()
        {
            int ret;
            MemListStatus = Native.NtQuerySystemInformation(Native.SystemMemoryListInformation, memBuf, MemListBufferSize, out ret);
            MemListLength = ret;
            return MemListStatus == 0 && ret >= MemListMinimumLength;
        }

        public long MemListField(int offset)
        {
            return Marshal.ReadInt64(memBuf, offset);
        }

        // Memory in use in pages (spec 4): total - available - modified, as Task Manager counts it;
        // without a modified count (class 80 failed this sample, -1) the 2.0 formula. NaN without a
        // total.
        public static double InUsePages(long totalPages, long availPages, long modifiedPages)
        {
            if (totalPages <= 0 || availPages < 0) return double.NaN;
            long used = totalPages - availPages;
            if (modifiedPages >= 0) used -= modifiedPages;
            return Math.Max(0, used);
        }

        public void Sample()
        {
            Sample s = Current;
            double now = Now();
            s.Time = now;
            double page = PageSize;

            // Class 2: totals and pools.
            int ret;
            PerfStatus = Native.NtQuerySystemInformation(Native.SystemPerformanceInformation, perfBuf, PerfBufferSize, out ret);
            PerfLength = ret;
            bool perfOk = PerfStatus == 0 && ret >= PerfMinimumLength;
            long availPages;
            if (perfOk && !UseGpiFallback)
            {
                availPages = U32(perfBuf, OffAvailable);
                s.CommitBytes = U32(perfBuf, OffCommitted) * page;
                s.CommitLimitBytes = U32(perfBuf, OffCommitLimit) * page;
                s.PagedBytes = U32(perfBuf, OffPagedPool) * page;
                s.NonPagedBytes = U32(perfBuf, OffNonPagedPool) * page;
            }
            else if (ReadGpi())
            {
                availPages = ReadSizeT(gpiBuf, Native.PiPhysicalAvailable);
                s.CommitBytes = ReadSizeT(gpiBuf, Native.PiCommitTotal) * page;
                s.CommitLimitBytes = ReadSizeT(gpiBuf, Native.PiCommitLimit) * page;
                s.PagedBytes = ReadSizeT(gpiBuf, Native.PiKernelPaged) * page;
                s.NonPagedBytes = ReadSizeT(gpiBuf, Native.PiKernelNonpaged) * page;
            }
            else
            {
                availPages = -1;
                s.CommitBytes = s.CommitLimitBytes = s.PagedBytes = s.NonPagedBytes = double.NaN;
            }
            s.PagedResidentBytes = (perfOk && ResidentAvailable) ? U32(perfBuf, OffPagedResident) * page : double.NaN;
            s.FileCacheBytes = (perfOk && ResidentAvailable) ? U32(perfBuf, OffSystemCacheResident) * page : double.NaN;

            // Class 80: memory lists. "Modified" is the modified list plus its no-write part, the
            // counter "Modified Page List Bytes" (spec 3.2).
            MemListStatus = Native.NtQuerySystemInformation(Native.SystemMemoryListInformation, memBuf, MemListBufferSize, out ret);
            MemListLength = ret;
            long modifiedPages = -1;
            if (MemListStatus == 0 && ret >= MemListMinimumLength)
            {
                long zero = Marshal.ReadInt64(memBuf, 0);
                long free = Marshal.ReadInt64(memBuf, 8);
                modifiedPages = Marshal.ReadInt64(memBuf, 16) + Marshal.ReadInt64(memBuf, 24);
                long standby = 0;
                for (int i = 0; i < 8; i++) standby += Marshal.ReadInt64(memBuf, 40 + i * 8);
                s.StandbyBytes = standby * page;
                s.ModifiedBytes = modifiedPages * page;
                s.FreeBytes = (zero + free) * page;
                s.CachedBytes = (standby + modifiedPages) * page;
            }
            else
            {
                s.StandbyBytes = s.ModifiedBytes = s.FreeBytes = s.CachedBytes = double.NaN;
            }
            if (availPages >= 0)
            {
                s.AvailableBytes = availPages * page;
                s.InUseBytes = InUsePages(PhysicalTotalPages, availPages, modifiedPages) * page;
            }
            else
            {
                s.AvailableBytes = s.InUseBytes = double.NaN;
            }

            // Class 22: pool tags, for Toke and Proc here and for the table on request.
            QueryTags();
            double dt = now - prevTime;
            TokeFound = false;
            ProcFound = false;
            if (TagStatus == 0)
            {
                int ti = Find(Tags.Toke, ref tokeIndex);
                if (ti >= 0)
                {
                    TokeFound = true;
                    TokeHeld = Tags.Outstanding(PagedAllocs(ti), PagedFrees(ti));
                    tokens.Add(now, TokeHeld);
                }
                int pi = Find(Tags.Proc, ref procIndex);
                if (pi >= 0)
                {
                    ProcFound = true;
                    uint allocs = NonPagedAllocs(pi);
                    s.ProcessStartsPerSec = (havePrevProc && dt > 0) ? Tags.Delta(allocs, prevProcAllocs) / dt : double.NaN;
                    prevProcAllocs = allocs;
                    havePrevProc = true;
                }
            }
            if (!ProcFound)
            {
                s.ProcessStartsPerSec = double.NaN;
                havePrevProc = false;
            }
            if (TokeFound)
            {
                s.TokensHeld = TokeHeld;
                s.TokensLeakedReadout = tokens.Rate(TokenRate.ReadoutGap, TokenRate.ReadoutWindow);
                s.TokensLeakedGraph = tokens.Rate(TokenRate.GraphGap, TokenRate.GraphWindow);
                s.TokenHistorySeconds = tokens.HistorySeconds;
            }
            else
            {
                s.TokensHeld = s.TokensLeakedReadout = s.TokensLeakedGraph = double.NaN;
                s.TokenHistorySeconds = 0;
                tokens.Clear();
            }

            // CPU: kernel time includes idle time.
            long idle, kernel, user;
            if (Native.GetSystemTimes(out idle, out kernel, out user))
            {
                if (havePrevCpu)
                {
                    double di = idle - prevIdle, dk = kernel - prevKernel, du = user - prevUser;
                    double total = dk + du;
                    if (total > 0)
                    {
                        s.CpuTotalPct = Clamp(100.0 * (1.0 - di / total));
                        s.CpuKernelPct = Clamp(100.0 * (dk - di) / total);
                    }
                    else
                    {
                        s.CpuTotalPct = s.CpuKernelPct = double.NaN;
                    }
                }
                else
                {
                    s.CpuTotalPct = s.CpuKernelPct = double.NaN;
                }
                prevIdle = idle;
                prevKernel = kernel;
                prevUser = user;
                havePrevCpu = true;
            }
            else
            {
                s.CpuTotalPct = s.CpuKernelPct = double.NaN;
                havePrevCpu = false;
            }
            prevTime = now;
        }

        static double Clamp(double v)
        {
            return v < 0 ? 0 : (v > 100 ? 100 : v);
        }

        void QueryTags()
        {
            int ret = 0;
            int st = 0;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                st = Native.NtQuerySystemInformation(Native.SystemPoolTagInformation, tagBuf, tagBufSize, out ret);
                if (st != Native.StatusInfoLengthMismatch) break;
                // Rare: the table outgrew the buffer. Grow with headroom so this does not recur.
                // The new buffer first: if there is no memory for it, the old one stays in use.
                int newSize = Math.Max(tagBufSize * 2, ret + 64 * 1024);
                IntPtr larger = Marshal.AllocHGlobal(newSize);
                Marshal.FreeHGlobal(tagBuf);
                tagBuf = larger;
                tagBufSize = newSize;
            }
            TagStatus = st;
            TagLength = ret;
            if (st != 0 || ret < 8)
            {
                tagCount = 0;
                if (st == 0) TagStatus = -1;
                return;
            }
            int count = Marshal.ReadInt32(tagBuf, 0);
            int fits = (Math.Min(ret, tagBufSize) - 8) / TagEntrySize;
            if (count < 0) count = 0;
            if (count > fits) count = fits;
            tagCount = count;
            tagBase = (byte*)tagBuf.ToPointer() + 8;
        }

        int Find(uint key, ref int cache)
        {
            if (cache >= 0 && cache < tagCount && TagKey(cache) == key) return cache;
            for (int i = 0; i < tagCount; i++)
            {
                if (TagKey(i) == key) { cache = i; return i; }
            }
            cache = -1;
            return -1;
        }

        public int TagEntryCount { get { return tagCount; } }
        public uint TagKey(int i) { return *(uint*)(tagBase + i * TagEntrySize); }
        public uint PagedAllocs(int i) { return *(uint*)(tagBase + i * TagEntrySize + 4); }
        public uint PagedFrees(int i) { return *(uint*)(tagBase + i * TagEntrySize + 8); }
        public long PagedBytes(int i) { return *(long*)(tagBase + i * TagEntrySize + 16); }
        public uint NonPagedAllocs(int i) { return *(uint*)(tagBase + i * TagEntrySize + 24); }
        public uint NonPagedFrees(int i) { return *(uint*)(tagBase + i * TagEntrySize + 28); }
        public long NonPagedBytes(int i) { return *(long*)(tagBase + i * TagEntrySize + 32); }

        public void Dispose()
        {
            if (perfBuf != IntPtr.Zero) { Marshal.FreeHGlobal(perfBuf); perfBuf = IntPtr.Zero; }
            if (memBuf != IntPtr.Zero) { Marshal.FreeHGlobal(memBuf); memBuf = IntPtr.Zero; }
            if (gpiBuf != IntPtr.Zero) { Marshal.FreeHGlobal(gpiBuf); gpiBuf = IntPtr.Zero; }
            if (tagBuf != IntPtr.Zero) { Marshal.FreeHGlobal(tagBuf); tagBuf = IntPtr.Zero; tagCount = 0; }
        }
    }

    internal struct TagRow
    {
        public uint Key;
        public int Pool;                // 0 paged, 1 non-paged
        public long Bytes;
        public uint Objects;
        public double ChangePerMinute;  // objects
        public double BytesPerMinute;
        public double SortKey;
    }

    // Snapshots of every tag every 10 s in a ring of 7, so the oldest one is 60 to 70 s old and
    // "change per minute" is now minus that snapshot, scaled to exactly one minute. Tags get a
    // permanent slot the first time they are seen; slots are never reused, so a snapshot's value
    // for a slot created after it is simply zero.
    internal sealed class TagBook
    {
        public const int Ring = 7;
        public double SnapshotInterval = 10.0;

        readonly Dictionary<uint, int> slotOf = new Dictionary<uint, int>(8192);
        int slotCount;
        int capacity = 8192;
        readonly double[] snapTime = new double[Ring];
        readonly int[] snapSlots = new int[Ring];
        readonly uint[][] snapObjects = new uint[Ring][];
        readonly long[][] snapBytes = new long[Ring][];
        int newest = -1, count;

        public TagBook()
        {
            for (int k = 0; k < Ring; k++)
            {
                snapObjects[k] = new uint[capacity * 2];
                snapBytes[k] = new long[capacity * 2];
            }
        }

        public int SnapshotCount { get { return count; } }

        public void MaybeSnapshot(ITagSource src, double now)
        {
            // A quarter-second tolerance keeps tick jitter from stretching the spacing to 11 s.
            if (count == 0 || now - snapTime[newest] >= SnapshotInterval - 0.25) TakeSnapshot(src, now);
        }

        int SlotFor(uint key)
        {
            int s;
            if (slotOf.TryGetValue(key, out s)) return s;
            s = slotCount++;
            if (slotCount > capacity) Grow();
            slotOf.Add(key, s);
            return s;
        }

        void Grow()
        {
            capacity *= 2;
            for (int k = 0; k < Ring; k++)
            {
                Array.Resize(ref snapObjects[k], capacity * 2);
                Array.Resize(ref snapBytes[k], capacity * 2);
            }
        }

        public void TakeSnapshot(ITagSource src, double now)
        {
            int n = src.TagEntryCount;
            for (int i = 0; i < n; i++) SlotFor(src.TagKey(i));
            int k = (newest + 1) % Ring;
            uint[] o = snapObjects[k];
            long[] b = snapBytes[k];
            Array.Clear(o, 0, slotCount * 2);
            Array.Clear(b, 0, slotCount * 2);
            for (int i = 0; i < n; i++)
            {
                int s = slotOf[src.TagKey(i)] * 2;
                o[s] = Tags.Outstanding(src.PagedAllocs(i), src.PagedFrees(i));
                b[s] = src.PagedBytes(i);
                o[s + 1] = Tags.Outstanding(src.NonPagedAllocs(i), src.NonPagedFrees(i));
                b[s + 1] = src.NonPagedBytes(i);
            }
            snapSlots[k] = slotCount;
            snapTime[k] = now;
            newest = k;
            if (count < Ring) count++;
        }

        // The oldest snapshot is the reference: 60 to 70 s old once the ring is full, and the
        // start-up snapshot before that.
        public bool Reference(double now, out int k, out double age)
        {
            if (count == 0) { k = -1; age = 0; return false; }
            k = count < Ring ? 0 : (newest + 1) % Ring;
            age = now - snapTime[k];
            return true;
        }

        // Fills rows with the top entries (largest bytes, or largest byte growth). No allocation.
        public int BuildTop(ITagSource src, double now, bool byGrowth, TagRow[] rows, out bool provisional)
        {
            int k;
            double age;
            bool haveRef = Reference(now, out k, out age);
            provisional = !haveRef || age < 59.5;
            double perMinute = (haveRef && age >= 0.5) ? 60.0 / age : 0;
            int filled = 0;
            int max = rows.Length;
            int n = src.TagEntryCount;
            for (int i = 0; i < n; i++)
            {
                uint key = src.TagKey(i);
                int slot = -1;
                if (perMinute > 0)
                {
                    int s;
                    if (slotOf.TryGetValue(key, out s) && s < snapSlots[k]) slot = s;
                }
                for (int pool = 0; pool < 2; pool++)
                {
                    long bytes = pool == 0 ? src.PagedBytes(i) : src.NonPagedBytes(i);
                    if (bytes <= 0) continue;
                    uint objects = pool == 0
                        ? Tags.Outstanding(src.PagedAllocs(i), src.PagedFrees(i))
                        : Tags.Outstanding(src.NonPagedAllocs(i), src.NonPagedFrees(i));
                    double dObjects = 0, dBytes = 0;
                    if (perMinute > 0)
                    {
                        uint refObjects = 0;
                        long refBytes = 0;
                        if (slot >= 0)
                        {
                            refObjects = snapObjects[k][slot * 2 + pool];
                            refBytes = snapBytes[k][slot * 2 + pool];
                        }
                        dObjects = unchecked((int)(objects - refObjects)) * perMinute;
                        dBytes = (bytes - refBytes) * perMinute;
                    }
                    double key2 = byGrowth ? dBytes : bytes;
                    if (filled == max && !Better(key2, bytes, rows[max - 1])) continue;
                    int pos = filled < max ? filled : max - 1;
                    while (pos > 0 && Better(key2, bytes, rows[pos - 1]))
                    {
                        rows[pos] = rows[pos - 1];
                        pos--;
                    }
                    rows[pos].Key = key;
                    rows[pos].Pool = pool;
                    rows[pos].Bytes = bytes;
                    rows[pos].Objects = objects;
                    rows[pos].ChangePerMinute = dObjects;
                    rows[pos].BytesPerMinute = dBytes;
                    rows[pos].SortKey = key2;
                    if (filled < max) filled++;
                }
            }
            return filled;
        }

        static bool Better(double sortKey, long bytes, TagRow than)
        {
            if (sortKey != than.SortKey) return sortKey > than.SortKey;
            return bytes > than.Bytes;
        }
    }
}
