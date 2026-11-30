# The two checks that need administrator rights. Run it normally; it asks for elevation once.
#  A. CPU cost of Task Manager next to PoolWatch over the same minute. Task Manager is opened and
#     closed again here unless it was already open.
#  B. The reference trim: RAMMap's "Empty Working Sets" (RAMMap64.exe -Ew), with memory snapshots
#     before and after. Compare with 06_trim_button.ps1, which presses PoolWatch's own button.
#     Everything on the PC feels sluggish for up to a minute after B.
# Open PoolWatch first (02_window.ps1 or a double-click). Nothing is deleted or reconfigured.
param([switch]$Elevated)
. "$PSScriptRoot\common.ps1"
$log = Join-Path $script:OutDir 'elevated.log'
function Write-Log([string]$m) { Add-Content -Path $log -Value ("{0:HH:mm:ss} {1}" -f (Get-Date), $m) -Encoding utf8 }

if (-not $Elevated) {
    if (-not (Get-PoolWatchWindow)) { [void](Start-PoolWatchWindow 20) }
    $mark = if (Test-Path $log) { (Get-Item $log).Length } else { 0 }
    try { $p = Start-Process powershell.exe -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"' + $PSCommandPath + '"'), '-Elevated' -Verb RunAs -WindowStyle Minimized -Wait -PassThru -ErrorAction Stop }
    catch { Write-Host ('Elevation was not granted: ' + $_.Exception.Message); exit 2 }
    if (Test-Path $log) { $fs = [IO.File]::OpenRead($log); [void]$fs.Seek($mark, 'Begin'); $sr = New-Object IO.StreamReader $fs; Write-Host $sr.ReadToEnd(); $sr.Close() }
    exit $p.ExitCode
}

$isAdmin = (New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Log "begin; elevated=$isAdmin; lock screen showing: $(Test-LockScreen)"
if (-not $isAdmin) { Write-Log 'not elevated; stopping'; exit 2 }
$cores = [Environment]::ProcessorCount

# ---------- A. Task Manager next to PoolWatch ----------
$pw = Get-PoolWatchWindow
if (-not $pw) { Write-Log 'A: PoolWatch window not found; skipped' }
else {
    $tm = Get-Process Taskmgr -ErrorAction SilentlyContinue | Select-Object -First 1
    $startedHere = $false
    if (-not $tm) { [void](Start-Process taskmgr.exe -PassThru); $startedHere = $true; Start-Sleep -Seconds 12; $tm = Get-Process Taskmgr -ErrorAction SilentlyContinue | Select-Object -First 1 }
    if (-not $tm) { Write-Log 'A: could not start Task Manager' }
    else {
        $c = [Ui]::ClientRect($pw.MainWindowHandle); $tc = [Ui]::ClientRect($tm.MainWindowHandle)
        Write-Log ("A: Task Manager pid {0} (opened by this test: {1}), window {2}x{3}, minimised={4}; PoolWatch window {5}x{6}, minimised={7}" -f $tm.Id, $startedHere, $tc.R, $tc.B, [Ui]::IsIconic($tm.MainWindowHandle), $c.R, $c.B, [Ui]::IsIconic($pw.MainWindowHandle))
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $t0 = (Get-Process -Id $tm.Id).TotalProcessorTime.TotalMilliseconds; $p0 = (Get-Process -Id $pw.Id).TotalProcessorTime.TotalMilliseconds
        Start-Sleep -Seconds 60
        $tp = Get-Process -Id $tm.Id; $pp = Get-Process -Id $pw.Id; $el = $sw.Elapsed.TotalSeconds
        $tmMs = ($tp.TotalProcessorTime.TotalMilliseconds - $t0) / $el; $pwMs = ($pp.TotalProcessorTime.TotalMilliseconds - $p0) / $el
        Write-Log ("A: Task Manager {0:N2} ms of CPU per second ({1:N3}% of all processors), private memory {2:N1} MB" -f $tmMs, ($tmMs / 10 / $cores), ($tp.PrivateMemorySize64 / 1MB))
        Write-Log ("A: PoolWatch    {0:N2} ms of CPU per second ({1:N3}% of all processors), private memory {2:N1} MB" -f $pwMs, ($pwMs / 10 / $cores), ($pp.PrivateMemorySize64 / 1MB))
        Write-Log ("A: Task Manager uses {0:N1} times the CPU of PoolWatch" -f ($tmMs / [math]::Max(0.01, $pwMs)))
        if ($startedHere) { [void]$tp.CloseMainWindow(); Start-Sleep -Seconds 2; Write-Log ("A: asked Task Manager to close; still open: {0}" -f [bool](Get-Process -Id $tm.Id -ErrorAction SilentlyContinue)) }
    }
}

# ---------- B. Reference trim with RAMMap ----------
$rm = Find-RamMap
if (-not $rm) { Write-Log 'B: RAMMap64.exe not found (looked in Downloads\RAMMap and the usual Sysinternals folders); skipped' }
else {
    Write-Log ('B: ' + (Format-MemSnap (Get-MemSnap 'before RAMMap -Ew')))
    $p = Start-Process -FilePath $rm -ArgumentList '-accepteula', '-Ew' -PassThru
    if ($p.WaitForExit(120000)) { Write-Log "B: RAMMap -Ew exit code $($p.ExitCode)" } else { Write-Log 'B: RAMMap -Ew did not exit in 120 s' }
    Start-Sleep -Seconds 3;  Write-Log ('B: ' + (Format-MemSnap (Get-MemSnap 'RAMMap +3 s')))
    Start-Sleep -Seconds 27; Write-Log ('B: ' + (Format-MemSnap (Get-MemSnap 'RAMMap +30 s')))
    Start-Sleep -Seconds 30; Write-Log ('B: ' + (Format-MemSnap (Get-MemSnap 'RAMMap +60 s')))
    $pw = Get-PoolWatchWindow
    if ($pw) { Write-Log ("B: PoolWatch after RAMMap: hung={0}" -f [Ui]::IsHungAppWindow($pw.MainWindowHandle)) }
}
Write-Log 'end'
