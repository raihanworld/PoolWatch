# PoolWatch specification

Version 2.1. Sections 5 to 10 were rewritten on 2026-11-28 for two goals: the look described in
section 5.1, and moving memory out of RAM automatically, every hour or on a schedule the owner
sets, with no prompts. Version 2.1 (2026-12-03) counts memory in use as Task Manager does, shows
where it goes, asks before a move by hand that would gain little, and shows whether Windows
already has Microsoft's fix for the token leak (section 13 says why). "The owner" throughout is
the person whose PC PoolWatch runs on.

PoolWatch is a small Windows desktop monitor for one PC owner. It graphs kernel pool memory,
system memory and CPU in real time, shows which pool tags are largest and growing, and offers
two actions: move pageable memory out of RAM (by hand or on a schedule), and switch a Windows
setting that slows a known token leak. It must cost far less CPU than Task Manager.

It is self-contained. It never runs or depends on poolmon, RAMMap, performance counters, WMI,
schtasks.exe or any other program. It reads the same kernel data those tools read, directly, and
it talks to Windows Task Scheduler through its COM interface.

Everything in section 3 was measured on the reference PC on 2026-11-28 and checked against
poolmon and RAMMap; what 2.1 added (marked 2026-12-03) was measured against the performance
counters and `Get-Process`. Treat those facts as given: change an offset or a Task Scheduler
fact only after a new measurement, never from memory.

## 1. Platform and build

- Reference PC (where everything in this document was measured): Windows 11 Pro 10.0.26200,
  x64, .NET Framework 4.8.1, dark app theme, 125% scaling
  on the primary monitor, monitors at 1440p and 4K, 32 logical processors.
