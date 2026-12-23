# Shared helpers for the PoolWatch tests (version 2.1 of the app). Dot-source this file.
# Nothing here changes the system by itself. The exe under test is ..\PoolWatch.exe unless the
# environment variable POOLWATCH_EXE names another one.

$script:TestRoot = $PSScriptRoot
$script:PoolWatchExe = if ($env:POOLWATCH_EXE) { $env:POOLWATCH_EXE } else { Join-Path (Split-Path -Parent $PSScriptRoot) 'PoolWatch.exe' }
$script:ProcName = [IO.Path]::GetFileNameWithoutExtension($script:PoolWatchExe)
$script:OutDir = Join-Path $PSScriptRoot 'out'
if (-not (Test-Path $script:OutDir)) { [void](New-Item -ItemType Directory -Path $script:OutDir) }
$script:RealKey = 'HKCU:\Software\PoolWatch'
$script:TestKey = 'HKCU:\Software\PoolWatch\Test'
$script:TestTask = 'PoolWatch test'
$script:RealTask = 'PoolWatch move out of RAM'

# ---------- poolmon (Windows Driver Kit), used only as an independent reference ----------
function Find-Poolmon {
    $roots = "${env:ProgramFiles(x86)}\Windows Kits\10\Tools", "$env:ProgramFiles\Windows Kits\10\Tools"
    foreach ($root in $roots) {
        if (Test-Path $root) {
            $hit = Get-ChildItem -Path $root -Recurse -Filter poolmon.exe -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
            if ($hit) { return $hit.FullName }
        }
    }
    $null
}
$script:Poolmon = Find-Poolmon

# poolmon -n writes its snapshot into the current directory, so run it from the output folder.
function Save-PoolSnap([string]$Name) {
    if (-not $script:Poolmon) { throw 'poolmon.exe not found (it comes with the Windows Driver Kit)' }
    Push-Location $script:OutDir
    try { & $script:Poolmon -b -n "$Name.txt" | Out-Null } finally { Pop-Location }
    Join-Path $script:OutDir "$Name.txt"
}

# Pool tags are case-sensitive ("Ntfa" and "NtfA" are different tags), so the table must be too.
# poolmon adds each snapshot to the end of the file, under its own heading: only the last counts,
# or a tag of an earlier run (even of another boot) would still be expected.
function Read-PoolSnapOrdinal([string]$Path) {
    $h = New-Object System.Collections.Hashtable ([System.StringComparer]::Ordinal)
    foreach ($l in [IO.File]::ReadAllLines($Path)) {
        if ($l -match '^\s*Tag\s+Type\s') { $h.Clear(); continue }
        if ($l -match '^ (.{4}) (Paged|Nonp)\s+(\d+)\s+(\d+)\s+(-?\d+)\s+(\d+)\s+(\d+)') {
            $h[$matches[1] + '|' + $matches[2]] = [pscustomobject]@{ Allocs = [int64]$matches[3]; Frees = [int64]$matches[4]; Diff = [int64]$matches[5]; Bytes = [int64]$matches[6] }
        }
    }
    , $h
}

# ---------- RAMMap (Sysinternals), used only as an independent reference ----------
function Find-RamMap {
    $candidates = "$env:USERPROFILE\Downloads\RAMMap\RAMMap64.exe", "$env:USERPROFILE\Downloads\RAMMap64.exe",
                  "$env:ProgramFiles\Sysinternals\RAMMap64.exe", "C:\Sysinternals\RAMMap64.exe"
    foreach ($c in $candidates) { if (Test-Path -LiteralPath $c) { return $c } }
    $cmd = Get-Command RAMMap64.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $null
}

# ---------- test bookkeeping ----------
$script:Fails = 0
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if (-not $Ok) { $script:Fails++ }
    Write-Host ("{0}  {1,-66} {2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $Detail)
}
function Skip([string]$Why) { Write-Host "SKIP  $Why" }
function Complete-Test { Write-Host ''; Write-Host "RESULT: $script:Fails failed checks"; exit $script:Fails }
function Wait-Until([scriptblock]$Condition, [double]$Seconds = 10, [int]$EveryMs = 250) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $Seconds) { if (& $Condition) { return $true }; Start-Sleep -Milliseconds $EveryMs }
    [bool](& $Condition)
}

