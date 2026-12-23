// What the window knows, shared by the top bar and the four views. MainForm owns the changes;
// views only read it (and ask MainForm, through events, to change it).
using System;
using System.Collections.Generic;

namespace PoolWatch
{
    // Counters for the timing harness (off in normal use; each is one increment when on).
    internal static class Stats
    {
        static bool on;
        public static bool On { get { return on; } set { on = value; } }
        public static int Invalidates, TextDraws, RichParses, Layouts, RegistryReads, TaskReads, FltReads, FltSets, SyncStates;
        public static long InvalidatedArea;
        public static double ClearMs, ShapeMs, TextMs, OverMs, EnsureMs, BlitMs, GridMs, LabelMs, GutterMs, ScaleMs, BillMs;
        public static readonly List<KeyValuePair<System.Windows.Forms.Control, System.Drawing.Rectangle>> Regions =
            new List<KeyValuePair<System.Windows.Forms.Control, System.Drawing.Rectangle>>();

        public static void Invalidated(System.Windows.Forms.Control c, System.Drawing.Rectangle r)
        {
            if (!On) return;
            Invalidates++;
            InvalidatedArea += (long)r.Width * r.Height;
            Regions.Add(new KeyValuePair<System.Windows.Forms.Control, System.Drawing.Rectangle>(c, r));
        }

        public static void Reset()
        {
            Invalidates = TextDraws = RichParses = Layouts = RegistryReads = TaskReads = FltReads = FltSets = SyncStates = 0;
            InvalidatedArea = 0;
            Regions.Clear();
        }
    }

    internal enum LiveState { Live, Waiting, Moving }
    internal enum StatusKind { Plain, Success, Error }

    internal sealed class AppState
    {
        public readonly Skin Skin = new Skin();
        public readonly History History = new History(History.DefaultCapacity);
        public readonly TagBook TagBook = new TagBook();
        public readonly TagRow[] Rows = new TagRow[40];
        public int RowCount;
        public bool RowsProvisional = true;
        public int TagsInUse;
        public long LargestBytes;
        public uint LargestKey;

        // The size a share bar is measured against (5.7, 5.8): the largest among the first `shown`
        // rows. Sorted by growth that is often not the first row.
        public long LargestShown(int shown)
        {
            long m = 0;
            for (int r = 0; r < shown && r < RowCount; r++) m = Math.Max(m, Rows[r].Bytes);
            return m;
        }

        public static int ShareLength(long bytes, long largest, int full, int least)
        {
            if (largest <= 0) return 0;
            return (int)Math.Max(least, Math.Min(full, Math.Round(full * (double)bytes / largest)));
        }

        public double PhysTotalBytes;
        public bool ResidentAvailable = true;

        public double SpanSeconds = 300;
        public int IntervalMs = 1000;
        public bool SortGrowth;
        public bool KeepOnTop;
        public int Theme;                 // 0 follow Windows, 1 light, 2 dark

        public bool FltKnown;
        public uint FltLive;
        public bool FltBusy;
        public bool SignInChecked;
        public bool StartWithWindows;
        public int FltSetByUs;            // times this PoolWatch set the value (Describe)
        public DateTime SignInTime = DateTime.MinValue;   // 5.7: the first 10 minutes are not judged

        public bool StartingUp
        {
            get { return SignIn.StartingUp(SignInTime, Now); }
        }

        public LiveState Live = LiveState.Live;
        public double Ping = -1;          // 0..1 while the live ping plays

        // The status line (5.11): the same line on every view.
        public string Status = "";
        public StatusKind StatusKind;
        public DateTime StatusTime;

        // Automatic runs (section 7).
        public AutoSettings Auto = new AutoSettings();
        public TaskState Task;            // null until first read
        public bool AutoBusy;             // a request or an install is in progress
        public List<RunEntry> RunLog = new List<RunEntry>();
        public bool MovePending;

        // A move by hand that asks first (spec 6): the view asking (-1 none, 0 Monitor, 2
        // Schedule), whether the Monitor asks in the bill pane, the amount in the question, and
        // when it was asked (sampler seconds; "Move anyway" ignores the first 0.5 s).
        public int AskView = -1;
        public bool AskInBill;
        public double AskResident, AskTime;

        public string AskText
        {
            get { return AskView < 0 ? "" : Words.AskLittleInRam(AskResident); }
        }

        // The bill pane's Memory in use part (5.7, part 7), as its last refresh left it.
        public readonly MemoryParts Parts = new MemoryParts();

        // Microsoft's fix for the token leak (section 8): the line, or "" when the build is not judged.
        public string FixLine = "";

        public bool Demo;
        public DateTime DemoNow = new DateTime(2026, 11, 28, 14, 30, 0, DateTimeKind.Local);

        public DateTime Now
        {
            get { return Demo ? DemoNow : DateTime.Now; }
        }

        public bool TaskActive
        {
            get { return Task != null && Task.Active; }
        }

        public bool AutoShownOn
        {
            get { return Auto.On && TaskActive; }
        }

        public DateTime NextRun
        {
            get { return Task == null ? DateTime.MinValue : Task.NextRun; }
        }

        public RunEntry LastRun
        {
            get { return RunLog.Count > 0 ? RunLog[0] : null; }
        }

        public string LiveText
        {
            get
            {
                switch (Live)
                {
                    case LiveState.Waiting: return "Waiting for permission" + Fmt.Ellipsis;
                    case LiveState.Moving: return "Moving memory out of RAM" + Fmt.Ellipsis;
                    default: return "Live, every " + IntervalText(IntervalMs);
                }
            }
        }

        public static readonly int[] Intervals = { 500, 1000, 2000, 5000 };
        public static readonly string[] IntervalCaptions = { "0.5 s", "1 s", "2 s", "5 s" };
        public static readonly double[] Spans = { 60, 300, 1800, 7200 };
        public static readonly string[] SpanCaptions = { "1 min", "5 min", "30 min", "2 hours" };

        public static string IntervalText(int ms)
        {
            int i = Array.IndexOf(Intervals, ms);
            return i >= 0 ? IntervalCaptions[i] : (ms / 1000.0).ToString(System.Globalization.CultureInfo.InvariantCulture) + " s";
        }

        public static string LongestLiveText
        {
            get { return "Moving memory out of RAM" + Fmt.Ellipsis; }
        }
    }
}