- Language: C# compiled by the compiler that ships with Windows,
  `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`. That compiler is **C# 5**. Not allowed:
  string interpolation, `?.`, `nameof`, expression-bodied members, auto-property initialisers,
  `out var`, pattern matching, tuples, local functions, `using static`, exception filters.
  `dynamic` is allowed (it is C# 4) and is the simplest way to call Task Scheduler's COM objects;
  it needs `/r:Microsoft.CSharp.dll` (verified to compile and run on this PC).
- UI toolkit: Windows Forms with custom painting (System.Drawing and GDI). No NuGet packages.
- Output: one file, `PoolWatch.exe` in the project folder, `/target:winexe /platform:x64
  /optimize+`. No app.config, no extra DLLs. The exe must run from any folder.
  Assembly version 2.1.0.0.
- `build.ps1` builds it: generate `app.ico`, embed `app.manifest`, compile all `src\*.cs`.
  If PoolWatch is running, the script runs `PoolWatch.exe --quit`, waits up to 5 s, and if it is
  still running stops with a clear message. It must never force-kill a process and must never
  delete a file. The icon is redrawn (the file is written over, not deleted) when the icon design
  in the script is newer than the file: keep a design number in the script and in a small text
  file `app.ico.design` beside the icon.
- `app.manifest`: `asInvoker`; DPI awareness `PerMonitorV2, PerMonitor` plus `<dpiAware>true/pm`;
  supportedOS for Windows 10/11.
- Source layout: `src\*.cs`, split by responsibility. Comments explain why, not what.

## 2. Process model

- The monitor window runs unelevated.
- Moving memory out of RAM needs administrator rights. There are two ways to get them:
  with a permission prompt (the window starts `PoolWatch.exe --trim` through `ShellExecute` verb
  `runas`), or without one, through the scheduled task of section 7 once the owner has set it up.
- One PoolWatch at a time (5.18: it lives in the notification area and its window may be
  hidden). A second plain launch asks the first to show its window, then exits.
  The helper modes in section 9 ignore the single-instance rule.
- Helper modes never show a window and never take the focus.

## 3. Data sources (verified)

All via `ntdll!NtQuerySystemInformation(class, buffer, length, out returnLength)` unless noted.
All work unelevated.

### 3.1 Class 2, SystemPerformanceInformation

Pass a 0x400-byte buffer; this build returns 0x178 bytes; smaller builds return at least 0x138.
All fields below are 32-bit unsigned page counts unless noted. Page size is 4096 (read it from
`GetPerformanceInfo`).

| Offset | Field | Verified against |
|---|---|---|
| 0x2C | AvailablePages | GetPerformanceInfo.PhysicalAvailable |
| 0x30 | CommittedPages | GetPerformanceInfo.CommitTotal (exact) |
| 0x34 | CommitLimit | GetPerformanceInfo.CommitLimit (exact) |
| 0x70 | PagedPoolPages | GetPerformanceInfo.KernelPaged (exact) |
| 0x74 | NonPagedPoolPages | GetPerformanceInfo.KernelNonpaged (exact) |
| 0xA4 | ResidentSystemCachePage | counter "System Cache Resident Bytes" (2026-12-03: 1,923 MB here, 1,921 MB there) |
| 0xA8 | ResidentPagedPoolPage | counter "Pool Paged Resident Bytes" |

Cost: under 1 microsecond per call.

At startup compare 0x30, 0x70 and 0x74 with `psapi!GetPerformanceInfo`. If any differs by more
than 2%, mark "paged pool in RAM" unavailable and take the other values from `GetPerformanceInfo`.

### 3.2 Class 80, SystemMemoryListInformation (query)

Returns 0xB0 bytes of 64-bit page counts: ZeroPageCount @0, FreePageCount @8, ModifiedPageCount
@16, ModifiedNoWritePageCount @24, BadPageCount @32, PageCountByPriority[8] @40 (standby = their
sum), RepurposedPagesByPriority[8] @104, ModifiedPageCountPageFile @168.

"Modified" in PoolWatch is ModifiedPageCount + ModifiedNoWritePageCount: that sum is the counter
"Modified Page List Bytes" (2026-12-03, eight counter readings each taken between two class 80
calls: equal within 0.1 MB, while ModifiedPageCount alone was always 0.2 MB short).

### 3.3 Class 22, SystemPoolTagInformation

Buffer: start at 256 KB; on status 0xC0000004 grow and retry; keep the buffer between calls.
Layout: `uint Count` at 0, entries of 40 bytes from offset 8:

| Offset in entry | Field |
|---|---|
| 0 | Tag, 4 ASCII bytes |
| 4 | PagedAllocs (uint, wraps) |
| 8 | PagedFrees (uint, wraps) |
| 16 | PagedUsed (bytes, 64-bit) |
| 24 | NonPagedAllocs (uint, wraps) |
| 28 | NonPagedFrees (uint, wraps) |
| 32 | NonPagedUsed (bytes, 64-bit) |

Outstanding objects = `unchecked(allocs - frees)` as uint. About 3,200 tags; 0.3 ms per call.
Tags used by name: `Toke` paged (token objects), `Proc` non-paged (process objects; each
process start adds one to NonPagedAllocs).

### 3.4 Other calls

- CPU: `kernel32!GetSystemTimes(idle, kernel, user)`; kernel includes idle.
- Totals: `psapi!GetPerformanceInfo` once for PhysicalTotal and PageSize.
- Focus timeout: `user32!SystemParametersInfoW(0x2000 get / 0x2001 set)`; see section 8.
- Trim: `ntdll!NtSetSystemInformation(80, ref int command = 2, 4)`; see section 6.
- Full screen: `shell32!SHQueryUserNotificationState(out int state)`. 2 (busy), 3 (Direct3D full
  screen) and 4 (presentation) mean something fills the screen; 1, 5, 6 and 7 do not. Verified
  from a process started by Task Scheduler in the owner's session: it returned 5 while a video
  played in a browser window that was not full screen.
- Animations wanted: `SystemParametersInfoW(0x1042 SPI_GETCLIENTAREAANIMATION, 0, out bool, 0)`.
- Windows build: `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion`, values `CurrentBuild`
  (a string, `26200` on the reference PC) and `UBR` (a DWORD, `8655` there on 2026-12-03). Read
  once at start, without write access. Section 8 says what they decide.

### 3.5 Task Scheduler (verified 2026-11-28, unelevated, on a throwaway task)

Through COM: `Schedule.Service` → `Connect()` → `GetFolder("\\")`.

| Fact | Detail |
|---|---|
| Registering from XML | `folder.RegisterTask(name, xml, 6, null, null, 3, null)` (6 = create or update, 3 = interactive token). The XML carries the principal: `<UserId>` = the user's SID string, `<LogonType>InteractiveToken</LogonType>`. Returns the registered task. |
| Highest privileges | The same call with `<RunLevel>HighestAvailable</RunLevel>` from an unelevated process fails with 0x80070005. With flag 1 (validate only) it succeeds unelevated and registers nothing, so the XML can be checked without rights. XML with a bad value fails with 0x80041318 and a position; XML that is cut short fails with 0x8004131A. |
| Action | `<Command>"C:\path with spaces\x.exe"</Command>`, with the quotes, works. |
| Parameter | With `<Arguments>--task $(Arg0)</Arguments>`: `task.Run("trim")` starts the program with `--task trim`. When the trigger fires, or on `task.Run(null)`, the program receives the **literal text** `--task $(Arg0)`. |
| Queue | `<MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>`: a second `Run` while one instance is running starts when the first ends (measured: 40 ms later). |
| Repetition | `<TimeTrigger><StartBoundary>2026-11-28T15:46:06</StartBoundary><Enabled>true</Enabled><Repetition><Interval>PT1M</Interval><StopAtDurationEnd>false</StopAtDurationEnd></Repetition></TimeTrigger>` fired at 15:46:06 and 15:47:07. A start boundary in the past is fine: the next run is the first boundary + k × interval that lies ahead (boundary 200 min ago, PT90M → next run 70 min from now). Local time, no zone suffix. |
| Daily | `<CalendarTrigger><StartBoundary>2026-11-29T03:00:00</StartBoundary><Enabled>true</Enabled><ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay></CalendarTrigger>` gives next run 03:00, also with a boundary three days in the past. |
| No triggers | `<Triggers />` is valid; `NextRunTime` is then 1899-12-30. |
| Reading | `folder.GetTask("\\" + name)` → `.Enabled`, `.State` (1 disabled, 3 ready, 4 running), `.NextRunTime`, `.Xml`, `.Definition.Triggers.Count`, `.Definition.Principal.RunLevel` (1 = highest), `.Definition.Actions`. A missing task: 0x80070002. `Run` on a disabled task: 0x80041326. |
| Self-update | A program started by the task can re-register that same task (new triggers) while it runs; it took 0.18 s. |
| Rights | A user who has only read access to a task can read it and run it on demand, and cannot change or disable it (0x80070005). Windows adds read access for the task's principal by itself. |
| Do not | Do not pass an `sddl` to `RegisterTask` (it was ignored on update) and never call `SetSecurityDescriptor`: called unelevated it returned "access denied" and still rewrote the task file's permissions. |
| Priority | `<Priority>6</Priority>` gives the started process normal priority. |

### 3.6 Class 5, SystemProcessInformation (verified 2026-12-03)

Used only for the bill pane's `Memory in use` part (5.7), at most every 10 s. Buffer: start at
1 MB; on status 0xC0000004 grow to the returned length plus 64 KB and retry; keep the buffer
between calls. On the reference PC, with 576 processes, a call returned 1.24 MB (each entry is
followed by its threads).

Entries are chained: each starts with a 32-bit `NextEntryOffset` (0 on the last). x64 offsets in
an entry:

| Offset | Field | Verified against |
|---|---|---|
| 0x00 | NextEntryOffset (uint) | the walk ends on 0 after 576 entries; `Get-Process` a moment later still listed 566 of their ids |
| 0x08 | WorkingSetPrivateSize (bytes, 64-bit) | sum over all entries 24,930 MB; counter "\Process(_Total)\Working Set - Private" 25,044 MB a moment later |
| 0x38 | ImageName: Length in bytes (ushort); the buffer pointer is at 0x40 | `Get-Process` names, all 566 matched (with `.exe` removed); empty for the idle process |
| 0x50 | UniqueProcessId (pointer-sized) | `Get-Process` ids |
| 0x90 | WorkingSetSize (bytes, pointer-sized) | `Get-Process` WorkingSet64: 565 of 566 within 8 MB |

The idle process (id 0) is skipped. `Memory Compression` and `vmmemWSL` are ordinary entries
(2,344 MB and 5,869 MB of private working set on the reference PC that day).

Cost: 3.5 to 6.7 ms of CPU per call, nearly all of it in the kernel (the app's own refresh,
four runs of 200 calls with about 560 processes; the walk and the grouping take about 0.2 ms
of it, with no garbage collection). That is why it runs only every 10 s and only while the part
shows (section 11).

## 4. Sampling and derived values

One UI-thread timer. Each tick takes one sample:

| Value | Definition |
|---|---|
| CPU total % | 100 × (1 − Δidle ÷ (Δkernel + Δuser)) |
| CPU kernel % | 100 × (Δkernel − Δidle) ÷ (Δkernel + Δuser) |
| Memory in use | (PhysicalTotal − AvailablePages − modified) × page when the class 80 call of the same sample succeeded; otherwise (PhysicalTotal − AvailablePages) × page. The first is Task Manager's "In use". |
| Available | AvailablePages × page |
| Modified | (ModifiedPageCount + ModifiedNoWritePageCount) × page (3.2): memory waiting to be written to disk |
| Cached | (standby + modified) × page |
| File cache | ResidentSystemCachePage × page (3.1) |
| Commit, commit limit | CommittedPages, CommitLimit × page |
| Paged pool | PagedPoolPages × page |
| Paged pool in RAM | ResidentPagedPoolPage × page |
| Non-paged pool | NonPagedPoolPages × page |
| Kernel pool | paged pool + non-paged pool |
| Kernel pool in RAM | paged pool in RAM + non-paged pool |
| Process starts per second | Δ Proc.NonPagedAllocs (uint wrap-safe) ÷ elapsed seconds |
| Tokens held | Toke paged outstanding |
| Tokens leaked per second | see "Token leak rate" below |

Use a Stopwatch for elapsed time; never assume the tick interval.

**Why memory in use leaves out modified memory** (changed in 2.1). Until 2.0 memory in use was
PhysicalTotal − AvailablePages, which counts the modified list as in use. Task Manager does not:
its In use, Modified, Standby and Free add up to the total. Right after a move out of RAM the
modified list holds what was just pushed out of the working sets until it is written to disk,
so 2.0 showed far more in use than Task Manager. Measured 2026-12-03 after a move at 40 GB in
use: PoolWatch said 41,563 MB → 32,812 MB while Task Manager showed about 20 GB; four minutes
later Task Manager read In use 29,050 MB, Modified 197 MB, Standby 33,769 MB, Free 17 MB of
63,032 MB. Every reading of memory in use (the window, `--trim`, `--task`, the run log, the
helper log, `--dump`) comes from this one definition. Samples taken before 2.1 are not
converted: the history is kept in memory only, and run log entries keep the numbers they were
written with.

**Token leak rate.** The token count is leaked tokens plus tokens in live use, and the live part
jumps up by tens whenever programs start. Measured on the reference PC over 150 quiet seconds (true
drift 0.09 per second): the difference of two readings 60 s apart swung between −0.38 and +0.48
per second; the method below stayed between −0.12 and +0.35. So:

- `floor(t, w)` = the lowest tokens-held value among the samples in the `w` seconds ending at `t`.
- Readout and status: `(floor(now, 10) − floor(now − 60, 10)) ÷ 60`. With less than 70 s of
  history, use the oldest complete 10 s window and the real time between the two window ends;
  that early figure is provisional: show it in the secondary ink with no status mark. With less
  than 20 s of history there is no value yet (show a dash).
- Graph: `(floor(now, 5) − floor(now − 20, 5)) ÷ 20`, plotted as max(0, value).
- Windows are in seconds, not samples, so the update speed does not change the meaning.
- The readout never shows a negative number: display max(0, value).

History: keep 2 hours of samples with timestamps in preallocated arrays (ring buffer). Changing
the update speed must not corrupt the time axis: plot by timestamp.

Pool tag bookkeeping: every 10 s store a snapshot (tag, pool, outstanding, bytes) in a ring of 7,
so "change in the last minute" = now − the snapshot 60 s ago. Until 60 s of history exists, show
the change since start, scaled to a per-minute figure, in the secondary ink.

Update speeds: 0.5 s, 1 s (default), 2 s, 5 s. Sampling continues whichever view is showing.

## 5. Window

### 5.1 Design language

PoolWatch shares its design language with another desktop app by the same author, a usage-cost
tracker, called "the tracker" below. The tracker is not part of this repository; everything
PoolWatch takes from it is written out in this section.

The tracker describes itself as "a ledger written in blue-black ink": figures are set in
Bahnschrift, "the typeface of meters and gauges", everything else in the system UI face; one
hue, blue, carries magnitude and is the only accent; other colours appear only where things must
be told apart. PoolWatch is the same idea applied to a meter that is read live:

1. One surface. No cards, no boxed panels, no gradients, no shadows (the hover tip is the one
   exception, as in the tracker). Things are separated by 1 px rules and by space.
2. Figures in Bahnschrift, with every digit the same width; words in Segoe UI Variable Text.
3. One hue draws every graph, bar and meter. The owner asked (2026-11-28, on seeing the first
   pictures) to keep PoolWatch's own green palette rather than take the tracker's blue, so that
   hue is teal. Orange appears in exactly one place, where a second series must be told apart
   (tokens leaked against process starts).
4. Controls are the tracker's: a top bar with a travelling underline, segmented controls with an
   ink thumb, switches, outlined buttons with one ink-filled primary button, underlined links.
5. Sentence case everywhere. No all-caps labels, no middle dots joining phrases, no arrows on
   buttons or links.
6. Nothing moves at rest. Motion only answers something the owner did, or a rare event.

### 5.2 Colours

The roles are the tracker's tokens; the colours are PoolWatch's own green palette from the
fourth build (the owner's choice, see 5.1): the same blue-green neutrals, teal and orange graph
colours and status colours, with the few extra roles the new layout needs (a third ink, an
accent, a meter ramp) derived from them. Follow the theme chosen in Settings (section 5.10):
Windows' app theme by default (`HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize`,
`AppsUseLightTheme`, re-read on `WM_SETTINGCHANGE` "ImmersiveColorSet"), or always light, or
always dark.

| Token | Light | Dark | Used for |
|---|---|---|---|
| plane | `#edf2f3` | `#0f1b22` | title bar, top bar |
| surface | `#ffffff` | `#15232b` | every view; text on the ink thumb and on the primary button |
| wash | `#f4f7f8` | `#1a2a33` | not used at rest; available for a pressed or hovered row |
| ink | `#13212a` | `#e9f0f2` | main text, figures, the tab underline, the segment thumb, the primary button, the rule above and below a ledger total, table header rule |
| ink-2 | `#47575f` | `#b5c3c9` | secondary text: help text, labels beside figures, unselected tabs and segments |
| ink-3 | `#5f6f77` | `#8a9ca5` | notes, axis and scale text, the hover hairline |
| rule | `#e4eaec` | `#22343d` | 1 px rules between rows, gridlines |
| rule-strong | `#b7c3c8` | `#3d525c` | control borders, plot baselines, the switch track when off, trim markers |
| accent | `#007a62` | `#2fd3b0` | links, the switch track when on, focus rings |
| accent-wash | `#dff5ef` | `#12362f` | not used at rest |
| good | `#0aac23` | `#0aac23` | the live dot, the "not leaking" mark, a success tick |
| warn | `#fbb315` | `#fbb315` | the "slow leak" mark, the warning triangle |
| bad | `#dc3c3d` | `#dc3c3d` | the "leaking" mark and the error glyph (shapes, not text) |
| bad-text | `#c12f30` | `#ee6b6a` | error text, an invalid field's border |
| meter-track | `#cdeee6` | `#134238` | the meter's track |
| meter-fill | `#00997c` | `#4fd6b9` | the meter's fill |
| brand | `#00896f` | `#00a888` | the brand mark's square |
| brand-ink | `#ffffff` | `#06201b` | the letter on the brand mark |
| series-1 | `#00b894` | `#00a888` | every graph line and area, every share bar |
| series-2 | `#f47230` | `#e76624` | tokens leaked per second (token leak strip only) |

Checked on 2026-11-28: every text colour has at least 4.5:1 contrast on the surface it is used
on (ink-3 on the plane in the light theme: 4.6:1); series 1 and 2 pass the data-visualisation
palette validator's colour-vision and lightness checks on both surfaces. On the light surface
the two series colours have less than 3:1 contrast with white, which is acceptable only
because every series has its readout and key beside the graph; keep those. Do not substitute
other colours, and do not introduce a colour that is not in this table. Glyph inside a status
mark: white on bad, none on warn (a plain filled triangle), and the good mark is a tick drawn in
the good colour.

Where the rest of this specification says heat-1, heat-2, heat-4, heat-5 or heat-ink-4, read:
meter-track (light), meter-track (dark), meter-fill in the light theme and brand for the brand
mark, meter-fill (dark), and brand-ink.

Text never wears a series colour: identity comes from the key drawn beside the text. Status
colours (good, warn, bad) never appear alone: each comes with a glyph of its own shape and a word.

Title bar: `DwmSetWindowAttribute` 20 (dark mode) as before, plus 35 (`DWMWA_CAPTION_COLOR`) =
plane and 36 (`DWMWA_TEXT_COLOR`) = ink, so the title bar and the top bar read as one band.
Ignore failures (Windows 10 has neither 35 nor 36).

### 5.3 Type and figures

Two faces, as in the tracker. Sizes are at 100% scaling; scale them with DPI.

| Role | Face | Size |
|---|---|---|
| UI text | `Segoe UI Variable Text` (fallback `Segoe UI`) | 13 px, line height 1.45 |
| UI text, emphasised | `Segoe UI Variable Text Semibold` (fallback `Segoe UI Semibold`) | 13 px |
| Notes | `Segoe UI Variable Text` | 12 px |
| Figures | `Bahnschrift SemiBold` (fallback `Segoe UI Semibold`) | by role, below |
| Figures, total | `Bahnschrift` with the bold style | 17 px |
| Axis and scale text | `Bahnschrift` (regular) | 11 px, ink-3 |

GDI and GDI+ expose these families by these names on the reference PC (checked): `Segoe UI Variable
Text`, `Segoe UI Variable Text Semibold`, `Bahnschrift`, `Bahnschrift SemiBold`. Bahnschrift has
no weight 500; where the tracker's stylesheet says 500 or 600 for a figure, use SemiBold.

Figure sizes: hero 52 px; page title 26 px; strip readout 24 px (30 px in the paged pool strip);
brand name 16 px; ledger and table amounts 14 to 15 px as stated per view; figures inside a note
12.5 px.

**Tabular figures.** A number that changes while the owner watches must not shift sideways as
its digits change, and columns of numbers must line up. Bahnschrift's digits are proportional by
default (measured at 40 px: "1" is 13 px wide, "4" and "8" are 23, the rest 20 to 22), and
neither GDI nor GDI+ can switch on the font's tabular feature. So every piece of text set in
Bahnschrift is laid out by PoolWatch: each digit 0 to 9 is centred on a cell as wide as the
digit 0 of that font and size (GDI's whole-pixel advance for it); every other character keeps
its own width. The digit 0 sets the cell, not the widest digit: in the first pictures of the
fifth build the cell was the widest digit rounded up, which at 12.5 px made every digit 8 px
wide where the font's own are 6.6, and numbers looked spaced out. The two digits that are a
little wider than 0 (4 and 8) simply use part of the gap on either side. Measuring uses the same rule. One `ExtTextOutW` call per string with a `lpDx`
array does it (add half of a digit's spare width to the advance of the character before it and
half to its own); cache the ten digit widths per font. This applies everywhere a figure is
drawn, including axis text.

Every number that changes live is a figure and is set in Bahnschrift, also inside a sentence or
a note: in "1.96 GB in RAM" the "1.96 GB" is a figure and "in RAM" is UI text.

### 5.4 Window

- Title `PoolWatch`. Standard Windows frame and title bar (coloured as in 5.2).
- Every measurement in section 5 is at 100% scaling and is multiplied by the DPI scale factor.
- Default client size 1180 × 860 at 100%. Minimum client size 960 × 620. Saved bounds smaller
  than the minimum are raised to it when restored.
- Bounds saved by version 1 are for a different layout: when the setting `LayoutVersion` is
  missing or below 2, ignore the saved size once (keep the saved position if it is on a visible
  monitor), use the default size, and write `LayoutVersion` = 2.
- **No scrollbars, ever**, and nothing scrolls. Every view's layout is a pure function of the
  client size: when there is less room, a view shows less (each view says what it drops, and in
  which order). The window never uses `AutoScroll`.
- The window is: the top bar (5.5), a 1 px rule in the rule colour, then one view on the surface
  colour. Four views: Monitor (5.7), Pool tags (5.8), Schedule (5.9), Settings (5.10). The last
  view shown is remembered (`View`).
- Each view keeps its bottom padding free for the status line (5.11).
- When the window is first placed, and when saved bounds are restored, its size is reduced to
  fit the working area of its monitor (never below the minimum size), and it is moved so that
  it lies inside that working area. On a 1280 x 720 display the default size does not fit.
- The window icon and `app.ico`: a rounded square (corner radius 23% of its size) filled with
  `#00896f`, with a white capital P in Bahnschrift bold, optically centred, cap height about 56%
  of the square. Sizes 16, 20, 24, 32, 40, 48, 64, 256.

### 5.5 Top bar

52 px high, plane colour, contents vertically centred, 20 px padding left and right.

From the left:

- Brand mark: 22 × 22, corner radius 5, in the brand colour, with the letter P in Bahnschrift
  bold 16 px in brand-ink. Then, 9 px on, the name `PoolWatch` in Bahnschrift SemiBold 16 px, ink.
- 28 px on, the tabs: `Monitor`, `Pool tags`, `Schedule`, `Settings`. Each tab is as tall as the
  bar, with 12 px padding left and right, 2 px between tabs; 13 px UI text in ink-2; the current
  tab in ink and semibold. One 2 px underline in ink (1 px corner radius) lies on the bar's
  bottom edge under the current tab's text padding box; it travels to a newly chosen tab
  (5.12). Hovering a tab turns its text ink and shows a wash behind it: ink at 6% opacity,
  corner radius 6, inset 11 px from the top and bottom of the bar.

From the right:

- The live status: a 7 px dot in good, 7 px on, 12 px text in ink-3.
  - Normally: `Live, every 1 s` (the update speed).
  - While a move out of RAM is waiting for the permission prompt: the dot becomes a turning ring
    (9 px, 2 px stroke in good, open at the top) and the text is `Waiting for permission…`.
  - While the move runs: the ring, and `Moving memory out of RAM…`.
  - When a move finishes successfully (by hand or scheduled, while the window is open): one ring
    spreads from the dot and fades, once, over 1.2 s.
- 18 px to its left: the label `Show last` in ink-3, 8 px on, a segmented control (5.6):
  `1 min`, `5 min`, `30 min`, `2 hours`. It sets the time span of the Monitor view's graphs and
  stays in the bar on every view. If the bar's contents do not fit the width (the longest live
  status text included), the label `Show last` is left out.

### 5.6 Controls

Every control below is its own child window, and its window text is its caption exactly as
written in this specification (tests find controls by caption). A control that is not showing
is hidden, disabled for Tab, and not just painted over.

- **Segmented control.** A track with 2 px padding, a 1 px rule-strong border and corner radius
  7. Segments have 3 px padding above and below, 10 px left and right, 13 px UI text in ink-2
  (ink on hover). One thumb in ink, corner radius 5, lies under the chosen segment, whose text
  is in the surface colour; the thumb slides to a newly chosen segment (5.12). Each segment is a
  child window whose caption is its text. The group is one Tab stop (the chosen segment); Left
  and Right move the choice.
- **Switch.** 36 × 20, corner radius 10. Off: track in rule-strong, thumb at the left. On: track
  in accent, thumb at the right. The thumb is a 16 px circle in the surface colour, 2 px in from
  the track's edge, with a faint 1 px shadow below it; it slides when toggled (5.12). Disabled:
  the whole switch at half strength. Space or Enter toggles. The caption is the setting's name.
- **Button.** 5 px padding above and below, 12 px left and right, corner radius 5, 13 px UI
  text. Outlined (default): surface background, 1 px rule-strong border, ink text; hover: border
  in ink-2; disabled: ink-3 text and a rule border. Primary: ink background, no border, text in
  the surface colour; disabled: background in rule-strong. While pressed, a button is drawn 1 px
  smaller on every side. Busy: disabled, with a small turning ring (10 px, 2 px stroke) after
  the caption.
- **Link.** 13 px UI text in accent with a 1 px underline 2 px below the baseline; on hover the
  underline is 2 px thick. Enter or Space activates.
- **Field.** A one-line text box: 1 px rule-strong border, corner radius 5, surface background,
  5 px padding above and below, 8 px left and right, 13 px text in ink. It hosts a borderless
  standard edit control. Hover: border in ink-2. Invalid content: border in bad.
- **Focus.** Keyboard focus shows a 2 px accent outline 2 px outside the control (corner radius
  following the control). It shows for keyboard focus only, not after a mouse click.
- **Tip.** The hover tip on the graphs and the tooltip on the two "move out of RAM" buttons:
  surface background, 1 px rule-strong border, corner radius 6, 12 px text, padding 9 px above
  and below and 11 px left and right, and the tracker's soft shadow where the platform allows it
  (a tooltip window may have a plain border instead).

### 5.7 Monitor view

```
+----------------------------------------------------------------------+---------------------+
| Paged pool          15 GB ┬─────────────────────────────────────────  | Kernel pool   Copy  |
| 11.4 GB                   │   line = size, filled area = part in RAM  | 17.1 GB             |
| ■ 1.96 GB in RAM   7.5 GB ┼ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─   | Memory held by ...  |
|                         0 ┴─────────────────────────────────────────  |                     |
|----------------------------------------------------------------------| Paged pool, in RAM  |
| Non-paged pool       8 GB ┬─────────────────────────────────────────  | Paged pool, not ... |
| 5.76 GB                 0 ┴─────────────────────────────────────────  | Non-paged pool      |
| always in RAM                                                         | Total ============= |
|----------------------------------------------------------------------|                     |
| Token leak  ✓ Not leaking ...                                         | Paged pool in RAM   |
| ... four more strips: Token leak, Memory in use, Commit, CPU          | [=======-----------]|
|----------------------------------------------------------------------| [Move out of RAM]   |
|                            5 min     4       3       2       1    now | Last run ...        |
| 14:05 status line                                                     | Memory in use  29 GB|
+----------------------------------------------------------------------+---------------------+
```

Two panes side by side. The **bill pane** on the right is 372 px wide and is shown when the
client is at least 1080 px wide; below that it is hidden and the strips take the whole width.

**Strips pane.** Padding: 24 px left, 18 px top, 20 px right, 26 px bottom. It holds six strips
sharing one time axis, newest sample at the right edge like a chart recorder, then a 22 px row
for the time axis. Columns: a 212 px gutter for words and readouts, a 44 px column for scale
text, and the plot, which takes the rest.

- Strip heights: the paged pool strip is 1.6 times the height of each of the other five. The
  unit height is whatever the pane gives; it is at least 72 px (the window's minimum height
  guarantees that).
- Each strip is a ledger row: its bottom edge is a 1 px line across the whole pane, in rule
  under the gutter and scale columns and in rule-strong under the plot, where it is the plot's
  baseline. The plot starts 8 px below the strip's top edge.
- No plot background: graphs are drawn straight on the surface.

Graph marks:

| Strip | Scale | Series |
|---|---|---|
| Paged pool | 0 to a round number above the visible maximum | size: series-1 line. In RAM: series-1 filled area. |
| Non-paged pool | 0 to a round number above the visible maximum | series-1 line with a 10% wash |
| Token leak | 0 to a round number above the visible maximum, at least 10 per second | process starts per second: series-1 line, no fill. Tokens leaked per second: series-2 line with a 10% wash. One shared axis, both in events per second. |
| Memory in use | 0 to physical total | series-1 line with a 10% wash |
| Commit | 0 to commit limit | series-1 line with a 10% wash |
| CPU | 0 to 100% | total: series-1 line. Kernel: series-1 filled area. |

- "Whole and part" rule: when one series is part of another, both use series-1; the whole is a
  2 px line, the part is a filled area (22% opacity) with a 1.5 px top line.
- Lines 2 px, round joins, anti-aliased. Never dashed.
- Gridlines: 1 px in rule, at the top of the scale and at half scale. Vertical ones at the time
  ticks, drawn as in the fourth build. The baseline is the strip's bottom line.
- Scale text, right-aligned in its column and ending 8 px before the plot: the top of the scale
  on the top gridline, half scale on the half gridline (only when the plot is at least 56 px
  tall), and `0` on the baseline. Text is centred on its line but kept inside the strip.
- Scale steps use 1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8 × powers of ten: the smallest step that is
  at least 10% above the visible maximum (so 11.1 GB sits on a 15 GB scale, 5.8 GB on 8 GB).
  A scale only changes when the data needs it (grow at once; shrink only when the maximum has
  been below 60% of the scale for the whole visible span).
- When there are more samples than pixels, draw one point per pixel column using the maximum in
  that column.
- **Gaps.** A series is not drawn where there is nothing to draw: its line and its fill end at a
  value that could not be read, and where no sample arrived for more than 20 s (the PC was
  asleep, or PoolWatch was held up; four times the slowest update speed), and start again at the
  next value. With several samples per pixel column, a missing value counts only when it leaves a
  whole column empty.
- A move out of RAM leaves a marker: a 1 px vertical line in rule-strong through the paged pool
  plot at that time, with the word `moved` beside it at the top (11 px, ink-3). Scheduled moves
  that happen while the window is open get one too. When two markers are so close that their
  words would overlap, only the newer one keeps its word.
- Time axis: tick labels under the plot as in the fourth build (`5 min`, `4`, `3`, `2`, `1`,
  `now`), axis text style.

Gutter of each strip, from 6 px below the strip's top edge:

1. The strip's name: 13 px semibold, ink.
2. The readout: a figure, 24 px (30 px for paged pool), ink. A unit or "of" phrase that follows
   it on the same line is 13 px UI text in ink-2, on the same baseline.
3. Notes: 12 px in ink-3, figures inside them 12.5 px in ink-2. Notes that do not fit in the
   strip's height are dropped from the bottom.

| Strip | Readout | Notes, in order |
|---|---|---|
| Paged pool | `11.4 GB` | area key, `1.96 GB in RAM` |
| Non-paged pool | `5.76 GB` | `always in RAM` |
| Token leak | series-2 line key, `0.2` then `per second` | series-1 line key, `1.0 process starts per second`; then `3,709,973 tokens held` |
| Memory in use | `21.9 GB` then `of 61.6 GB` | `39.7 GB available`; then `24.0 GB cached`; then, only while modified memory (section 4) is at least 1 GB, `11.9 GB waiting to be written to disk` |
| Commit | `59.3 GB` then `of 81.1 GB` | none |
| CPU | `6%` | area key, `kernel 3%` |

Keys: an area key is a 10 × 10 square with corner radius 2, filled like the area it stands for
(series colour at 22% with a 1.5 px top line in the full colour); a line key is a 10 × 2 bar in
the series colour, centred on the text's x-height. A key sits 6 px before the text it names.

Token leak status mark, on the name line after `Token leak`, 10 px on: a 12 px glyph and a word
in 12 px ink-2.

| Leak rate (the readout value) | Mark |
|---|---|
| 5 per second or more | bad: filled circle with a white `!`; `Leaking` |
| 1 to 5 per second | warn: filled triangle; `Slow leak` |
| below 1 per second | good: a tick; `Not leaking` |

The 1 per second boundary is eight times the measured noise of the readout. No mark until the
full 60 s comparison exists (70 s of history); until then the readout is in ink-2.

For the first 10 minutes after the owner signs in, the readout is not judged either: programs
are still starting, each holds tokens of its own, and the count climbs without any leak (after
the restart of 2026-11-28 the window said "Slow leak" for that reason, and the owner asked why
a restart had not helped). During that time the mark is a small hollow circle in ink-3 with the
words `Starting up`, and the notification-area icon has no dot. The sign-in time comes from
`WTSQuerySessionInformationW` (current session, class `WTSSessionInfo`, its `LogonTime`); if
that fails, use the time Windows started.

When the bill pane is hidden, the button `Move out of RAM` (outlined) sits in the paged pool
gutter, 6 px below its last note. When it asks first (section 6), it gives way to `Move anyway`
(outlined) with `Cancel` (outlined) 8 px to its right, and the question is on the status line.

**Bill pane.** A 1 px rule down its left edge; padding 18 px top, 24 px left and right, 28 px
bottom. It always shows the latest sample (it does not follow the hover hairline). From the top:

1. Title row: `Kernel pool`, 15 px semibold. At the right end of the row, the link
   `Copy readings`.
2. Hero: the kernel pool, a 52 px figure.
3. 4 px below, a sentence in ink-2 that wraps to the pane:
   `Memory held by Windows and its drivers. {kernel pool in RAM} of it is in RAM.`
   (the amount is a 14 px figure in ink).
4. 14 px below, the ledger. Rows have 9 px padding above and below and a 1 px rule between
   them. Each row: a label at the left (13 px, ink), a share at the right of the middle (12 px
   figure, ink-3, right-aligned 96 px in from the pane's right padding edge), and an amount
   right-aligned at the edge (15 px figure, ink).

   | Label | Share | Amount |
   |---|---|---|
   | `Paged pool, in RAM` | share of the kernel pool, `11%` | paged pool in RAM |
   | `Paged pool, not in RAM` | `55%` | paged pool − paged pool in RAM |
   | `Non-paged pool` | `34%` | non-paged pool |
   | `Total` (semibold) | none | kernel pool, 17 px bold figure |

   The total row has a 1 px ink rule above it and a double ink rule below it (two 1 px lines,
   1 px apart), as on the tracker's bill.
5. 16 px below: `Paged pool in RAM {n}%` (ink-2, the figure 14 px in ink), then 6 px below, a
   meter: 6 px high, corner radius 3, as wide as the pane's content; track in meter-track, fill in
   meter-fill, from the left, share = paged pool in RAM
   ÷ paged pool.
6. 14 px below: the primary button `Move out of RAM`. Then two lines of 12 px text in ink-3,
   8 px and 4 px apart:
   - the last run, if the run log (7.5) has an entry (wording in 5.15);
   - the schedule (wording in 5.15), followed by the link `Change the schedule`, which shows the
     Schedule view.

   When the button asks first (section 6), it gives way to the primary button `Move anyway`
   with the outlined `Cancel` 8 px to its right, and in place of the two lines (and the link)
   the question is written in 13 px ink, its amount a 14 px figure, wrapping to the pane (three
   lines at most, which the room of the three 12 px lines holds at every scale).
7. 26 px below: heading `Memory in use` (13 px semibold) and, at the right end of its line,
   memory in use as of the part's last refresh (a 14 px figure, ink). Then eight compact ledger
   rows: 5 px padding above and below and a 1 px rule between rows; a label at the left (13 px,
   ink, cut with an ellipsis before it reaches the share), the share of memory in use
   right-aligned 96 px in from the pane's right padding edge (12 px figure, ink-3), and the
   amount right-aligned at the edge (14 px figure, ink).

   | Label | Amount |
   |---|---|
   | the program with the most memory | the private working set (3.6) of all its processes |
   | the second | the same |
   | the third | the same |
   | `All other programs` | the private working sets of every other process |
   | `Paged pool in RAM` | paged pool in RAM |
   | `Non-paged pool` | non-paged pool |
   | `File cache` | file cache (section 4) |
   | `Other` | memory in use minus the seven rows above, never below 0 |

   - A program is an image name: processes with the same name count as one (`chrome` for all
     of a browser's processes), names compared without regard to case. Its label is the name
     without `.exe`, except `vmmemWSL` → `WSL and Docker` and `Memory Compression` →
     `Compressed memory`.
   - A private working set is a process's own pages in RAM, the figure Task Manager shows in
     its Memory column. What programs share (program files, mapped files), page tables, driver
     code and the rest of Windows are not in any program row; they are `Other`.
   - Refresh when the part comes into view and then every 10 s while it shows (the window
     visible, on the Monitor view, with the part laid out), never otherwise (section 11). A
     refresh reads class 5 once and takes the other rows and the heading's figure from the
     latest sample at that moment, so the rows add up to the heading's figure. Between
     refreshes the part does not change, though the strip's readout does.
   - If the class 5 call fails, the program rows and `Other` show a dash.
   - The part shows only if the whole of it fits. It fits at the default size; the next part
     then does not, until the window is taller.
8. 26 px below: heading `Largest pool tags` (13 px semibold). Then rows, largest bytes first,
   each with 6 px padding above and below and a 1 px rule between rows:
   - first line: what the tag is (or the tag itself when PoolWatch has no description), 13 px
     ink; the size right-aligned, a 14 px figure;
   - second line, 12 px ink-3: the tag and its pool (`Toke, paged`), then, when the change is
     not zero, `, +120 objects per minute` (the number a figure);
   - 5 px below, a bar 4 px high in series-1, square at the left and with 2 px corners at the
     right, as long as the tag's share of the largest size among the rows shown (at least 2 px,
     never wider than the row). Sorted by growth, the largest is often not the first row.

   Show as many rows as fit, up to 6, then the link `All pool tags` (shows the Pool tags view).
   If fewer than 2 rows fit, or part 7 is not shown, leave the whole part out.
9. If the whole of it still fits after six tag rows: 26 px below, heading `Token leak`, then
   three ledger rows (`Tokens leaked` → `0.2 per second`, `Process starts` → `1.0 per second`,
   `Tokens held` → `3,709,973`), then a 12 px line `Workaround on.`, `Workaround off.` or, when
   the value cannot be read, `Workaround state unknown.`, followed 6 px after its words by the
   link `Workaround settings` (shows the Settings view). When Windows' build is one
   section 8 can judge, 4 px below that, its line about Microsoft's fix (wording in 5.15), 12 px
   ink-3 with figures in ink-2, wrapping to at most two lines.

Parts 1 to 6 always fit at the minimum window height. The bill pane repaints only when one of
its strings changes.

### 5.8 Pool tags view

Padding: 18 px top, 24 px left and right, 24 px bottom.

1. A row of readings, as on the tracker's Breakdown view. The first is the hero: label
   `Kernel pool` (13 px, ink-2), a 52 px figure, note `paged and non-paged` (12 px, ink-3).
   The others stand to its right, bottom-aligned with it, each separated from the one before by
   a 1 px rule with 26 px of space on both sides: label (13 px, ink-2), a 24 px figure, a note.

   | Label | Figure | Note |
   |---|---|---|
   | `Paged pool` | paged pool | `{x} in RAM` |
   | `Non-paged pool` | non-paged pool | `always in RAM` |
   | `Tags in use` | number of tag and pool pairs holding bytes | `kernel memory labels` |
   | `Largest tag` | its size | `{tag}, {what it is}`, or `{tag}` alone |

   Readings that do not fit the width are dropped from the right.
2. 30 px below: the heading `Largest pool tags` (13 px semibold) at the left; at the right, the
   label `Sort by` (ink-3) and a segmented control `Size`, `Growth`.
3. 8 px below: the table, as wide as the view's content.

   | Column | Width | Alignment | Content |
   |---|---|---|---|
   | `Tag` | 70 | left | the tag, semibold; trailing spaces not shown |
   | `What it is` | takes the rest | left | plain words from the built-in list; empty when unknown |
   | `Pool` | 100 | left | `paged` or `non-paged`, ink-2 |
   | `Objects` | 120 | right | figure |
   | `Change per minute` | 150 | right | figure, signed, ink |
   | `Size` | 110 | right | figure, semibold weight |
   | (no header) | 150 | left | a 4 px bar in series-1, corner radius 2, share of the largest size among the rows shown (whatever the order), never wider than the column |

   Header: 12 px text in ink-2, 7 px padding above and below, a 1 px rule in **ink** under it.
   Rows: 7 px padding above and below, 14 px between columns, a 1 px rule in the rule colour
   under each; UI text 13 px, figures 14 px. As many rows as fit.
- Each tag appears once per pool where it has bytes.
- Sort by Size (default): largest bytes first. Sort by Growth: largest byte growth over the last
  minute first.
- "What it is" comes from a built-in list for common tags, in plain words. At least: Toke token
  objects; SeAt token attributes; SeTd token dynamic parts; SeDt token attribute table; SeTl
  token locks; File file objects; `D2d ` device name strings; Proc process objects; Thre thread
  objects; MmSt mapped file page tables; MmCa mapped file control areas; FMfn file name cache;
  Ntff, NtfF, NtxF NTFS file records; CM16, CM25, CM31 registry; ReTa lock owner tables; Even
  event objects; Vad, VadS virtual address ranges; Mdl I/O buffer descriptions; Key registry key
  objects; EtwB, EtwR event tracing.
- Refresh the table every 2 s at most, and the tag rows in the bill pane every 10 s (the
  snapshots behind "change per minute" are 10 s apart).

### 5.9 Schedule view

Padding: 18 px top, 24 px left and right, 24 px bottom. Content is at most 860 px wide.
The mechanism behind this view is section 7.

1. Page title `Schedule`: a 26 px figure-face heading in ink (Bahnschrift SemiBold).
2. 6 px below, 13 px text in ink-2, at most 620 px wide:
   `PoolWatch can move memory out of RAM by itself. Runs carry on when this window is closed and after a restart, for as long as this is switched on. Moving memory out frees RAM; it does not shrink the pool.`
3. 16 px below, setting rows. Each row has 13 px padding above and below and a 1 px rule under
   it; on the left the name (13 px semibold) and under it the help text (13 px, ink-2, at most
   430 px wide, wrapping); on the right, vertically centred, the control.

   | Name | Help | Control |
   |---|---|---|
   | `Run automatically` | `Windows asks for permission once, the first time you switch this on.` | switch |
   | `How often` | for `Every`: `From every 5 minutes to every 24 hours.` For `Daily at`: `Once a day. If the PC is off or asleep at that time, the run happens when it is next on.` | segmented `Every`, `Daily at`; 8 px on, for `Every`: a field 56 px wide (right-aligned digits), 8 px on, segmented `minutes`, `hours`; for `Daily at`: a field 68 px wide holding a time such as `03:00` |
   | `Skip a run when little is in RAM` | `A run is skipped while less paged pool than this is in RAM. That saves a slow minute and disk writes. {x} is in RAM now.` | segmented `Never skip`, `2 GB`, `4 GB`, `8 GB` |
   | `Skip while something is full screen` | `Moving memory out makes running programs stutter for a moment, so a run is skipped while a game, a video or a presentation fills the screen.` | switch |

   The four rows can be changed whether or not `Run automatically` is on; they take effect when
   it is.
4. 16 px below, two lines with a 110 px label column (labels in ink-2, values in ink):
   `Next run` and `Last run` (wording in 5.15). At the right end of this block, the outlined
   button `Move out of RAM now`. When it asks first (section 6), it gives way to the outlined
   buttons `Move anyway` and `Cancel`, 8 px apart, ending where it ended; the question is on the
   status line.
   If the copy that runs automatically comes from another build (7.2), a third line: a warn
   triangle, `The copy that runs automatically is from another build.`, and the link
   `Update it`.
5. 26 px below: heading `Recent runs` (13 px semibold), then the run log, newest first. Rows
   have 6 px padding above and below and a 1 px rule under each; three columns 12 px apart:
   when (130 px, ink-3), kind (110 px: `Scheduled` or `By hand`), what happened (the rest;
   wording in 5.15). As many rows as fit. With no entries: `No runs yet.` in ink-2.

Fields: the number accepts whole numbers, 5 to 1,440 for minutes and 1 to 24 for hours; the
time accepts `H:mm` or `HH:mm` from 00:00 to 23:59. A change is applied on Enter or when the
field loses focus; Escape puts the saved value back. Invalid content is not saved: the field's
border turns bad and the status line explains (5.15). Changing the unit keeps the number and
brings it into the new unit's range.

If the view is too short, the run log shows fewer rows; at the minimum window height parts 1 to
4 fit.

### 5.10 Settings view

Padding: 18 px top, 24 px left and right, 24 px bottom. Content is at most 760 px wide. Rows are
built like the Schedule view's setting rows. Headings are 13 px semibold; a heading after the
first has 30 px of space above it.

Heading `Token leak` (the mechanism is section 8). On the heading's line, 12 px after it and on
its baseline, one line about Microsoft's fix for the leak (wording in 5.15; 12 px ink-3, the
build numbers 12.5 px figures in ink-2), or nothing when section 8 cannot judge the build. It
takes no height, so the two setting groups still fit at the minimum window height (adding it to
the help text would not).

| Name | Help | Control |
|---|---|---|
| `Token-leak workaround` | on: `On. Windows' focus timeout is 0, which stops most token leaks from console programs. Apps can take focus more freely while it is on.` Off: `Off. Windows' focus timeout is {n} ms. On affected Windows 11 builds, console programs then leave a token behind each time they start.` | switch |
| `Keep it on` | `Windows switches the workaround off when you sign in, and other programs can switch it off too. With this on, PoolWatch switches it back on whenever it finds it off.` | switch |

Heading `Window`:

| Name | Help | Control |
|---|---|---|
| `Start with Windows` | `PoolWatch starts in the notification area when you sign in, without opening this window.` | switch |
| `Update every` | `How often readings are taken. Faster updates cost a little more processor time.` | segmented `0.5 s`, `1 s`, `2 s`, `5 s` |
| `Keep on top` | `Keeps this window above the others.` | switch |
| `Appearance` | `Light, dark, or whatever Windows is set to.` | segmented `Follow Windows`, `Light`, `Dark` |

Heading `What the numbers mean`, then a list with round bullets (13 px, ink, each item at most
430 px wide, 6 px between items):

- `Paged pool is kernel memory that Windows may move to the pagefile. Non-paged pool always stays in RAM.`
- `Memory in use is counted as Task Manager counts it. Memory waiting to be written to disk is not in it.`
- `Move out of RAM empties every program's working set, the same action as RAMMap's Empty Working Sets. Programs take back the memory they use, usually within minutes, so it is not a way to free RAM for good. It does not shrink the pool: only a restart frees leaked pool memory.`
- `Tokens leaked per second compares the lowest token count of the last 10 seconds with the lowest a minute earlier, so programs starting and stopping do not count as a leak.`
- `Version 2.1.`

If the view is too short, list items are dropped from the end, then the heading with them. The
two setting groups (six rows since 5.18) fit at the minimum window height.

### 5.11 Status line

The result of the last thing the owner did is written in the bottom padding of the current
view: one line of 12 px text starting 24 px from the left, its baseline 9 px above the view's
bottom edge. In the Monitor view it stays inside the strips pane; a line too long for its room
ends with an ellipsis.

It reads: the time (`14:05`, a 12 px figure in ink-3), 8 px on, then the message in ink-2. A
success message starts with a 12 px tick in good; a refusal or error starts with the bad glyph
and its text is in bad. The line stays until the next message replaces it, and it is the same
line on every view. Messages are listed in 5.15.

### 5.12 Motion

The tracker's rule: nothing moves at rest. PoolWatch's readouts change every second, so they
change in place, like a counter, with no animation. What does move:

| What | When | How |
|---|---|---|
| Tab underline | another view is chosen | slides and resizes to the new tab, 250 ms, ease-out |
| Segment thumb | another segment is chosen | slides and resizes, 200 ms, ease-out |
| Switch thumb | toggled | slides, 160 ms, ease-out; the track colour changes with it |
| Button | pressed | drawn 1 px smaller per side while held |
| Busy ring | a move out of RAM is pending | turns once in 0.7 s, on the button and on the live status |
| Live ping | a move finished | one ring, 1.2 s, once |
| Meter | its share changes by more than 2% of the track at once (a move happened) | the fill glides to the new share over 600 ms, ease-out |

Rules: an animation timer exists only while something is moving, and each frame repaints only
the control that moves. When Windows' "Animation effects" setting is off (3.4), nothing glides:
every change is immediate and the busy ring stands still. Nothing animates while the window is
minimised.

### 5.13 Hover and keyboard

- Moving the pointer over any plot shows a 1 px vertical hairline in ink-3 through all six
  plots at the nearest sample. While it shows, every gutter readout shows that sample's values,
  and a tip (5.6) at the top of the hairline says how long ago it was (`2 min 14 s ago`).
  Leaving the plots restores the live readouts. Hover never redraws the plot cache.
- With keyboard focus on the plots, Left and Right move the hairline one sample, Escape clears
  it.
- Ctrl+1 to Ctrl+4 show the four views. Ctrl+C on the Monitor view copies the readings.
- Tab order: the tabs (one stop), `Show last` (one stop), then the view's controls from top to
  bottom and left to right; in the Monitor view the plots, then the bill pane's controls.

### 5.14 Formatting

- Bytes: three significant digits with binary units, `874 MB`, `2.31 GB`, `11.1 GB`, `61.6 GB`.
- Counts: thousands separators from the current culture.
- Rates: one decimal below 10 (`2.4`), whole numbers from 10.
- Percent: whole numbers.
- Change per minute: signed with a real minus sign, `+120`, `−38`, `0`.
- Clock times: 24-hour `HH:mm`. Days: `today`, `tomorrow`, otherwise day and month, `27 Nov`
  (English month abbreviations). So a moment reads `today 15:05`, `tomorrow 03:00` or
  `27 Nov 22:05`, with a capital first letter where it starts a sentence or stands alone.
- A schedule reads `every hour`, `every 3 hours`, `every 90 minutes` (hours when the minutes
  divide by 60), or `every day at 03:00`.

### 5.15 Words in the window

Top bar, strips, bill pane, table and setting rows: as written in 5.5 to 5.10.

Tooltip on `Move out of RAM` and on `Move out of RAM now`:
`Moves memory that Windows can page out, including the paged pool, out of RAM. This is the same action as RAMMap's "Empty Working Sets". Programs feel slow for up to a minute afterwards. It does not shrink the pool: only a restart frees leaked pool memory.`

Bill pane, last run (`{when}` in lower case):

| Run log entry | Line |
|---|---|
| moved | `Last run {when}: moved {before − after} out of RAM.` |
| moved, but after ≥ before | `Last run {when}: nothing more to move.` |
| skipped, little in RAM | `Last run {when}: skipped, only {in RAM} in RAM.` |
| skipped, full screen | `Last run {when}: skipped, something was full screen.` |
| failed | `Last run {when}: failed (code 0x{code:X8}).` |

Bill pane, schedule: `Runs by itself {schedule}. Next run {when}.` or `Automatic runs are off.`

Schedule view: `Next run` → `Today 15:05`, or `Off` when automatic runs are off. `Last run` →
`{When}. {what happened}` with the sentences below, or `None yet.`

Run log, what happened:

| Entry | Sentence |
|---|---|
| moved | `Moved {before − after} of paged pool out of RAM ({before} → {after}).` |
| moved, but after ≥ before | `Ran, but there was nothing more to move ({before} in RAM).` |
| skipped, little in RAM | `Skipped: only {in RAM} of paged pool was in RAM (limit {limit}).` |
| skipped, full screen | `Skipped: something was full screen.` |
| failed | `Windows refused the request (code 0x{code:X8}).` |

Status line messages:

| When | Message |
|---|---|
| a move by hand asks first (section 6), and the question is not in the bill pane | `Only {paged pool in RAM} of paged pool is in RAM. Moving now mostly pushes programs' memory out, and they take it back within minutes. Move anyway?` (plain, no glyph) |
| a permission prompt is about to appear | `Asking Windows for permission…` |
| the prompt was declined, or the question was answered `Cancel` or left (section 6) | `Cancelled. Nothing was changed.` |
| a move by hand finished | `Moved out of RAM. Paged pool in RAM: {before} → {after}. Memory in use: {before} → {after}. Programs take it back in minutes.` |
| Windows refused the move | `Windows refused the request (code 0x{code:X8}).` |
| the task did not report back in 30 s | `The Windows task did not answer. Try again.` |
| workaround switched | `Workaround turned on.` / `Workaround turned off.` / `Windows did not accept the change.` |
| `Keep it on` switched | `PoolWatch will keep the workaround on.` / `PoolWatch will no longer keep the workaround on.` |
| the workaround switched off by hand while `Keep it on` was on | `Workaround turned off. PoolWatch will no longer keep it on.` |
| copy | `Readings copied.` / `Could not copy: the clipboard is in use by another program.` |
| automatic runs switched on | `Automatic runs are on. Next run {when}.` |
| automatic runs switched off | `Automatic runs are off.` |
| a schedule setting saved while on | `Saved. Next run {when}.` |
| a schedule setting saved while off, or a skip setting saved | `Saved.` |
| setting up failed | `Could not set up automatic runs (code 0x{code:X8}).` |
| another account approved the prompt | `Automatic runs need the Windows account that is signed in to approve the prompt.` |
| the copy was updated | `The copy that runs automatically is up to date.` |
| invalid minutes | `Enter a whole number of minutes from 5 to 1,440.` |
| invalid hours | `Enter a whole number of hours from 1 to 24.` |
| invalid time | `Enter a time such as 03:00.` |
| an unexpected error inside PoolWatch | `Something went wrong. Details are in error.log.` |

The question in the bill pane (5.7, part 6) has the same words as on the status line.

Microsoft's fix for the token leak (section 8; Settings view and the bill pane's token leak
part), with `{x.y}` the build and UBR as numbers (`26200.8655`):