# ---------- the live focus timeout, read and set independently of PoolWatch ----------
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class Flt {
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SystemParametersInfoW")]
    static extern bool SpiGet(uint action, uint param, ref uint value, uint winIni);
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "SystemParametersInfoW")]
    static extern bool SpiSet(uint action, uint param, IntPtr value, uint winIni);
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    public static uint Get() { uint v = 0; SpiGet(0x2000, 0, ref v, 0); return v; }
    // A plain call: Windows honours it only from a process that may take the foreground.
    public static bool TrySet(uint value) { SpiSet(0x2001, 0, new IntPtr((long)value), 0); return Get() == value; }
    public static double IdleSeconds() { var i = new LASTINPUTINFO(); i.cbSize = 8; GetLastInputInfo(ref i); return unchecked((uint)Environment.TickCount - i.dwTime) / 1000.0; }
    public static uint ForegroundPid() { uint p; GetWindowThreadProcessId(GetForegroundWindow(), out p); return p; }
    [DllImport("powrprof.dll")] static extern uint CallNtPowerInformation(int level, IntPtr inBuf, int inLen, out uint state, int outLen);
    // True while some program asks Windows to keep the display on: a video is playing, or a
    // presentation is running. Then somebody is watching the screen without touching anything.
    public static bool DisplayRequired() { uint s; return CallNtPowerInformation(16, IntPtr.Zero, 0, out s, 4) == 0 && (s & 2) != 0; }
}
'@
function Test-LockScreen { $p = Get-Process -Id ([Flt]::ForegroundPid()) -ErrorAction SilentlyContinue; ($p -and $p.Name -eq 'LockApp') }
# Checks that would put a window in front of the person using the PC run only when nobody has
# touched the mouse or keyboard for this long and nothing (a video, say) is keeping the display on.
function Test-UserAway([int]$Seconds = 120) { (([Flt]::IdleSeconds() -ge $Seconds) -and -not [Flt]::DisplayRequired()) -or (Test-LockScreen) }

