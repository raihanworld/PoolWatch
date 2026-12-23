// Where memory in use goes (spec 3.6, and 5.7 part 7): the private working sets of programs from
// one class 5 call, grouped by image name, beside the sample's own figures. The call costs about
// 7.5 ms of kernel time, so MainForm makes it at most every 10 s and only while the part shows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PoolWatch
{
    // The part's rows as one refresh left them; nothing in it changes between refreshes.
    internal sealed class MemoryParts
    {
        public const int ProgramRows = 3, RowCount = 8;

        public static readonly string[] FixedLabels = { "All other programs", "Paged pool in RAM", "Non-paged pool", "File cache", "Other" };

        public readonly string[] Names = new string[ProgramRows];     // null when there is no such program
        public readonly double[] Amounts = new double[RowCount];      // NaN shows a dash
        public double InUse = double.NaN;
        public bool Valid;                                            // a refresh has happened

        public MemoryParts()
        {
            for (int r = 0; r < RowCount; r++) Amounts[r] = double.NaN;
        }

        public string Label(int row)
        {
            return row < ProgramRows ? (Names[row] ?? "") : FixedLabels[row - ProgramRows];
        }

        // Pure. programsOk is false when the class 5 call failed: the program rows and Other are
        // then unknown. Other is memory in use minus every other row, never below 0.
        public void Set(double inUse, bool programsOk, string[] names, double[] top, double others,
                        double pagedResident, double nonPaged, double fileCache)
        {
            InUse = inUse;
            for (int k = 0; k < ProgramRows; k++)
            {
                Names[k] = programsOk ? names[k] : null;
                Amounts[k] = programsOk && names[k] != null ? top[k] : double.NaN;
            }
            Amounts[3] = programsOk ? others : double.NaN;
            Amounts[4] = pagedResident;
            Amounts[5] = nonPaged;
            Amounts[6] = fileCache;
            bool known = programsOk && !double.IsNaN(inUse);
            double sum = 0;
            for (int r = 0; r < 7 && known; r++)
            {
                if (r < ProgramRows && Names[r] == null) continue;
                if (double.IsNaN(Amounts[r])) known = false;
                else sum += Amounts[r];
            }
            Amounts[7] = known ? Math.Max(0, inUse - sum) : double.NaN;
            Valid = true;
        }
    }

    internal sealed unsafe class ProgramMemory : IDisposable
    {
        // x64 entry offsets, measured 2026-12-03 (spec 3.6).
        const int OffPrivate = 0x08, OffNameLength = 0x38, OffNameBuffer = 0x40, OffPid = 0x50;
        public const int OffWorkingSet = 0x90;
        const int EntryMinimum = 0x100;

        sealed class Group
        {
            public string Name;
            public long Bytes;
            public int Pass;
        }

        IntPtr buf;
        int size = 1 << 20;
        int pass;
        readonly Dictionary<ulong, Group> groups = new Dictionary<ulong, Group>();
        readonly Group[] top = new Group[MemoryParts.ProgramRows];

        public int Status, Length, Processes;
        public long PrivateTotal, OthersBytes;
        public double LastMs;
        public int NamesMade;              // strings made for names not seen before (self-test)

        public ProgramMemory()
        {
            buf = Marshal.AllocHGlobal(size);
        }

        public void Dispose()
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            buf = IntPtr.Zero;
        }

        // One class 5 call and one walk. False when the call failed (the figures are then stale).
        public bool Refresh()
        {
            Stopwatch sw = Stopwatch.StartNew();
            int ret = 0, st = 0;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                st = Native.NtQuerySystemInformation(Native.SystemProcessInformation, buf, size, out ret);
                if (st != Native.StatusInfoLengthMismatch) break;
                // Processes came and went since the last call: grow with headroom so it does not recur.
                // The new buffer first: if there is no memory for it, the old one stays in use.
                int newSize = Math.Max(size, ret) + 64 * 1024;
                IntPtr larger = Marshal.AllocHGlobal(newSize);
                Marshal.FreeHGlobal(buf);
                buf = larger;
                size = newSize;
            }
            Status = st;
            Length = ret;
            bool ok = st == 0 && ret >= EntryMinimum;
            if (ok)
            {
                Begin();
                byte* b = (byte*)buf;
                int off = 0;
                Processes = 0;
                while (off + EntryMinimum <= ret)
                {
                    byte* e = b + off;
                    long pid = *(long*)(e + OffPid);
                    if (pid != 0)
                    {
                        int len = *(ushort*)(e + OffNameLength) / 2;
                        char* name = *(char**)(e + OffNameBuffer);
                        Add(name, name == null ? 0 : len, *(long*)(e + OffPrivate));
                    }
                    Processes++;
                    uint next = *(uint*)e;
                    if (next == 0) break;
                    off += (int)next;
                }
                Finish();
            }
            LastMs = sw.Elapsed.TotalMilliseconds;
            return ok;
        }

        // For the self-test: the walk's grouping on names given as strings.
        public void Begin()
        {
            pass++;
            PrivateTotal = 0;
        }

        public void Add(string name, long privateBytes)
        {
            fixed (char* p = name) Add(p, name.Length, privateBytes);
        }

        void Add(char* name, int length, long privateBytes)
        {
            if (privateBytes < 0) privateBytes = 0;
            PrivateTotal += privateBytes;
            ulong h = Hash(name, length);
            Group g;
            if (!groups.TryGetValue(h, out g))
            {
                g = new Group();
                g.Name = Display(length > 0 ? new string(name, 0, length) : "");
                groups[h] = g;
                NamesMade++;
            }
            if (g.Pass != pass)
            {
                g.Pass = pass;
                g.Bytes = 0;
            }
            g.Bytes += privateBytes;
        }

        public void Finish()
        {
            for (int k = 0; k < top.Length; k++) top[k] = null;
            foreach (Group g in groups.Values)
            {
                if (g.Pass != pass) continue;
                for (int k = 0; k < top.Length; k++)
                {
                    if (top[k] != null && top[k].Bytes >= g.Bytes) continue;
                    for (int j = top.Length - 1; j > k; j--) top[j] = top[j - 1];
                    top[k] = g;
                    break;
                }
            }
            long shown = 0;
            foreach (Group g in top) if (g != null) shown += g.Bytes;
            OthersBytes = Math.Max(0, PrivateTotal - shown);
            // Names of programs long gone are let go now and then; the rest are reused.
            if (groups.Count > 2048)
            {
                List<ulong> old = new List<ulong>();
                foreach (KeyValuePair<ulong, Group> kv in groups) if (pass - kv.Value.Pass > 30) old.Add(kv.Key);
                foreach (ulong k in old) groups.Remove(k);
            }
        }

        public string TopName(int k)
        {
            return top[k] == null ? null : top[k].Name;
        }

        public long TopBytes(int k)
        {
            return top[k] == null ? 0 : top[k].Bytes;
        }

        // FNV-1a over the name in lower case: one entry per image name, without a string per process.
        static ulong Hash(char* p, int n)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < n; i++)
            {
                h ^= char.ToLowerInvariant(p[i]);
                h *= 1099511628211UL;
            }
            return h;
        }

        // The label (5.7): the image name without ".exe", and plain words for two of Windows' own.
        public static string Display(string image)
        {
            if (string.Equals(image, "vmmemWSL", StringComparison.OrdinalIgnoreCase)) return "WSL and Docker";
            if (string.Equals(image, "Memory Compression", StringComparison.OrdinalIgnoreCase)) return "Compressed memory";
            if (image.Length > 4 && image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return image.Substring(0, image.Length - 4);
            return image;
        }

        // The working set of a process (self-test: this process's own entry).
        public long WorkingSetOf(long processId)
        {
            if (Status != 0) return -1;
            byte* b = (byte*)buf;
            int off = 0;
            while (off + EntryMinimum <= Length)
            {
                byte* e = b + off;
                if (*(long*)(e + OffPid) == processId) return *(long*)(e + OffWorkingSet);
                uint next = *(uint*)e;
                if (next == 0) break;
                off += (int)next;
            }
            return -1;
        }
    }
}