| Windows | Line |
|---|---|
| without the fix | `Microsoft fixed this leak in Windows build {build}.10075 (KB5132057). This PC has {x.y}.` |
| with the fix | `Windows has Microsoft's fix (build {x.y}). The workaround is no longer needed.` |
| a build section 8 cannot judge | nothing |

An unexpected error never shows a dialog, in any mode. The window appends it to
`%LOCALAPPDATA%\PoolWatch\error.log` (`error.test.log` in test mode), says so on the status line
and carries on if it can; a helper mode logs it and exits with a non-zero code.

### 5.16 DPI

Track the window's DPI yourself: `GetDpiForWindow` after the handle is created and on
`WM_DPICHANGED` (apply the suggested rectangle from lParam). Set `AutoScaleMode.None` and compute
every position and font from the scale factor. Do not rely on app.config switches.

### 5.17 Accessibility and test hooks

- Every control sets its accessible name (its caption), role (tab, radio button for a segment,
  check box for a switch, push button, link, text) and state (selected, checked, unavailable),
  so a screen reader can use the window.
- Tabs, segments and switches answer the window message `BM_GETCHECK` (0x00F0) with 1 when
  chosen or on, else 0. Clicks arrive as mouse-down and mouse-up; `BM_CLICK` is not required.
- The Monitor view's plot area is a child window with the window text `Graphs`.
- **Describe.** The top-level window answers the registered window message
  `PoolWatch.Describe` (`RegisterWindowMessage`) by writing a text file and returning 1. The
  file is `%TEMP%\PoolWatch.describe.txt` (`%TEMP%\PoolWatch.Test.describe.txt` in test mode,
  7.7), UTF-8, one `key=value` per line:

  ```
  poolwatch_describe=1
  view=monitor                      (monitor, tags, schedule, settings)
  client=1475x1075
  scale=1.25
  theme=dark
  bill_visible=True
  live=Live, every 1 s
  samples=412                        (samples taken since the start; it grows while PoolWatch samples)
  blocked_activations=0              (how often the --background guard had to stop an activation)
  activation=none                    (how a --background window was first activated: none, click,
                                      second_launch or other; not_gated for a normal start)
  blocked_before_activation=0        (blocked activations more than 500 ms before that moment)
  status=14:05 Saved. Next run today 15:05.     (empty when there is none)
  text=...                          (one line per string the current view paints, in painting order)
  control=caption|kind|visible|enabled|state    (one per control in the window; kind = tab, segment,
                                                 switch, button, link, field; state = 1 or 0, or
                                                 the text of a field)
  ```

  The `text=` lines must be the strings the view really paints (record them from the paint
  path), not a second copy of the wording. They include what is drawn over and inside the
  graphs: the hover tip (`2 min 14 s ago`) while it shows, and the word `moved` of each marker
  in view.