# ---------- driving and inspecting the PoolWatch window ----------
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
public sealed class ChildInfo {
    public IntPtr Hwnd; public string Text; public string Class; public bool Visible; public bool Enabled;
    public int L, T, R, B;                      // in the top-level window's client coordinates
    public int W { get { return R - L; } } public int H { get { return B - T; } }
}
public static class Ui {
    delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    // The top-level window with exactly this title, shown or hidden.
    public static IntPtr FindTop(string title) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => { if (TextOf(h) == title) { found = h; return false; } return true; }, IntPtr.Zero);
        return found;
    }
    // What the close button sends: WM_SYSCOMMAND with SC_CLOSE.
    public static bool PostClose(IntPtr top) { return PostMessage(top, 0x0112, new IntPtr(0xF060), IntPtr.Zero); }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")] static extern IntPtr SendTextTimeout(IntPtr hwnd, uint msg, IntPtr w, string l, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetGuiResources(IntPtr process, uint flags);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    // Work in real pixels, whatever scaling the monitor uses.
    public static void PerMonitorThread() { SetThreadDpiAwarenessContext(new IntPtr(-4)); }

    static string TextOf(IntPtr h) { var t = new StringBuilder(512); GetWindowText(h, t, 512); return t.ToString(); }
    static string ClassOf(IntPtr h) { var t = new StringBuilder(256); GetClassName(h, t, 256); return t.ToString(); }

    // Every child window of the top-level window, with its rectangle in that window's client area.
    public static List<ChildInfo> Children(IntPtr top) {
        var list = new List<ChildInfo>();
        EnumChildWindows(top, (h, l) => {
            RECT r; GetWindowRect(h, out r);
            var a = new POINT { X = r.L, Y = r.T }; var b = new POINT { X = r.R, Y = r.B };
            ScreenToClient(top, ref a); ScreenToClient(top, ref b);
            list.Add(new ChildInfo { Hwnd = h, Text = TextOf(h), Class = ClassOf(h), Visible = IsWindowVisible(h), Enabled = IsWindowEnabled(h), L = a.X, T = a.Y, R = b.X, B = b.Y });
            return true;
        }, IntPtr.Zero);
        return list;
    }
    // The child with exactly this caption; a visible one wins over a hidden one.
    public static IntPtr FindChild(IntPtr parent, string text) {
        IntPtr hidden = IntPtr.Zero, shown = IntPtr.Zero;
        EnumChildWindows(parent, (h, l) => {
            if (TextOf(h) == text) { if (IsWindowVisible(h)) { shown = h; return false; } if (hidden == IntPtr.Zero) hidden = h; }
            return true;
        }, IntPtr.Zero);
        return shown != IntPtr.Zero ? shown : hidden;
    }
    // PoolWatch's controls are its own: a click is a left press and release inside them.
    // Posted, so the caller is not blocked while the app shows a prompt.
    public static bool Click(IntPtr control) {
        RECT r; GetClientRect(control, out r);
        int x = Math.Max(1, r.R / 2), y = Math.Max(1, r.B / 2);
        IntPtr at = new IntPtr((y << 16) | (x & 0xFFFF));
        return PostMessage(control, 0x0200, IntPtr.Zero, at) && PostMessage(control, 0x0201, new IntPtr(1), at) && PostMessage(control, 0x0202, IntPtr.Zero, at);
    }
    public static bool Key(IntPtr control, int virtualKey) {
        return PostMessage(control, 0x0100, new IntPtr(virtualKey), IntPtr.Zero) && PostMessage(control, 0x0101, new IntPtr(virtualKey), IntPtr.Zero);
    }
    // 1 when a tab or segment is chosen or a switch is on (the app answers BM_GETCHECK), 0 when
    // not, -1 when the control did not answer.
    public static int Checked(IntPtr control) {
        IntPtr res;
        if (SendMessageTimeout(control, 0x00F0, IntPtr.Zero, IntPtr.Zero, 0x0002, 3000, out res) == IntPtr.Zero) return -1;
        return res.ToInt32();
    }
    public static bool SetEditText(IntPtr edit, string text) {
        IntPtr res;
        return SendTextTimeout(edit, 0x000C, IntPtr.Zero, text, 0x0002, 3000, out res) != IntPtr.Zero;
    }
    // Asks the window to write its description file (spec 5.17). True when it answered 1.
    public static bool Describe(IntPtr top) {
        uint msg = RegisterWindowMessage("PoolWatch.Describe");
        IntPtr res;
        if (SendMessageTimeout(top, msg, IntPtr.Zero, IntPtr.Zero, 0x0002, 5000, out res) == IntPtr.Zero) return false;
        return res.ToInt32() == 1;
    }
    // The two messages of a shutdown or sign-out: may the session end (the answer), and does it.
    public static bool AskEndSession(IntPtr top) {
        IntPtr res;
        return SendMessageTimeout(top, 0x0011, IntPtr.Zero, IntPtr.Zero, 0x0002, 5000, out res) != IntPtr.Zero && res != IntPtr.Zero;
    }
    public static bool EndSession(IntPtr top, bool ends) {
        IntPtr res;
        return SendMessageTimeout(top, 0x0016, new IntPtr(ends ? 1 : 0), IntPtr.Zero, 0x0002, 5000, out res) != IntPtr.Zero;
    }
    public static RECT WindowRect(IntPtr hwnd) { RECT r; GetWindowRect(hwnd, out r); return r; }
    public static RECT ClientRect(IntPtr hwnd) { RECT r; GetClientRect(hwnd, out r); return r; }

    // Renders the window itself (not the screen) into a PNG, so it works behind other windows.
    public static string Capture(IntPtr hwnd, string png) {
        PerMonitorThread();
        RECT r; GetWindowRect(hwnd, out r);
        int w = r.R - r.L, h = r.B - r.T;
        if (w <= 0 || h <= 0) return "empty window rectangle";
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb)) {
            using (var g = Graphics.FromImage(bmp)) {
                IntPtr hdc = g.GetHdc();
                bool ok = PrintWindow(hwnd, hdc, 2);
                g.ReleaseHdc(hdc);
                if (!ok) return "PrintWindow failed";
            }
            bmp.Save(png, ImageFormat.Png);
        }
        return "captured " + w + "x" + h + " at dpi " + GetDpiForWindow(hwnd);
    }
    public static void Zoom(string png, int x, int y, int w, int h, int factor, string outPng) {
        using (var src = Image.FromFile(png))
        using (var dst = new Bitmap(w * factor, h * factor))
        using (var g = Graphics.FromImage(dst)) {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(src, new Rectangle(0, 0, w * factor, h * factor), new Rectangle(x, y, w, h), GraphicsUnit.Pixel);
            dst.Save(outPng, ImageFormat.Png);
        }
    }
    [DllImport("kernel32.dll")] static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);
    // CPU cycles the process has used. Unlike the processor time Windows reports, which is counted
    // in 15.6 ms steps and misses short bursts that start on a timer, this is exact.
    public static ulong Cycles(int pid) {
        IntPtr p = OpenProcess(0x1000, false, pid);
        if (p == IntPtr.Zero) return 0;
        ulong c; bool ok = QueryProcessCycleTime(p, out c);
        CloseHandle(p);
        return ok ? c : 0;
    }
    public static string GuiResources(int pid) {
        IntPtr p = OpenProcess(0x0400, false, pid);
        if (p == IntPtr.Zero) return "0|0";
        uint gdi = GetGuiResources(p, 0), user = GetGuiResources(p, 1);
        CloseHandle(p);
        return gdi + "|" + user;
    }
}
'@
[Ui]::PerMonitorThread()

