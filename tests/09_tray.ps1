# Does PoolWatch live in the notification area the way spec 5.18 says? Runs a TEST-MODE copy
# (own settings, own icon with a "PoolWatch test:" tooltip), outside every display:
# closing the window hides it and PoolWatch keeps running; a second launch brings it back;
# --tray starts it with no window; a close request while hidden ends it. The Run key (what
# starts with Windows) must not change in test mode, and is compared before and after.
# Not covered here: clicking the icon and its right-click menu (they need a person).
param([switch]$KeepOpen)
. "$PSScriptRoot\common.ps1"
$title = 'PoolWatch (test mode)'
$runPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
function Run-Value { (Get-ItemProperty $runPath -ErrorAction SilentlyContinue).PoolWatch }
function Proc { Get-Process $script:ProcName -ErrorAction SilentlyContinue | Where-Object { $_.Id -eq $script:id } }
function D { Get-DescribeByHandle $script:h -TestMode }
function Cycles-PerSecond([int]$seconds) {
    $mhz = (Get-ItemProperty 'HKLM:\HARDWARE\DESCRIPTION\System\CentralProcessor\0').'~MHz'
    $c0 = [Ui]::Cycles($script:id); $sw = [Diagnostics.Stopwatch]::StartNew(); Start-Sleep -Seconds $seconds
    ([double]([Ui]::Cycles($script:id) - $c0) / ($mhz * 1000.0)) / $sw.Elapsed.TotalSeconds
}
$runBefore = Run-Value
if (-not (Test-Path $script:TestKey)) { [void](New-Item -Path $script:TestKey -Force) }
Set-ItemProperty $script:TestKey -Name TrayHintShown -Value 0 -Type DWord

Write-Host '--- the icon, and closing the window ---'
$pw = Start-PoolWatchWindow -TestMode
if (-not $pw) { Write-Host 'FAIL  the test-mode window did not appear'; exit 1 }
$script:h = $pw.MainWindowHandle; $script:id = $pw.Id
$d = D
Check-OffScreen $script:h 'shown,'
Check 'the window is showing and the icon is in the notification area' ($d.Ok -and $d.Map['window'] -eq 'shown' -and $d.Map['tray'] -eq '1') ("window={0} tray={1}" -f $d.Map['window'], $d.Map['tray'])
Check 'the tooltip names the pool and fits 63 characters' ($d.Map['tray_text'] -match '^PoolWatch test: pool .+, .+ of paged pool in RAM$' -and $d.Map['tray_text'].Length -le 63) ("'{0}' ({1} characters)" -f $d.Map['tray_text'], ([string]$d.Map['tray_text']).Length)
Check 'the leak dot is none, warn or bad' ($d.Map['tray_dot'] -in 'none', 'warn', 'bad') ("tray_dot={0}" -f $d.Map['tray_dot'])
[void](Press-Control $pw 'Settings' 900)
$sw = Find-Control $pw 'Start with Windows'
Check 'Settings has a Start with Windows switch, disabled in test mode' ($sw -ne [IntPtr]::Zero -and [Ui]::IsWindowVisible($sw) -and -not [Ui]::IsWindowEnabled($sw)) ''
[void](Save-Capture $pw 'tray_settings')
[void](Press-Control $pw 'Monitor' 900)
[void][Ui]::PostClose($script:h); Start-Sleep -Seconds 2
$d = D
Check 'closing the window hides it and PoolWatch keeps running' ((Proc) -and -not [Ui]::IsWindowVisible($script:h) -and $d.Ok -and $d.Map['window'] -eq 'hidden' -and $d.Map['tray'] -eq '1') ("running={0} window={1}" -f [bool](Proc), $d.Map['window'])
Check 'the first time, the icon says PoolWatch is still running' ($d.Map['tray_notice'] -eq 'PoolWatch is still running. Open it from this icon; right-click it to exit.' -and (Get-Setting 'TrayHintShown' -TestMode) -eq 1) ("'{0}'" -f $d.Map['tray_notice'])
Check 'while hidden it still knows what it would show' ($d.Map['view'] -eq 'monitor' -and @($d.Text | Where-Object { $_ -eq 'Paged pool' }).Count -ge 1) ("view={0}, {1} text lines" -f $d.Map['view'], $d.Text.Count)
$cost = Cycles-PerSecond 20
Check 'hidden: at most 1 ms of CPU per second' ($cost -le 1) ("{0:N2} ms/s by cycles" -f $cost)
$t0 = $d.Map['tray_text']; Start-Sleep -Seconds 6
Check 'the tooltip keeps up while hidden' ((D).Map['tray_text'] -match '^PoolWatch test: pool ') ("was '{0}', is '{1}'" -f $t0, (D).Map['tray_text'])