### 5.18 Notification area and starting with Windows

Added on 2026-11-28, after the first 2.0 build. The model is PoolWatch's sibling app, Orphan
Sweeper: it starts hidden at sign-in, lives as an icon in the notification area, and its window
only hides when closed.

**The icon.** While PoolWatch runs (window shown or hidden) it has one icon in the notification
area: the app icon, with a small filled dot in the lower right corner when tokens are leaking
(warn colour for "Slow leak", bad colour for "Leaking", no dot otherwise or while the status is
not known yet). The dot follows the same status as the mark in the Monitor view (5.7).

- Tooltip (Windows allows 63 characters): `PoolWatch: pool 17.2 GB, 2.66 GB of paged pool in RAM`.
  In test mode it starts with `PoolWatch test:` instead. While `Keep it on` is on and the
  workaround is off (section 8) the text ends with `, workaround off` and the pool part is
  shortened to fit: `PoolWatch: pool 17.2 GB, 2.66 GB paged in RAM, workaround off`, in test
  mode `PoolWatch test: pool 17.2 GB, 2.66 GB in RAM, workaround off`, and before the first
  reading `PoolWatch: workaround off`. In that state the icon also carries the warn dot; a
  "Leaking" dot wins.
- A left click, or a double click, opens the window: shows it if hidden, restores it if
  minimised, and brings it to the front.