function Get-WindowTitle([switch]$TestMode) { if ($TestMode) { 'PoolWatch (test mode)' } else { 'PoolWatch' } }
function Get-PoolWatchWindow([switch]$TestMode) {
    $title = Get-WindowTitle -TestMode:$TestMode
    Get-Process $script:ProcName -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero -and $_.MainWindowTitle -eq $title } | Select-Object -First 1
}
# The steps after which the window under test was found to be the foreground window. A test
# window must never come to the front by itself, so tests check that this list stays empty.
$script:Steals = New-Object System.Collections.ArrayList
function Note-Foreground($Window, [string]$Step) {
    if ($Window -and [Ui]::GetForegroundWindow() -eq $Window.MainWindowHandle) { [void]$script:Steals.Add($Step) }
}
# How the window says it was first activated (spec 5.17): none, click, second_launch or other.
$script:Activation = ''; $script:BlockedBefore = ''
function Note-Activation($Window, [switch]$TestMode) { if ($Window) { Note-Activation-ByHandle $Window.MainWindowHandle -TestMode:$TestMode } }
function Note-Activation-ByHandle([IntPtr]$Hwnd, [switch]$TestMode) {
    if (-not [Ui]::IsWindow($Hwnd)) { return }
    $d = Get-DescribeByHandle $Hwnd -TestMode:$TestMode
    if ($d.Ok -and $d.Map.ContainsKey('activation')) { $script:Activation = [string]$d.Map['activation']; $script:BlockedBefore = [string]$d.Map['blocked_before_activation'] }
}
# Being in front is fine when a person put the window there: a click on it, a second launch, or
# (activation=other) the taskbar or Alt+Tab. The app cannot tell the last from Windows or a fault
# of its own, so that case passes only if somebody touched the mouse or keyboard during this test.
$script:TestStarted = Get-Date
function Check-NeverInFront([string]$What = 'the window never came to the front by itself') {
    $someoneThere = [Flt]::IdleSeconds() -lt ((Get-Date) - $script:TestStarted).TotalSeconds
    $byPerson = ($script:Activation -in 'click', 'second_launch', 'tray_open') -or ($script:Activation -eq 'other' -and $someoneThere)
    $where = 'in front after: ' + (($script:Steals | Select-Object -First 6) -join ', ')
    $detail = if ($script:Steals.Count -eq 0) { '' } elseif ($byPerson) { "$where, but put there from outside (activation=$($script:Activation)) while the PC was in use" } else { $where }
    Check $What (($script:Steals.Count -eq 0) -or $byPerson) $detail
    if ($script:Activation) {
        $ok = (($script:Activation -in 'none', 'click', 'second_launch', 'tray_open', 'not_gated') -or ($script:Activation -eq 'other' -and $someoneThere)) -and ($script:BlockedBefore -in '', '0')
        $note = if ($script:Activation -eq 'other') { $(if ($someoneThere) { ' (activated from outside the window, such as the taskbar or Alt+Tab, while the PC was in use)' } else { ' (nobody touched the PC during the test)' }) } else { '' }
        Check 'the app itself never activated the window' $ok ("activation={0}, blocked_before_activation={1}{2}" -f $script:Activation, $script:BlockedBefore, $note)
    }
}
# Tests must never come over what the owner is doing (his rule of 2026-12-22). A test-mode window
# therefore opens outside every display (spec 7.7). Builds before 2026-12-23 do not know how, so
# they are refused: the text of the option is looked for in the exe itself.
function Test-OffScreenBuild([string]$Exe = $script:PoolWatchExe) {
    $b = [IO.File]::ReadAllBytes($Exe)
    foreach ($skip in 0, 1) { if ([Text.Encoding]::Unicode.GetString($b, $skip, $b.Length - $skip).Contains('--on-screen')) { return $true } }
    $false
}
function Assert-OffScreenBuild {
    if (-not (Test-OffScreenBuild)) { throw "$($script:PoolWatchExe) would open its test window on the screen. Build it again (build.ps1 -Dev) and set POOLWATCH_EXE to PoolWatch.dev.exe." }
}
# '' when the window is where a test window belongs, else what is wrong with it.
function Get-PlacementFault([IntPtr]$Hwnd) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $faults = @()
    $r = [Ui]::WindowRect($Hwnd)
    if ([Ui]::IsWindowVisible($Hwnd) -and -not [Ui]::IsIconic($Hwnd)) {
        $rect = [Drawing.Rectangle]::FromLTRB($r.L, $r.T, $r.R, $r.B)
        foreach ($s in [Windows.Forms.Screen]::AllScreens) { if ($s.Bounds.IntersectsWith($rect)) { $faults += "on $($s.DeviceName) at $($r.L),$($r.T)" } }
    }
    $ex = [Ui]::GetWindowLong($Hwnd, -20)
    if (($ex -band 0x80) -eq 0 -or ($ex -band 0x40000) -ne 0) { $faults += 'has a taskbar button' }
    if (($ex -band 0x08000000) -eq 0) { $faults += 'can be activated' }
    if (($ex -band 0x8) -ne 0) { $faults += 'topmost' }
    if ([Ui]::GetForegroundWindow() -eq $Hwnd) { $faults += 'in front' }
    $faults -join ', '
}
function Check-OffScreen([IntPtr]$Hwnd, [string]$When) {
    $fault = Get-PlacementFault $Hwnd
    Check "$When the test window is outside every display, with no taskbar button" ($fault -eq '') $fault
}
# Starts the window behind every other window and without taking the focus (--background),
# unless it is already open. Started directly, not through Explorer: a program Explorer starts
# is given the right to come to the front. -OnScreen gives a test-mode window on the screen, for
# the few checks that need one: only when the owner has said that now is a good time.
function Start-PoolWatchWindow([switch]$TestMode, [int]$WarmUpSeconds = 8, [switch]$OnScreen) {
    if ($TestMode -and -not $OnScreen) { Assert-OffScreenBuild }
    $pw = Get-PoolWatchWindow -TestMode:$TestMode
    if (-not $pw) {
        $a = $(if ($TestMode -and $OnScreen) { '--test-mode --on-screen --background' } elseif ($TestMode) { '--test-mode --background' } else { '--background' })
        $psi = New-Object Diagnostics.ProcessStartInfo $script:PoolWatchExe, $a
        $psi.UseShellExecute = $false
        $psi.WorkingDirectory = Split-Path -Parent $script:PoolWatchExe
        $before = [Ui]::GetForegroundWindow()
        $started = [Diagnostics.Process]::Start($psi)
        # Watch the foreground while the window comes up. If it takes it, give it straight back
        # to whatever had it, so the person at the PC loses at most a blink, and remember it.
        $title = Get-WindowTitle -TestMode:$TestMode
        $sw = [Diagnostics.Stopwatch]::StartNew(); $took = $false
        while ($sw.Elapsed.TotalSeconds -lt [math]::Max(3, $WarmUpSeconds)) {
            $started.Refresh()
            $mine = $started.MainWindowHandle
            if ($mine -ne [IntPtr]::Zero -and [Ui]::GetForegroundWindow() -eq $mine) {
                $took = $true
                if ($before -ne [IntPtr]::Zero -and $before -ne $mine) { [void][Ui]::SetForegroundWindow($before) }
                [void][Ui]::SetWindowPos($mine, [IntPtr]1, 0, 0, 0, 0, 0x0013)      # and back behind everything
            }
            Start-Sleep -Milliseconds 25
        }
        $pw = Get-PoolWatchWindow -TestMode:$TestMode
        if ($took) { [void]$script:Steals.Add('start') }
    }
    $pw
}
function Invoke-PoolWatch([string[]]$ArgList, [int]$WaitMs = 60000) {
    $p = Start-Process -FilePath $script:PoolWatchExe -ArgumentList $ArgList -PassThru
    if (-not $p.WaitForExit($WaitMs)) { return $null }
    $p.ExitCode
}
function Find-Control($Window, [string]$Text) { [Ui]::FindChild($Window.MainWindowHandle, $Text) }
function Press-Control($Window, [string]$Text, [int]$SettleMs = 700) {
    $h = Find-Control $Window $Text
    if ($h -eq [IntPtr]::Zero) { return $false }
    [void][Ui]::Click($h); Start-Sleep -Milliseconds $SettleMs
    Note-Foreground $Window "a click on '$Text'"
    $true
}
function Test-Chosen($Window, [string]$Text) { $h = Find-Control $Window $Text; ($h -ne [IntPtr]::Zero) -and ([Ui]::Checked($h) -eq 1) }
function Save-Capture($Window, [string]$Name) {
    $png = Join-Path $script:OutDir "$Name.png"
    Write-Host ("{0}: {1}" -f $Name, [Ui]::Capture($Window.MainWindowHandle, $png))
    $png
}
function Get-Setting([string]$Name, [switch]$TestMode) {
    (Get-ItemProperty $(if ($TestMode) { $script:TestKey } else { $script:RealKey }) -ErrorAction SilentlyContinue).$Name
}