Write-Host '--- bringing it back, and the second close ---'
$code = Invoke-PoolWatch @('--test-mode', '--background') 15000
Start-Sleep -Seconds 2
$d = D
Check 'a second launch with --background shows the window again' ($code -eq 0 -and [Ui]::IsWindowVisible($script:h) -and $d.Map['window'] -eq 'shown') ("exit {0}, window={1}" -f $code, $d.Map['window'])
Note-Foreground $pw 'the window being shown again'
Check-OffScreen $script:h 'shown again,'
Check 'still one PoolWatch test process' (@(Get-Process $script:ProcName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -eq $title }).Count -eq 1) ''
[void](Save-Capture $pw 'tray_shown_again')
$notice0 = $d.Map['tray_notice']
[void][Ui]::PostClose($script:h); Start-Sleep -Seconds 2
$d = D
Check 'the second close hides it without repeating the notice' ($d.Map['window'] -eq 'hidden' -and $d.Map['tray_notice'] -eq $notice0) ("tray_notice='{0}'" -f $d.Map['tray_notice'])
$code = Invoke-PoolWatch @('--test-mode', '--tray') 15000
Start-Sleep -Seconds 1
Check '--tray while it is already running does nothing' ($code -eq 0 -and (Proc) -and -not [Ui]::IsWindowVisible($script:h)) "exit $code"
Note-Activation-ByHandle $script:h -TestMode
[void][Ui]::PostClose($script:h)
$gone = Wait-Until { -not (Proc) } 8
Check 'a close request while it is hidden ends PoolWatch' $gone ''

Write-Host '--- starting with no window (--tray) ---'
$psi = New-Object Diagnostics.ProcessStartInfo $script:PoolWatchExe, '--test-mode --tray'
$psi.UseShellExecute = $false; $psi.WorkingDirectory = Split-Path -Parent $script:PoolWatchExe
$p = [Diagnostics.Process]::Start($psi)
$found = Wait-Until { [Ui]::FindTop($title) -ne [IntPtr]::Zero } 15
$script:h = [Ui]::FindTop($title); $script:id = $p.Id
Start-Sleep -Seconds 4
$d = D
Check '--tray starts PoolWatch with no window showing' ($found -and -not $p.HasExited -and -not [Ui]::IsWindowVisible($script:h) -and $d.Ok -and $d.Map['window'] -eq 'hidden' -and $d.Map['tray'] -eq '1') ("window={0} tray={1}" -f $d.Map['window'], $d.Map['tray'])
Check 'it did not take the foreground' ([Ui]::GetForegroundWindow() -ne $script:h) ''
Check 'it is sampling' ($d.Map['tray_text'] -match '^PoolWatch test: pool \d') ("'{0}'" -f $d.Map['tray_text'])
$code = Invoke-PoolWatch @('--test-mode', '--background') 15000
Start-Sleep -Seconds 2
$d = D
Check 'a second launch with --background opens its window, behind the others' ($code -eq 0 -and [Ui]::IsWindowVisible($script:h) -and $d.Map['window'] -eq 'shown' -and [Ui]::GetForegroundWindow() -ne $script:h) ("window={0}" -f $d.Map['window'])
Check-OffScreen $script:h 'opened from a --tray start,'
$c = [Ui]::ClientRect($script:h); $scale = [Ui]::GetDpiForWindow($script:h) / 96.0
Check 'the window opened that way has a proper size and layout' ($c.R / $scale -ge 958 -and $c.B / $scale -ge 618 -and @($d.Text | Where-Object { $_ -eq 'Paged pool' }).Count -ge 1) ("client {0:N0} x {1:N0} at 100%" -f ($c.R / $scale), ($c.B / $scale))

Write-Host '--- a shutdown: asked and cancelled, then for real ---'
$ok = [Ui]::AskEndSession($script:h)
$s0 = [int](D).Map['samples']
Check 'asked whether the session may end, it agrees' $ok ''
$told = [Ui]::EndSession($script:h, $false)
Start-Sleep -Seconds 4
$d = D
Check 'after a cancelled shutdown it still runs and samples' ($told -and (Proc) -and $d.Ok -and [int]$d.Map['samples'] -ge $s0 + 2) ("samples {0} -> {1}" -f $s0, $d.Map['samples'])
Check 'its icon is still there' ($d.Map['tray'] -eq '1') ("tray={0}" -f $d.Map['tray'])
[void][Ui]::PostClose($script:h); Start-Sleep -Seconds 1
Check 'closing its window still only hides it' ((Proc) -and -not [Ui]::IsWindowVisible($script:h)) ''
$code = Invoke-PoolWatch @('--test-mode', '--background') 15000
Start-Sleep -Seconds 1
Check 'a second launch still brings the window back' ($code -eq 0 -and [Ui]::IsWindowVisible($script:h)) ''
Note-Activation-ByHandle $script:h -TestMode
if (-not $KeepOpen) {
    $code = Invoke-PoolWatch @('--test-mode', '--quit') 15000
    $gone = Wait-Until { $p.HasExited } 8
    Check '--quit ends it, also after a cancelled shutdown' ($code -eq 0 -and $gone) "exit $code"
    if (-not $gone) { [void][Ui]::PostClose($script:h); Start-Sleep -Seconds 2; [void][Ui]::PostClose($script:h); [void](Wait-Until { $p.HasExited } 5) }
    $p = [Diagnostics.Process]::Start($psi)
    [void](Wait-Until { [Ui]::FindTop($title) -ne [IntPtr]::Zero } 15)
    $script:h = [Ui]::FindTop($title); Start-Sleep -Seconds 2
    [void][Ui]::AskEndSession($script:h)
    [void][Ui]::EndSession($script:h, $true)
    Check 'when the session really ends, so does PoolWatch' (Wait-Until { $p.HasExited } 8) ''
}
Check 'the Run key (what starts with Windows) is exactly as before' ((Run-Value) -eq $runBefore) ("before '{0}', after '{1}'" -f $runBefore, (Run-Value))
Check-NeverInFront 'the test copy never came to the front by itself'
Complete-Test