- A right click opens a menu: `Open`, `Move out of RAM`, a separator, `Exit`.
  `Move out of RAM` does what the button does (section 6) and is greyed while a move is pending.
  When the button would ask first, the menu item cannot ask from the menu (a notification has
  no buttons), so it opens the window as `Open` does, shows the Monitor view and asks there, in
  the bill pane or the paged pool gutter; nothing moves until `Move anyway`. Otherwise it moves
  at once, as before, and the window stays as it was.
  `Exit` ends PoolWatch.
- The tooltip is rewritten at most every 5 s and only when its text changed; the icon only when
  the dot changes. Icons PoolWatch creates for the dot are released again.

**Closing the window hides it.** The close button, Alt+F4 and the system menu's Close hide the
window; PoolWatch keeps running and sampling, so the two hours of history are complete when
the window is opened again. While hidden nothing is laid out or painted. The first time the
window is hidden this way, a notification from the icon says:
`PoolWatch is still running. Open it from this icon; right-click it to exit.` (once only,
remembered in `TrayHintShown`).

PoolWatch really ends on: `Exit` in the icon's menu, `--quit`, Windows shutting down or the
owner signing out, and a close request that arrives while the window is already hidden. When
Windows only asks whether the session may end (`WM_QUERYENDSESSION`) nothing is stopped yet:
another program or the owner may still cancel, and PoolWatch then carries on as if nothing had
happened. Sampling, the icon and the signals of `--quit` and a second launch stop when the
session really ends.

**While the window is hidden,** what would have gone to the status line goes out as a
notification from the icon instead, for these only: the result of a move started from the menu
(`Moved out of RAM. Paged pool in RAM: 5.17 GB → 1.96 GB. Programs take it back in minutes.`, `Cancelled. Nothing was changed.`,
`Windows refused the request (code 0x…).`, `The Windows task did not answer. Try again.`) and
`Something went wrong. Details are in error.log.`
(at most once in 10 minutes). Scheduled runs never notify.

**Starting with Windows.** A new row at the top of the Settings view's `Window` group:

| Name | Help | Control |
|---|---|---|
| `Start with Windows` | `PoolWatch starts in the notification area when you sign in, without opening this window.` | switch |

- On: the Run value of section 8 holds `"{full exe path}" --tray`.
- The first time this build runs in normal mode (the setting `StartWithWindows` does not exist
  yet), it is switched on, as Orphan Sweeper does on its first run: the owner asked for it.
- At every normal start, if it is on, the Run value is rewritten so it points at the exe that is
  running (the exe may have been moved).
- `--tray` starts PoolWatch with its icon and no window. If PoolWatch is already running,
  `--tray` does nothing. A `--tray` start has no separate sign-in duty: with `Keep it on`
  (section 8) PoolWatch puts the workaround back from its first tick, and keeps doing so.
- Test mode never touches the Run value: the `Start with Windows` switch is disabled there.
  `--test-mode --tray` works and shows an icon with the test tooltip.

**For the tests.** A second launch with `--background` (when a window is already running) asks
it to show its window without activating it, behind other windows, and exits 0: the tests use it
to bring a hidden window back without disturbing the owner. Describe (5.17) gains:

```
window=shown                       (shown, hidden or minimised)
tray=1                             (1 when the icon is in the notification area)
tray_text=PoolWatch test: pool 17.2 GB, 2.66 GB of paged pool in RAM
tray_dot=none                      (none, warn or bad)
tray_notice=                       (the text of the last notification sent from the icon, if any)
```

Describe must keep working while the window is hidden (the `text=` lines are then those of the
view that would show). The `--background` rule of section 9 covers the icon too: creating it,
its menu and its notifications never activate the window or move the focus.

## 6. Move out of RAM

The action is `NtSetSystemInformation(80, command 2)`: empty every working set. It needs an
elevated process with `SeProfileSingleProcessPrivilege`.

Two buttons start it: `Move out of RAM` (Monitor) and `Move out of RAM now` (Schedule). Both are
disabled and busy while a move is pending.

**Asking first** (added in 2.1). Emptying the working sets frees RAM only for a while: programs
take back the memory they use, usually within minutes, and the paged pool is the part that
stays out. So when little paged pool is in RAM, a move gains little and costs a slow minute,
and the button asks before it moves:

- It asks when paged pool in RAM is below the limit: `AutoSkipBelowMB` (10), or 1024 MB when
  that is 0 (`Never skip`). When paged pool in RAM cannot be read, it does not ask.
- Asking: the pressed button gives way to `Move anyway` (in the pressed button's style and
  place) and the outlined `Cancel` 8 px to its right, and the question appears (wording in
  5.15): in the bill pane under the buttons (5.7, part 6), otherwise on the status line. If the
  pressed button had the keyboard focus, `Cancel` gets it. Nothing modal: the rest of the window
  keeps working.
- `Move anyway` moves (step 1 on). It ignores clicks in the first 0.5 s after the question
  appears, so a double click on the move button cannot answer it.
- `Cancel` ends the question with `Cancelled. Nothing was changed.` on the status line. Showing
  another view, hiding the window, or a resize that moves the button between the gutter and the
  bill pane does the same.