# What the window says it is showing (spec 5.17): .Map holds the single keys, .Text every painted
# string, .Controls one object per control.
function Get-Describe($Window, [switch]$TestMode) { Get-DescribeByHandle $Window.MainWindowHandle -TestMode:$TestMode }
# The same by window handle, which also works while the window is hidden.
function Get-DescribeByHandle([IntPtr]$Hwnd, [switch]$TestMode) {
    $file = Join-Path $env:TEMP $(if ($TestMode) { 'PoolWatch.Test.describe.txt' } else { 'PoolWatch.describe.txt' })
    $stamp = if (Test-Path $file) { (Get-Item $file).LastWriteTimeUtc } else { [datetime]::MinValue }
    $ok = [Ui]::Describe($Hwnd)
    $d = [pscustomobject]@{ Ok = $false; Map = @{}; Text = @(); Controls = @(); All = '' }
    if (-not $ok -or -not (Test-Path $file) -or (Get-Item $file).LastWriteTimeUtc -lt $stamp) { return $d }
    $lines = [IO.File]::ReadAllLines($file, [Text.Encoding]::UTF8)
    $texts = New-Object System.Collections.ArrayList; $controls = New-Object System.Collections.ArrayList
    foreach ($l in $lines) {
        $i = $l.IndexOf('='); if ($i -lt 1) { continue }
        $k = $l.Substring(0, $i); $v = $l.Substring($i + 1)
        if ($k -eq 'text') { [void]$texts.Add($v) }
        elseif ($k -eq 'control') {
            $f = $v.Split('|')
            if ($f.Length -ge 5) { [void]$controls.Add([pscustomobject]@{ Caption = $f[0]; Kind = $f[1]; Visible = ($f[2] -eq 'True'); Enabled = ($f[3] -eq 'True'); State = ($f[4..($f.Length - 1)] -join '|') }) }
        }
        else { $d.Map[$k] = $v }
    }
    $d.Ok = ($d.Map['poolwatch_describe'] -eq '1'); $d.Text = @($texts); $d.Controls = @($controls); $d.All = ($texts -join "`n")
    $d
}
# The task's state and the schedule settings, as the app itself reports them (spec section 9).
function Get-AutoStatus([switch]$TestMode) {
    $file = Join-Path $script:OutDir $(if ($TestMode) { 'auto_status_test.txt' } else { 'auto_status.txt' })
    $a = @(); if ($TestMode) { $a += '--test-mode' }; $a += '--auto-status', ('"' + $file + '"')
    $code = Invoke-PoolWatch $a 30000
    $s = [pscustomobject]@{ ExitCode = $code; Map = @{}; Log = @() }
    if (Test-Path $file) {
        $log = New-Object System.Collections.ArrayList
        foreach ($l in [IO.File]::ReadAllLines($file)) {
            $i = $l.IndexOf('='); if ($i -lt 1) { continue }
            if ($l.Substring(0, $i) -eq 'log') { [void]$log.Add($l.Substring($i + 1)) } else { $s.Map[$l.Substring(0, $i)] = $l.Substring($i + 1) }
        }
        $s.Log = @($log)
    }
    $s
}
# Task Scheduler's own view of a task, independent of PoolWatch. $null when it does not exist.
function Get-TaskFacts([string]$Name) {
    try {
        $svc = New-Object -ComObject Schedule.Service; $svc.Connect()
        $t = $svc.GetFolder('\').GetTask("\$Name")
        $action = $t.Definition.Actions.Item(1)
        [pscustomobject]@{ Task = $t; Enabled = [bool]$t.Enabled; State = [int]$t.State; Triggers = [int]$t.Definition.Triggers.Count; NextRun = [datetime]$t.NextRunTime
                           RunLevel = [int]$t.Definition.Principal.RunLevel; Path = [string]$action.Path; Arguments = [string]$action.Arguments; Xml = [string]$t.Xml }
    } catch { $null }
}

$script:MemCounters = 'Pool Paged Bytes', 'Pool Paged Resident Bytes', 'Pool Nonpaged Bytes', 'Available MBytes', 'Modified Page List Bytes', 'Committed Bytes'
function Get-MemSnap([string]$Label) {
    $c = @{}
    foreach ($s in (Get-Counter -Counter ($script:MemCounters | ForEach-Object { '\Memory\' + $_ })).CounterSamples) { $c[$s.Path.Substring($s.Path.LastIndexOf('\') + 1)] = [double]$s.CookedValue }
    $ws = (Get-Process | Measure-Object WorkingSet64 -Sum).Sum
    $totalMB = (Get-CimInstance Win32_OperatingSystem).TotalVisibleMemorySize / 1024
    [pscustomobject]@{
        Label = $Label
        # As the app counts it since 2.1 (SPEC section 4): modified memory is not in use.
        InUseMB = [math]::Round($totalMB - $c['available mbytes'] - $c['modified page list bytes'] / 1MB)
        AvailMB = [math]::Round($c['available mbytes'])
        ModifiedMB = [math]::Round($c['modified page list bytes'] / 1MB)
        PagedPoolMB = [math]::Round($c['pool paged bytes'] / 1MB)
        PagedInRamMB = [math]::Round($c['pool paged resident bytes'] / 1MB)
        NonPagedMB = [math]::Round($c['pool nonpaged bytes'] / 1MB)
        SumWorkingSetsMB = [math]::Round($ws / 1MB)
    }
}
function Format-MemSnap($s) {
    "{0,-24} in use {1,6:N0} MB | available {2,6:N0} MB | modified {3,6:N0} MB | paged pool {4,6:N0} MB, in RAM {5,6:N0} MB | non-paged {6,6:N0} MB | sum of working sets {7,6:N0} MB" -f `
        $s.Label, $s.InUseMB, $s.AvailMB, $s.ModifiedMB, $s.PagedPoolMB, $s.PagedInRamMB, $s.NonPagedMB, $s.SumWorkingSetsMB
}
