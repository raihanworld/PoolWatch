# What does the running window cost? Uses a TEST-MODE window started behind every other window
# (it paints there just the same), at the default size, and measures CPU time per second on each
# of the four views, then minimised, plus memory, handles and GDI objects. If Task Manager is
# open it is measured alongside. Nothing is brought to the front.
param([int]$MonitorSeconds = 90, [int]$OtherSeconds = 25, [int]$MinimisedSeconds = 30, [switch]$KeepOpen)
. "$PSScriptRoot\common.ps1"
$pw = Start-PoolWatchWindow -TestMode -WarmUpSeconds 20
if (-not $pw) { Write-Host 'FAIL  the test-mode window did not appear'; exit 1 }
$h = $pw.MainWindowHandle
$scale = [Ui]::GetDpiForWindow($h) / 96.0
$cores = [Environment]::ProcessorCount
$w = [Ui]::WindowRect($h); $c = [Ui]::ClientRect($h)
[void][Ui]::SetWindowPos($h, [IntPtr]::Zero, 0, 0, [int][math]::Round(1180 * $scale) + (($w.R - $w.L) - $c.R), [int][math]::Round(860 * $scale) + (($w.B - $w.T) - $c.B), 0x0016)
[void](Press-Control $pw '5 min')
[void](Press-Control $pw 'Settings'); [void](Press-Control $pw '1 s'); [void](Press-Control $pw 'Monitor')
Start-Sleep -Seconds 3
$c = [Ui]::ClientRect($h)
Write-Host ("pid {0}, client {1}x{2} px at dpi {3}, {4} logical processors, lock screen showing: {5}" -f $pw.Id, $c.R, $c.B, [Ui]::GetDpiForWindow($h), $cores, (Test-LockScreen))
Check 'client is 1180 x 860 at 100%' ([math]::Abs($c.R / $scale - 1180) -le 2 -and [math]::Abs($c.B / $scale - 860) -le 2) ("{0:N0} x {1:N0}" -f ($c.R / $scale), ($c.B / $scale))

# CPU time is measured in processor cycles (exact) and turned into milliseconds with the
# processor's base frequency. The processor time Windows reports is printed beside it; it is
# counted in 15.6 ms steps and can miss short bursts that start on a timer tick, as these do.
$mhz = (Get-ItemProperty 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0').'~MHz'
function Read-Cost([int]$id) {
    $p = Get-Process -Id $id -ErrorAction SilentlyContinue
    if (-not $p) { return $null }
    $g = [Ui]::GuiResources($id) -split '\|'
    [pscustomobject]@{ CpuMs = [double][Ui]::Cycles($id) / ($mhz * 1000.0); TickMs = $p.TotalProcessorTime.TotalMilliseconds; PrivateMB = $p.PrivateMemorySize64 / 1MB; Handles = $p.HandleCount; Gdi = [int]$g[0] }
}
function Get-PhaseCost([int]$seconds, [int[]]$ids) {
    $first = @{}; foreach ($id in $ids) { $first[$id] = Read-Cost $id }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds $seconds
    $res = @{}
    foreach ($id in $ids) {
        $now = Read-Cost $id
        if ($now -and $first[$id]) { $res[$id] = [pscustomobject]@{ MsPerSec = ($now.CpuMs - $first[$id].CpuMs) / $sw.Elapsed.TotalSeconds; TickMsPerSec = ($now.TickMs - $first[$id].TickMs) / $sw.Elapsed.TotalSeconds; PrivateMB = $now.PrivateMB; Handles = $now.Handles; Gdi = $now.Gdi; Handles0 = $first[$id].Handles; Gdi0 = $first[$id].Gdi } }
    }
    $res
}
$ids = @($pw.Id)
$tm = Get-Process Taskmgr -ErrorAction SilentlyContinue | Select-Object -First 1
if ($tm) { $ids += $tm.Id }
$mon = Get-PhaseCost $MonitorSeconds $ids
$v = $mon[$pw.Id]
Check 'Monitor view: at most 5 ms of CPU per second at the default size' ($v.MsPerSec -le 5) ("{0:N2} ms/s by cycles ({1:N2} as Windows reports it) = {2:N4}% of all processors" -f $v.MsPerSec, $v.TickMsPerSec, ($v.MsPerSec / 10 / $cores))
foreach ($tab in 'Pool tags', 'Schedule', 'Settings') {
    [void](Press-Control $pw $tab 1500)
    $r = (Get-PhaseCost $OtherSeconds @($pw.Id))[$pw.Id]
    Check "$tab view: at most 2 ms of CPU per second" ($r.MsPerSec -le 2) ("{0:N2} ms/s by cycles ({1:N2} as Windows reports it)" -f $r.MsPerSec, $r.TickMsPerSec)
}
[void](Press-Control $pw 'Monitor' 1500)
[void][Ui]::ShowWindow($h, 7); Start-Sleep -Seconds 3                   # minimise without activating
$m = (Get-PhaseCost $MinimisedSeconds @($pw.Id))[$pw.Id]
[void][Ui]::ShowWindow($h, 4); Start-Sleep -Seconds 1                   # show again without activating
[void][Ui]::SetWindowPos($h, [IntPtr]1, 0, 0, 0, 0, 0x0013)             # and back behind everything
Start-Sleep -Seconds 2
Check 'minimised: at most 1.5 ms of CPU per second' ($m.MsPerSec -le 1.5) ("{0:N2} ms/s by cycles ({1:N2} as Windows reports it)" -f $m.MsPerSec, $m.TickMsPerSec)
Check 'private memory at most 50 MB' ($m.PrivateMB -le 50) ("{0:N1} MB" -f $m.PrivateMB)
Check 'handles and GDI objects are not growing' (($m.Handles - $v.Handles0) -le 15 -and ($m.Gdi - $v.Gdi0) -le 8) ("handles {0} -> {1}, GDI {2} -> {3}" -f $v.Handles0, $m.Handles, $v.Gdi0, $m.Gdi)
Check 'window is not hung and is showing again' ((-not [Ui]::IsHungAppWindow($h)) -and -not [Ui]::IsIconic($h)) ''
Note-Foreground $pw 'the end of the test'
Note-Activation $pw -TestMode
Check-NeverInFront
Write-Host ("processor base frequency used for the conversion: {0} MHz" -f $mhz)
if ($tm -and $mon[$tm.Id]) { Write-Host ("Task Manager over the same {0} s: {1:N2} ms of CPU per second, {2:N1} times PoolWatch" -f $MonitorSeconds, $mon[$tm.Id].MsPerSec, ($mon[$tm.Id].MsPerSec / [math]::Max(0.01, $v.MsPerSec))) }
else { Write-Host 'Task Manager is not open; 05_elevated.ps1 measures it.' }
if (-not $KeepOpen) { [void](Invoke-PoolWatch @('--test-mode', '--quit') 15000) }
Complete-Test