- The amount in the question is the one read when the button was pressed.
- The notification-area menu's `Move out of RAM` asks in the window (5.18). Scheduled runs never
  ask: they have their own skip rule (7.5).

1. Press (or `Move anyway`): remember "paged pool in RAM" and "memory in use".
2. Choose the path:
   - **Without a prompt**, when the scheduled task is installed and current (7.4):
     ask Task Scheduler to run it with the request `trim`. Live status `Moving memory out of RAM…`.
   - **With a prompt**, otherwise: status line `Asking Windows for permission…`, live status
     `Waiting for permission…`; start `PoolWatch.exe --trim` elevated (`runas`), window hidden.
     Declined (Win32 error 1223): `Cancelled. Nothing was changed.`
   If Task Scheduler refuses the request, fall back to the prompt path.
3. Wait without blocking the UI thread, checking on each sample tick:
   - prompt path: the helper process has exited; its exit code is the result;
   - task path: an entry of kind `hand` appears in the run log (7.5) above the entry that was
     the newest at the press; its status is the result. It need not be the newest: a scheduled
     run may be logged right after it. After 30 s without one:
     `The Windows task did not answer. Try again.`
4. Success (status 0): add the marker at that time; play the live ping; five samples later set
   the status line to `Moved out of RAM. Paged pool in RAM: {before} → {after}. Memory in use:
   {before} → {after}. Programs take it back in minutes.` using the window's own readings
   from step 1 and from now. The last sentence is there because the owner read the drop in
   memory in use as RAM freed for good (2026-12-03). It is short so that the whole message fits
   the status line at the default window size at every scale (673 px with the widest amounts
   of the 707 px there at 100%; "Programs take back the memory they use, usually within
   minutes." made it 842 px and was cut off, and "… within minutes." was 4 px too long at 200%).
   Between 1080 px and about 1165 px of width, with the bill pane showing, the message still
   ends with an ellipsis.
5. Anything else: `Windows refused the request (code 0x{code:X8}).`

`--trim` helper: enable `SeProfileSingleProcessPrivilege` (OpenProcessToken,
LookupPrivilegeValue, AdjustTokenPrivileges; check GetLastError is 0 afterwards), read "paged
pool in RAM" and "memory in use", call `NtSetSystemInformation(80, ref command, 4)` with command
2, read the two values again after 1 s, append a run log entry of kind `hand` (7.5). Exit code:
the NTSTATUS (0 on success); 740 if the process is not elevated (no entry then).

## 7. Automatic runs

The owner asked for memory to be moved out of RAM every hour, or on a schedule they set, without
being asked each time, and for PoolWatch to do it by itself.

### 7.1 Parts

- **The task.** A Windows scheduled task named `PoolWatch move out of RAM` in the root folder,
  running as the owner with highest privileges, only while the owner is signed in. Windows starts it on
  the schedule, whether or not the PoolWatch window is open, and PoolWatch can ask for an extra
  run at any time without a prompt (3.5: a user with read access may run a task).
- **The protected copy.** The task does not run the exe in the owner's folder: anything running
  under the owner's account could replace that file and would then be started with administrator
  rights. The task runs a copy at `%ProgramFiles%\PoolWatch\PoolWatch.exe`, which only an
  administrator can change.
- **Settings and the run log** in the registry (section 10), read by the helper each time it
  runs. Only timing and thresholds come from there; what the task does is fixed.
- One permission prompt, ever: when the task is first set up (or the protected copy is brought
  up to date after a new build). After that, switching automatic runs on and off, changing the
  schedule, and moving memory out by hand need no prompt.
- PoolWatch never deletes the task or the copy. "Off" leaves the task in place with no triggers.

### 7.2 Setting up: `--task-install {sid}`

Started by the window through `runas` (one prompt) when `Run automatically` is switched on and
the task is not installed, and by the link `Update it`.

1. Not elevated: exit 740.
2. The current user's SID differs from `{sid}` (another account approved the prompt, so its
   registry and session are not the owner's): exit 2, change nothing.
3. Create `%ProgramFiles%\PoolWatch` if needed and copy the running exe to `PoolWatch.exe`
   there, over any earlier copy. If the file is in use (a run is in progress), retry for up to
   3 s. If the running exe is already that file, skip the copy. Failure: exit 3.
4. Build the task XML (7.3) from the settings and register it with
   `RegisterTask(name, xml, 6, null, null, 3, null)`. Failure: exit 4.
5. Exit 0.

The protected copy is "current" when it has the same length and SHA-256 as the exe the window
runs from. When it is not, the Schedule view says so and offers `Update it`, and the window uses
the prompt path for moves by hand; scheduled runs carry on with the older copy.

### 7.3 The task

```xml
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Author>PoolWatch</Author>
    <Description>Moves memory out of RAM on the schedule set in PoolWatch. PoolWatch changes this task itself: switch it off in PoolWatch, on the Schedule tab.</Description>
  </RegistrationInfo>
  {triggers}
  <Principals>
    <Principal id="Author">
      <UserId>{the owner's SID}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>Queue</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>{true for a daily schedule, else false}</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT5M</ExecutionTimeLimit>
    <Priority>6</Priority>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>"{path of the protected copy}"</Command>
      <Arguments>--task $(Arg0)</Arguments>
    </Exec>
  </Actions>
</Task>
```

`{triggers}`:

- automatic runs off: `<Triggers />`
- every N minutes: a `TimeTrigger` whose start boundary is N minutes after the moment of
  registration (whole minute, local time), with `<Repetition><Interval>PT{N}M</Interval>
  <StopAtDurationEnd>false</StopAtDurationEnd></Repetition>`. So the first run is N minutes
  after switching on or changing the schedule.
- daily at HH:mm: a `CalendarTrigger` whose start boundary is today at HH:mm, with
  `<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>`.

Escape text put into the XML. All of this XML passes Task Scheduler's validate-only check (3.5).

### 7.4 What the window does

It reads the task through Task Scheduler, never on the UI thread (a worker thread, results
handed back to the UI thread):

| Name | Meaning |
|---|---|
| installed | the task exists, its action's path is the protected copy's path (ignoring case and quotes), and its run level is highest |
| current | installed, and the protected copy is current (7.2) |
| active | installed, enabled, with at least one trigger |
| next run | `NextRunTime` when it is after 1900 |

Read it at start, when the Schedule view is shown, after every request below (each tick for up
to 10 s, until the expected state shows), and again once the known next run has passed.

After a schedule change the expected state is a next run that fits the settings as they are now:
`Daily at` → that time of day, within the next day; `Every` N minutes → between N minutes after
the minute the change was saved in and N minutes from now. "Different from the next run before the
change" is not enough: `Daily at` followed quickly by a new time gives two requests, and a read
between them shows the first one's next run, which would then stay on screen.

`Run automatically` shows on when `AutoOn` = 1 and the task is active.

| The owner | The window |
|---|---|
| switches `Run automatically` on | write `AutoOn` = 1. Installed and current: request `sync`. Otherwise: status line `Asking Windows for permission…`, start `--task-install {sid}` elevated. Then wait for active. Success: `Automatic runs are on. Next run {when}.` Declined: `AutoOn` = 0, switch back off, `Cancelled. Nothing was changed.` Exit 2: the message for another account. Other failures: `AutoOn` = 0, `Could not set up automatic runs (code 0x{code:X8}).` |
| switches it off | write `AutoOn` = 0; request `sync` (the helper re-registers the task with no triggers). `Automatic runs are off.` |
| changes `How often` | write the settings; if on, request `sync`; `Saved. Next run {when}.` (or `Saved.` when off) |
| changes a skip setting | write the setting; `Saved.` The helper reads it at its next run. |
| clicks `Update it` | start `--task-install {sid}` elevated; success: `The copy that runs automatically is up to date.` |

A "request" is `task.Run("sync")` or `task.Run("trim")` on the task. If a request fails
(the task is missing, disabled or unreadable), treat the task as not installed.

While the window is open it looks at the newest run log entry on every fifth sample tick (on
every tick while a move by hand is pending). A new
entry refreshes the bill pane and the Schedule view; a new successful `moved` entry of kind `auto`
also adds the marker on the paged pool strip and plays the live ping (a move by hand is marked
by section 6, step 4, so it must not be marked a second time here).

### 7.5 What the helper does: `--task [request]`

Started by Task Scheduler from the protected copy. The request is the text after `--task`.

| Request | Meaning |
|---|---|
| missing, empty, or the literal text `$(Arg0)` | a scheduled run (3.5: that literal is what a trigger passes) |
| `trim` | the owner pressed a button: move now, whatever the skip settings say |
| `sync` | re-register the task from the settings |
| anything else | exit 1, do nothing |

All helper work is serialised by the named mutex `Local\PoolWatch.Helper` (wait up to 60 s).

**sync:** build the XML (7.3) from the settings, keeping the action path the task already has,
and register it. With `AutoOn` ≠ 1 the task ends up with no triggers.

**A scheduled run:**

1. `AutoOn` ≠ 1: do a sync (which removes the triggers) and exit.
2. Read "paged pool in RAM". If `AutoSkipBelowMB` > 0 and it is below that many MB: log
   `low`, exit.
3. If `AutoSkipFullScreen` = 1 and something is full screen (3.4): log `fullscreen`, exit.
4. Move memory out as the `--trim` helper does (section 6), and log `moved` or `failed`, with
   kind `auto`.

**trim:** step 4 only, with kind `hand`.

Not elevated (someone ran it by hand): exit 740 without logging.

**Run log.** Registry value `RunLog` (multi-string), newest entry first, at most 20 entries.
Only helpers write it, under the mutex. One entry:

```
{UTC time, yyyy-MM-ddTHH:mm:ssZ}|{kind: auto or hand}|{result: moved, low, fullscreen, failed}|{paged pool in RAM before, bytes}|{after, bytes}|{memory in use before, bytes}|{after, bytes}|{NTSTATUS, 8 hex digits}|{the skip limit in MB at that time}
```

For `low` and `fullscreen` the "after" values repeat the "before" values and the status is
00000000.

**Diagnostics.** Each helper run (`--trim`, `--task`, `--task-install`) appends one line to
`%LOCALAPPDATA%\PoolWatch\helper.log`: local time, the mode and request, what it did, and any
error code. When the file passes 64 KB the helper rewrites it with the newer half. This file is
for finding faults; the window never reads it.

The request is logged by what it means, not as it arrived (changed in 2.1: lines for scheduled
runs read `--task $(Arg0): scheduled: …`, which looked like a fault although that literal is the
expected one, 3.5):

| Request | Logged as |
|---|---|
| the literal `$(Arg0)` | `--task scheduled` |
| missing | `--task scheduled (no request)` |
| empty | `--task scheduled (empty request)` |
| `trim`, `sync` | `--task trim`, `--task sync` |
| anything else | `--task ` and the request itself, cleaned and shortened |

The task's XML (7.3) keeps `--task $(Arg0)`: Task Scheduler must substitute the request of
`task.Run("trim")` there.

### 7.6 Safety notes

- The elevated helper takes nothing from the registry except numbers and switches, and checks
  their ranges (minutes 5 to 1,440; time 00:00 to 23:59; limit 0 to 65,536 MB). A missing or
  malformed value means its default.
- The helper never starts another program and never writes outside the registry values and the
  log files named here (`helper.log`, and `error.log` after an unexpected error).
- Those logs lie in a folder any program of the owner's can change, so a link there could send an
  elevated write somewhere else. After opening a log, and before writing to it, PoolWatch asks
  Windows where the open file really is (`GetFinalPathNameByHandle`) and writes nothing unless
  that is still a file of that name in a folder named `PoolWatch`. (Opening may leave an empty
  file behind the link; no text goes there.)
- The window never changes the task directly: it could not (the task is highest-privilege), and
  it does not try.

### 7.7 Test mode

So that all of section 7 except the administrator rights can be exercised without a prompt,
every mode accepts `--test-mode` as its **first** argument. In test mode:

- settings and the run log live in `HKCU\Software\PoolWatch\Test`;
- the task is `PoolWatch test`; its action is this exe itself (no protected copy) with the
  arguments `--test-mode --task $(Arg0)`; its run level is the ordinary one
  (`<RunLevel>LeastPrivilege</RunLevel>`); "installed" does not require highest privileges and
  "current" is always true;
- `--task-install` registers the task in-process, with no elevation, and the window does the
  same without `runas`, so no prompt appears;
- moving memory out is simulated everywhere (button, `--trim`, `--task`): no system call; the
  helper waits 300 ms and reports status 0 with "after" values equal to half the "before"
  values. Elevation is not required;
- the test registry value `FakeFullScreen` decides what the helper believes: 1 means something
  is full screen, 0 means nothing is (whatever is really on the screen), and only when the
  value is missing does the real state count. So a test never depends on what the owner is
  watching;
- **the window stays off the screen**: it opens to the right of every display and any move is
  sent back there, also after the displays change; it has no taskbar button
  (`WS_EX_TOOLWINDOW` without `WS_EX_APPWINDOW`), is never activated (`WS_EX_NOACTIVATE`, the focus
  gate of `--background` stays closed, and a second launch or `Open` shows it without bringing
  it forward), and the icon keeps the text of a notification without showing one. A test
  therefore never comes over what the owner is doing (his rule of 2026-12-22). `--on-screen`,
  straight after `--test-mode`, gives an ordinary window instead, for the few checks that need
  one (in front, `Keep on top`, another monitor); the tests use it only with `-Force`;
- the window may be made larger than the desktop (answer `WM_GETMINMAXINFO` with a maximum
  track size of 16000 x 16000), so the tests can use every size on a small display;
- the helper log is `helper.test.log`; the describe file is `PoolWatch.Test.describe.txt`;
- the window's title is `PoolWatch (test mode)`, and it uses its own instance names
  (`Local\PoolWatch.Test.Window`, `.Show`, `.Quit`), so it can run beside the real window;
- the switch `Start with Windows` is disabled; `Keep it on` works from the test settings key and
  never touches the Run value (section 8).

Test mode registers its task, `PoolWatch test`, the first time it needs it and re-registers it
after that; finding a task of that name already there is expected. Test mode must leave it with
no triggers when automatic runs are switched off.

## 8. Token-leak workaround

The setting is the live `ForegroundLockTimeout` of the logon session. Value 0 = workaround on.
Nothing here writes Windows' own registry value.

**Microsoft's fix** (added in 2.1). Microsoft fixed the leak itself in KB5132057, which brings
builds 26100, 26200 and 26300 to UBR 10075. From the build and UBR of 3.4:

| Build | UBR | Judged |
|---|---|---|
| 26100, 26200 or 26300 | 10075 or higher | fixed |
| 26100, 26200 or 26300 | below 10075 | not fixed; the line names KB5132057 |
| above 26300 | any | fixed |
| anything else, or the values cannot be read | | not judged: no line |

The line (5.15) shows in the Settings view and in the bill pane's token leak part. It only
informs: the workaround and `Keep it on` work as before either way.

What switches it off, measured on the reference PC:

- Signing in: after the restart of 2026-11-28 23:51 the live value was 2147483647 again.
- Other programs, for a moment: on 2026-11-29 a watcher saw 0 → 2147483647 → 0 within 0.3 s
  (some program sets its own value and puts the old one back). If such a program read the old
  value before PoolWatch set 0 and restores it afterwards, the workaround ends up off.
- In the build of 2026-11-28 the sign-in duty (apply at the start, re-check at 30 s and 90 s)
  did not hold: PoolWatch started in the notification area at 23:53:05 with the sign-in switch
  on, and at 00:06 the value was 2147483647. Why is not known (refused each time, or switched
  off again after the last check); the log below exists to find out next time.

So PoolWatch does not apply the workaround at a few fixed moments any more: **while it runs, it
keeps it on.**

- Read the live value on every sample tick; the switch `Token-leak workaround` and its help
  text show it.
- Switching on: if the live value is not 0, save it as `PreviousTimeout`; set 0.
- Switching off: set `PreviousTimeout` if saved and not 0, otherwise 200000.
- Setting it, in this order, stopping at the first step that changes the value:
  1. **direct**: `SystemParametersInfoW(0x2001, 0, (IntPtr)value, 0)` in the calling process.
     Windows accepts it from the foreground process and from a process that has only just
     started; it refuses it from a long-running background process (PoolWatch in the tray).
  2. **child**: start `PoolWatch.exe --flt-child {value}` as a plain process (`CreateProcess`,
     no debug flag, no window) and wait for it; the fresh process makes the direct call.
     Measured 2026-11-29 with a full-screen game in front and the owner playing: accepted 12
     times out of 12, also when the starter was a GUI program that had been running for a while
     with a hidden window.
  3. **debugged-child**: the same child started with `DEBUG_ONLY_THIS_PROCESS` and a
     `WaitForDebugEvent` / `ContinueDebugEvent` loop, on a worker thread created for it, 30 s
     limit. This was
     the only fallback until 2026-11-29. It was accepted with a browser in front and refused
     every time with the game in front, so it is the last resort now.
  Read the value immediately before and immediately after each step. A step is credited only
  if the value was not the wanted one before it and is the wanted one after it; if somebody
  else has already set it, stop and treat it as any other change PoolWatch did not make. (The
  first log of the keeper credited two changes to the debugged child that a test had made in
  the same second.)
- Status line after a change by the owner: `Workaround turned on.` / `Workaround turned off.` /
  `Windows did not accept the change.` If Windows did not accept it, the switch goes back.

**Keep it on.** The second switch (called `Turn it on at every sign-in` until 2026-11-29; its
setting is still `ApplyAtSignIn`) is now:

| Name | Help | Control |
|---|---|---|
| `Keep it on` | `Windows switches the workaround off when you sign in, and other programs can switch it off too. With this on, PoolWatch switches it back on whenever it finds it off.` | switch |

- While PoolWatch runs (window shown, hidden or minimised) and `Keep it on` is on: whenever a
  tick finds the live value not 0, PoolWatch sets it to 0 as above (direct, child, debugged
  child), on a worker thread, one attempt at a time. This starts with the first tick,
  so a `--tray` start at sign-in needs no separate sign-in duty.
- If six attempts in a row do not hold (the value is not 0 at the tick after the attempt),
  Windows is refusing the change for now: PoolWatch goes on waiting. While waiting it still
  tries the direct call on every tick (one system call, nothing else) and makes a full
  attempt 10 s after the sixth failure, then 20 s later, then 40 s later, then every 60 s.
  Waiting ends as soon as the value is 0, whoever set it. Seen on 2026-11-29 00:40: with
  a full-screen game coming to the front, six attempts one second apart were all refused, and five
  seconds later the same request from a fresh process was accepted. A refusal lasts seconds,
  so a fixed minute's wait (the first version of this rule) was too slow, and the old fixed
  sign-in moments could all fall inside one.
- **At the start.** A plain start, `--background` and `--tray` make the direct call before
  anything else (before the window or the icon exists) when `Keep it on` is on, the live value
  is not 0 and no other PoolWatch is running. A process that has only just started may make the
  call when whoever started it could; once it has settled in the background it may not, and
  neither may its children. The log line is `set by PoolWatch (direct, at start)`, `found on`
  or `not accepted (at start)`. At a real sign-in the lock screen is usually still in front and
  the call is refused; the keeper then carries on as above. Logged on 2026-11-30: refused at
  17:32:29 with LockApp.exe in front, set by the direct call 27 s later; and after a restart
  with nothing in front yet, set at the start.
- **A click helps.** The owner's click on the icon, its menu or a notification lets this process
  make the call for a moment: with `Keep it on` on and the workaround off, PoolWatch makes the
  direct call at once.
- **Telling the owner.** While `Keep it on` is on and the workaround is off, the icon carries the
  warn dot and its tooltip ends with `, workaround off` (5.18). If the workaround is still off
  30 s after the waiting began, one notification per stretch of waiting says:
  `The token-leak workaround is off, and Windows will not let PoolWatch switch it on from the
  background. Open PoolWatch and it will switch it on.`
- Refused full attempts are logged sparingly: the first six of a stretch, then at most one every
  10 minutes, so a long game does not fill the log.
- How well this works depends on how PoolWatch was started. Measured 2026-11-30 on a PoolWatch
  that Windows had started at sign-in two hours earlier: in five stretches of 20 to 80 s in
  which the value had been switched off from outside, with a browser or another program in
  front, every attempt (direct, child and debugged child) was refused. The child had been
  accepted 12 times out of 12 the day before, from a PoolWatch started by a console program.
  So keeping it on is best effort, and the dot, the tooltip and the notification matter.
- Switching `Keep it on` on also switches the workaround on now. Switching the workaround off
  by hand also switches `Keep it on` off (otherwise PoolWatch would switch it straight back
  on); the status line then reads `Workaround turned off. PoolWatch will no longer keep it on.`
- The log: `%LOCALAPPDATA%\PoolWatch\workaround.log` (`workaround.test.log` in test mode), one
  line per event, kept under 64 KB like the helper log:
  `{local time} {what}; live {before} -> {after}; foreground: {process name of the foreground window}`
  where `{what}` is `found off`, `found on` (somebody else switched it back), `set by PoolWatch
  (direct)`, `set by PoolWatch (direct, at start)`, `set by PoolWatch (child)`, `set by PoolWatch
  (debugged child)`, `not accepted`, `not accepted (at start)`, `waiting`, `switched on by hand`,
  `switched off by hand`. "Found" lines are written for every change
  PoolWatch did not make itself, also while `Keep it on` is off. The foreground process name is
  there to show which program was in front when the value changed.
- The Run value (one value, `PoolWatch`, under the current user's Run key) holds
  `"{full exe path}" --tray` when `Start with Windows` (5.18) is on; otherwise
  `"{full exe path}" --logon` when `Keep it on` is on; otherwise it does not exist. Whenever
  either switch changes, the value is rewritten or removed to match. On start, `Keep it on`
  shows on when `ApplyAtSignIn` is 1.
- `--logon` (only used when `Start with Windows` is off): if `ApplyAtSignIn` is 1, apply 0
  through the debugged child at the start and again after 30 s, 90 s, 3 minutes and 5 minutes
  if the value is not 0 then; at each of these moments try up to 5 times, 2 s apart. Then exit.
  Never shows a window. It writes the same log lines.
- Test mode: `Keep it on` is driven by the test settings key (`ApplyAtSignIn` there) and works
  like the real one, except that it never touches the Run value. The live value itself is one
  per sign-in session, so a test-mode PoolWatch and the real one both act on it.
- Describe (5.17) gains `flt_live=`, `flt_keep=` (1 or 0), `flt_waiting=` (1 while Windows is
  refusing the change and PoolWatch is waiting) and `flt_set_by_us=` (how many times this
  PoolWatch has set the value since it started).

## 9. Command line

`--test-mode`, when present, is the first argument (7.7) and may precede any row below; after it
may come `--on-screen` (7.7), which only a window start uses.

| Arguments | Behaviour | Exit code |
|---|---|---|
| none | the window | 0 |
| `--background` | the window, shown without taking the focus and placed behind every other window (`SW_SHOWNOACTIVATE`, then `SetWindowPos` to `HWND_BOTTOM` with `SWP_NOACTIVATE`); used by the tests so the owner is not interrupted. Until the owner activates the window (or a second plain launch brings it forward, as usual; a second launch with `--background` asks the running PoolWatch to show its window without activating it, 5.18), nothing in the process may activate it or move the focus: on this PC the token-leak workaround switches Windows' focus protection off, so every activation attempt succeeds. Learned the hard way: `Form.MinimumSize` ends in a `SetWindowPos` without `SWP_NOACTIVATE`, so the minimum size is enforced through `WM_GETMINMAXINFO` instead. | 0 |
| `--tray` | PoolWatch with its notification-area icon and no window (5.18); nothing if it is already running | 0 |
| `--quit` | ask the running PoolWatch to end, also when its window is hidden | 0 |
| `--trim` | section 6 helper | NTSTATUS, or 740 |
| `--task-install {sid}` | 7.2 | 0, 740, 2, 3 or 4 |
| `--task [request]` | 7.5 | 0; 1 unknown request; 740; 4 registration failed; else NTSTATUS |
| `--auto-status [file]` | no window: write the task's state and the schedule settings as `key=value` lines (below) | 0 |
| `--auto-request trim` / `sync` | no window: ask Task Scheduler to run the task with that request, as the window would | 0 accepted, 1 refused |
| `--workaround on` / `off` / `status` `[file]` | change or read the live value without a window; write one line `live={n} requested={n} applied={True/False} method={none/direct/child/debugged-child}` to `file` if given | 0 if the live value ends as requested (always 0 for status), else 1 |
| `--flt-child {value} [file]` | internal: make the direct call, write the same line | 0 changed, 1 refused, 4 already set, 3 unexpected error |
| `--logon` | section 8 | 0 |
| `--dump {file}` | no window: take two samples 1 s apart, write the second as text (below) | 0 |
| `--selftest {file}` | no window: run internal checks, write `PASS name` / `FAIL name: detail` lines | 0 if all pass, else 1 |
| `--shot {png}` `[--view monitor\|tags\|schedule\|settings] [--theme dark\|light] [--scale 1.25] [--size 1180x860] [--seconds 3] [--demo] [--auto-off] [--hover 0.4] [--sort growth] [--describe {file}]` | render the window's client area to a PNG without showing it on screen or taking focus | 0 |

`--shot` details: `--size` is the client size at 100%, multiplied by `--scale`, and is raised to
the minimum. `--demo` uses fixed synthetic data and a fixed clock (2026-11-28 14:30), so the
picture is the same on every run: a history covering the whole span with one trim marker, a
tag table, the workaround on, and automatic runs on (`every hour`, next run 15:05, a run log
with one entry of each kind); with `--auto-off`, automatic runs off and an empty run log. With
`--demo`, `--shot` touches neither the registry nor Task Scheduler. `--hover` puts the hairline
at that fraction of the plot width. `--describe` also writes the describe file (5.17) for the
rendered view to the given path.

`--auto-status` output:

```
poolwatch_auto=1
test_mode=False
task_name=PoolWatch move out of RAM
exists=True
installed=True
current=True
active=True
enabled=True
triggers=1
run_level=1
action_path=C:\Program Files\PoolWatch\PoolWatch.exe
next_run=2026-11-28T15:05:00          (local; empty when there is none)
auto_on=1
mode=every                            (every or daily)
every_minutes=60
daily_at=03:00
skip_below_mb=4096
skip_full_screen=1
log_count=3
log=2026-11-28T08:35:07Z|auto|moved|...   (one line per entry, newest first)
```

`--dump` format, one `key=value` per line, numbers invariant culture (unchanged):

```
poolwatch_dump=1
page_size=4096
phys_total_bytes=
avail_bytes=
in_use_bytes=
standby_bytes=
modified_bytes=
free_bytes=
commit_bytes=
commit_limit_bytes=
paged_pool_bytes=
paged_pool_resident_bytes=
nonpaged_pool_bytes=
cpu_total_pct=
cpu_kernel_pct=
process_starts_per_sec=
tokens_held=
tokens_leaked_per_sec=
flt_live_ms=
resident_available=True
file_cache_bytes=                      (2.1)
programs_private_bytes=                (2.1: the sum of every process's private working set, 3.6)
programs_status=0x00000000             (2.1: the class 5 NTSTATUS)
windows_build=26200.8655               (2.1: build.UBR; empty when not readable)
windows_fix=no                         (2.1: yes, no, or unknown, as section 8 judges it)
tag_count=
tag=Toke|P|{allocs}|{frees}|{outstanding}|{bytes}
tag=File|N|...
```

One `tag=` line for every tag and pool with non-zero bytes or allocations. The 4 tag characters
are written as they are, including a trailing space; a byte that is not printable ASCII is
written as `?`. `tag_count` is the kernel's entry count; `free_bytes` is zero plus free pages;
`in_use_bytes` and `modified_bytes` follow section 4 (since 2.1 the first leaves the second
out).

## 10. Settings

`HKCU\Software\PoolWatch` (`HKCU\Software\PoolWatch\Test` in test mode):

| Value | Meaning | Default |
|---|---|---|
| `IntervalMs` | update speed | 1000 |
| `SpanSeconds` | `Show last` | 300 |
| `KeepOnTop` | 0 or 1 | 0 |
| `Sort` | `size` or `growth` | `size` |
| `Window` | "x,y,w,h" in pixels, restored only if on a visible monitor | none |
| `LayoutVersion` | 2 once this build has placed the window (5.4) | none |
| `View` | `monitor`, `tags`, `schedule`, `settings` | `monitor` |
| `Theme` | `system`, `light`, `dark` | `system` |
| `StartWithWindows` | 0 or 1; created as 1 the first time this build runs (5.18) | 1 |
| `TrayHintShown` | 1 once the "still running" notification has been shown | 0 |
| `ApplyAtSignIn` | 0 or 1 | 0 |
| `PreviousTimeout` | the focus timeout to put back | none |
| `AutoOn` | 0 or 1: automatic runs wanted | 0 |
| `AutoMode` | `every` or `daily` | `every` |
| `AutoEveryMinutes` | 5 to 1440 | 60 |
| `AutoEveryUnit` | `m` or `h`: how the field shows it | `h` |
| `AutoDailyAt` | `HH:mm` | `03:00` |
| `AutoSkipBelowMB` | 0 (never skip), 2048, 4096 or 8192; also the limit below which a move by hand asks first (section 6; 1024 MB when 0) | 4096 |
| `AutoSkipFullScreen` | 0 or 1 | 1 |
| `RunLog` | multi-string, 7.5 | empty |

Why the default limit is 4 GB: on the reference PC the paged pool that stays in RAM right after a
move is about 2 GB, so a run with less than that to gain would only cost a slow minute and
pagefile writes.

Single instance: named mutex `Local\PoolWatch.Window`; named events `Local\PoolWatch.Show` and
`Local\PoolWatch.Quit`.

## 11. Efficiency budget

Measured with the real window visible on the Monitor view at the default size, 1 s updates,
5 min span, 125% scaling:

- At most 5 ms of CPU time per second on average (about 0.016% of this 32-thread CPU).
- At most 2 ms per second on the other three views (no graphs are painted there).
- At most 1 ms per second while minimised (no painting when minimised).
- Private memory at most 50 MB; no growth in memory, handles or GDI objects over 10 minutes.
- No timer other than the sample timer exists while nothing is animating. Registry and task
  checks ride on the sample timer (7.4, section 8).
- The bill pane's `Memory in use` part (5.7, part 7) is the one costly reading: a class 5 call
  costs 3.5 to 6.7 ms of CPU on the reference PC (3.6), so it runs on the sample timer at most
  every 10 s, only while that part shows, into a buffer kept between calls, with the program
  names kept between refreshes (a new string only for a name not seen before). That adds at
  most about 0.7 ms per second on average to the Monitor view and nothing anywhere else.

How, as built and measured in the fourth build (3 to 4 ms per second at 1300 × 1075 px: a fixed
1.4 ms plus about 1.9 ms per million pixels repainted):

- **Plot cache.** The plot areas (gridlines, baselines, fills, lines, trim markers) live in an
  off-screen bitmap. Painting copies it and then draws what sits on top: vertical time
  gridlines, the hover hairline and its tip.
- **Scrolling.** Sample positions come from absolute time: `X(t) = t × pixels per second`, and
  screen x = `X(t) − offset` with an integer `offset` chosen each tick so the newest sample lies
  within the last pixel before the right edge. A tick shifts the cache left by a whole number of
  pixels and redraws only a strip at the right: the newly exposed columns plus a margin wide
  enough to cover the previous sample's line join (one sample interval in pixels plus 6).
- **Full redraw** of the cache when anything else changes: size, DPI, theme, span, update
  speed, a scale, a gap in the history, or the first paint.
- **Pointer and keyboard hover** never redraw the cache.
- **No flicker.** Within one paint of the graphs, every pixel is written to the screen once:
  what is drawn over the cache (time gridlines, the hairline, the tip) is composed off-screen
  first, or the whole paint is buffered.
- **Equivalence check** (in `--selftest`): feed a fixed synthetic history tick by tick through
  the incremental path, then compare the cache with a from-scratch render of the same history
  (allow at most a difference of 2 in any colour channel); run it for the 5 min span at 1 s,
  the 30 min span at 1 s and the 5 min span at 0.5 s, with a scale change, a trim marker,
  stretches of missing values and 90 s without samples inside the run. The rules that make this
  exact (x rounded to 1/256 px, y to 1/16 px offset by
  1/32, a fixed x bias, four lead points, only exactly flat runs lose interior points, and a gap
  that depends only on the samples on its two sides) are in
  the comments of `src\PlotCache.cs`; keep them.
- **Per tick, invalidate only** the plot area and the text rectangles whose text changed. The
  top bar, the bill pane and the other views repaint only when one of their strings or states
  changes.

## 12. Self-test and acceptance tests

`--selftest` keeps every check of the fourth build that still applies (section 3.1 offsets
against `GetPerformanceInfo`; class 80 sums; class 22 parses, `Toke` and `Proc` exist, sum of tag
bytes between 20% and 105% of the pool sizes; uint wrap arithmetic; scale rounding; formatting examples;
ring buffer wrap; per-pixel decimation; the token leak rate with known series; the plot cache
equivalence check) and adds at least:

- tabular figures: in every figure font, strings of equal length made only of digits measure the
  same, whatever the digits; `111.1` and `888.8` have equal width;
- the task XML: both schedules and "off", for the real task and the test task, pass
  `RegisterTask` with flag 1 (validate only);
- request parsing: missing, empty, `$(Arg0)`, `trim`, `sync`, junk;
- the scheduled-run decision as a pure function of (AutoOn, paged pool in RAM, limit, skip
  full screen, full screen now): every row of 7.5;
- the run log: write, read back, newest first, capped at 20, malformed lines ignored;
- every sentence of 5.15 for a fixed set of entries and a fixed clock (today, tomorrow, another
  day);
- schedule wording (`every hour`, `every 3 hours`, `every 90 minutes`, `every day at 03:00`);
- field validation (minutes, hours, times; edges and junk);
- the notification-area tooltip is at most 63 characters for the largest plausible readings, and
  the Run value's command for each combination of the two sign-in switches;
- layout: for each view at 960 × 620, 1079 × 700, 1080 × 700, 1180 × 860 and 2000 × 1300, at
  scales 1, 1.25, 1.5 and 2: every visible control lies inside the client area, no two visible
  controls overlap, the bill pane shows exactly from 1080 px of width, and a resize sequence
  (default → minimum → default → large → default) gives the same layout as going straight to
  each size;
- since 2.1: memory in use leaves out modified memory and adds up with available and modified
  to the total (live); class 80's modified count and class 2's file cache are plausible (live);
  class 5 parses, finds this process with its own working set, and its private sum lies below
  memory in use (live); the `Memory in use` part's rows as a pure function (grouping by name
  without regard to case, the friendly names, the top three, `Other` never below 0); the part
  fits at the default size at every scale; the Windows build judgement for every row of
  section 8; the helper log's mode names (7.5); when a move by hand asks first (limit, 0 means
  1024 MB, unknown readings); the question fits its places (three lines in the bill pane, one
  status line at the minimum width) and the gutter's third memory note fits the gutter;
- gaps (5.7): where a line ends and starts again, for missing values and for time without
  samples, with and without several samples per pixel column, and nothing painted in between;
- share bars: never wider than their column in either order;
- the run log entry that answers a move by hand, also with a scheduled run logged after it;
- the bill pane's workaround line and its link never overlap, whatever the line says;
- the logs: appended, halved past the limit, and the judgement of where an open log really is.

The tag check was "within 25%" until 2026-12-23. The two figures are not the same thing: the pool
sizes count whole pages, the tags only the bytes handed out, and how full the pages are varies. On
the reference PC the tags came to 75% and 66% of the paged pool on 2026-12-03 and to 58% on
2026-12-23, while the counters of every tag agreed with poolmon. The bounds are there to catch
a wrong structure or a wrong unit, which is off by far more.

Acceptance tests (the scripts in `tests\` cover 3 to 9):

1. `build.ps1` builds with no warnings.
2. `--selftest` passes.
3. `--dump` agrees with poolmon and the performance counters as before; since 2.1 also memory
   in use with total − available − "Modified Page List Bytes", the file cache with "System
   Cache Resident Bytes", and the programs' private sum with "\Process(_Total)\Working Set -
   Private".
4. `--shot --demo` for every view, both themes, scales 1, 1.25, 1.5 and 2, at the default and
   minimum sizes: nothing clipped, overlapping or cut off; compared side by side with the
   tracker's pictures.
5. Real window: controls, tabs, keyboard, resize, another monitor, second launch, `--quit`.
6. Efficiency budget met on all four views.
7. Test mode, end to end, without a prompt: switch on → the test task has a trigger → change
   the schedule → next run changes → `Move out of RAM now` (and `Move anyway` when it asks) → a
   `hand` entry appears → a scheduled
   run fires → an `auto` entry appears, with each skip rule → switch off → no triggers.
8. With the owner present: the real task is set up after one prompt; a move by hand then needs
   no prompt; a scheduled run happens with the window closed.
9. Workaround and `--logon` as before.

## 13. History: what earlier builds taught

- First build: drawing every graph from scratch each second cost 5.5 to 7.0 ms per second;
  hence the plot cache. The token readout swung between −0.38 and +0.48 per second around a
  true 0.09; hence the floor windows of section 4. Scales were too coarse (11.1 GB on a 20 GB
  scale); hence the step list in 5.7.
- Second build: Windows Forms' `AutoScroll` got stuck showing scrollbars after the window was
  shrunk and regrown; hence "no scrollbars, ever" and layouts that are pure functions of the
  client size.
- Third build: 35 s after start the window said "3.0 per second, Slow leak"; hence the
  provisional figure until 70 s of history.
- Fourth build (verified with independent tests): every tag's counters lie between two poolmon snapshots
  taken either side of a `--dump` (3,564 tags); totals match the performance counters within
  0.05%; 3 to 4 ms of CPU per second at the old default size, under 0.4 ms minimised, 34 MB.
- Accepted as built and still true: change per minute is measured against the oldest of the
  seven snapshots (60 to 70 s old) and scaled to 60 s; a sample is four calls (classes 2, 80
  and 22, plus `GetSystemTimes`); moving the window between monitors of different scaling and
  back can grow it by one pixel (Windows' rounding of the rectangle it suggests); Windows
  refuses the clipboard while the PC is locked.
- 2026-11-28, before the fifth build: Task Scheduler passes the literal `$(Arg0)` when a trigger
  fires, and an unelevated `SetSecurityDescriptor` call damages a task's permissions while
  reporting failure (3.5).
- 2.1 (2026-12-03). The owner pressed `Move out of RAM` at 40 GB in use. Task Manager soon
  showed about 20 GB, PoolWatch said 41,563 MB → 32,812 MB and later 28.5 GB. Two causes: 2.0
  counted the modified list as in use (section 4 had called that formula Task Manager's, which
  it is not), and a move by hand reads like a RAM cleaner although programs take their memory
  back within minutes. Hence: memory in use as Task Manager counts it, a note on the strip while
  much is waiting to be written to disk, the sentence after a move, the question before a move
  that would gain little (section 6), and the bill pane's `Memory in use` part, which shows
  where memory goes. Also in 2.1: helper log lines for scheduled runs read
  `--task $(Arg0): scheduled: …`, which looked like a fault; they now name the request (7.5).
  And Microsoft fixed the token leak in KB5132057 (build 26200.10075), which the reference PC
  (26200.8655) did not have yet; the window now says whether Windows has it (section 8).

## 14. Out of scope

Per-process lists (beyond the three programs of the bill pane's `Memory in use` part), disk,
network and GPU graphs, a warning that the workaround works less well while something is full
screen (still being measured), removing the scheduled task or the
protected copy (the owner does that by hand in Task Scheduler and Explorer if they ever want to),
schedules other than "every N" and "daily at", and anything that needs a driver.
