# Do automatic runs work? Everything except the administrator rights, end to end, with no
# permission prompt: PoolWatch's TEST MODE (spec 7.7) uses the task "PoolWatch test", its own
# settings key (HKCU\Software\PoolWatch\Test) and a simulated move, so nothing is really moved
# out of RAM and your own PoolWatch settings are untouched.
# It drives a test-mode window that stays behind your other windows, switches automatic runs on,
# changes the schedule, asks for runs, waits for one real scheduled run (up to 6 minutes; skip
# that with -SkipTriggerWait), and switches everything off again.
# End state: the task "PoolWatch test" exists with no triggers. Nothing is deleted.
param([switch]$SkipTriggerWait, [switch]$KeepOpen)
. "$PSScriptRoot\common.ps1"
$exe = $script:PoolWatchExe
function S { Get-AutoStatus -TestMode }
function Facts { Get-TaskFacts $script:TestTask }
function TS([string]$n) { Get-Setting $n -TestMode }
function Newest { $l = @((S).Log); if ($l.Count) { $l[0] } else { '' } }
function Entry([string]$line) {
    $f = $line.Split('|')
    if ($f.Length -lt 9) { return $null }
    [pscustomobject]@{ When = [datetime]::Parse($f[0], [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AdjustToUniversal).ToLocalTime()
                       Kind = $f[1]; Result = $f[2]; Before = [int64]$f[3]; After = [int64]$f[4]; UseBefore = [int64]$f[5]; UseAfter = [int64]$f[6]; Status = $f[7]; LimitMB = [int]$f[8] }
}
# Waits for the newest run log line to differ from $before (the newest line before the action)
# and be of the given kind; returns that entry or $null.
function Wait-Entry([string]$before, [string]$kind, [double]$seconds = 20) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) {
        $line = Newest
        if ($line -ne $before) { $e = Entry $line; if ($e -and $e.Kind -eq $kind) { return $e } }
        Start-Sleep -Milliseconds 500
    }
    $null
}
function D { Get-Describe $script:pw -TestMode }
function Press([string]$caption, [int]$settle = 900) { Press-Control $script:pw $caption $settle }
function Set-Field([string]$text) {
    $edit = [Ui]::Children($script:pw.MainWindowHandle) | Where-Object { $_.Visible -and $_.Class -match 'EDIT' } | Select-Object -First 1
    if (-not $edit) { return $false }
    [void][Ui]::SetEditText($edit.Hwnd, $text)
    [void][Ui]::Key($edit.Hwnd, 0x0D)
    Start-Sleep -Milliseconds 1200
    $true
}
# Types into the field and, if the expected status line has not appeared, types it once more:
# a posted Enter can arrive before the text on a busy PC.
function Set-FieldExpect([string]$text, [string]$statusPattern) {
    [void](Set-Field $text)
    if ((D).Map['status'] -notmatch $statusPattern) { Start-Sleep -Milliseconds 800; [void](Set-Field $text) }
}
function Near([datetime]$a, [datetime]$b, [double]$minutes) { [math]::Abs(($a - $b).TotalMinutes) -le $minutes }
function Run-AsTrigger { $f = Facts; if ($f) { [void]$f.Task.Run($null) } }     # passes the literal $(Arg0), as a trigger does
function Shown([string]$caption) { $c = Find-Control $script:pw $caption; ($c -ne [IntPtr]::Zero) -and [Ui]::IsWindowVisible($c) }
# 2.1 (SPEC section 6): with less paged pool in RAM than the skip limit (1 GB for "Never skip") the
# button asks first; "Move anyway" answers only after 0.5 s.
function Press-Move {
    [void](Press 'Move out of RAM now' 800)
    if (Shown 'Move anyway') { Write-Host '      (asked first; pressing Move anyway)'; [void](Press 'Move anyway' 300) }
}
function InRamMB { (Get-Counter '\Memory\Pool Paged Resident Bytes').CounterSamples[0].CookedValue / 1MB }

Write-Host '--- guards that need no window ---'
$code = Invoke-PoolWatch @('--task-install', 'S-1-0-0')
Check 'normal mode: --task-install refuses to run without administrator rights' ($code -eq 740) "exit code $code"
$code = Invoke-PoolWatch @('--task', 'trim')
Check 'normal mode: --task trim refuses to run without administrator rights' ($code -eq 740) "exit code $code"
$code = Invoke-PoolWatch @('--test-mode', '--task', 'nonsense')
Check 'an unknown request does nothing and exits 1' ($code -eq 1) "exit code $code"
if (-not (Get-TaskFacts $script:RealTask)) {
    $code = Invoke-PoolWatch @('--auto-request', 'trim')
    Check 'normal mode: a request with no task installed is refused' ($code -eq 1) "exit code $code"
    $real = Get-AutoStatus
    Check 'normal mode: status says not installed' ($real.ExitCode -eq 0 -and $real.Map['installed'] -eq 'False' -and $real.Map['test_mode'] -eq 'False' -and $real.Map['task_name'] -eq $script:RealTask) ("installed={0}" -f $real.Map['installed'])
} else { Skip 'the real task is installed, so the "not installed" checks do not apply (and a real request is not sent)' }
$s = S
Check 'test mode: status works and names the test task' ($s.ExitCode -eq 0 -and $s.Map['poolwatch_auto'] -eq '1' -and $s.Map['test_mode'] -eq 'True' -and $s.Map['task_name'] -eq $script:TestTask) ("task_name={0}" -f $s.Map['task_name'])

Write-Host '--- a known starting point ---'
$script:pw = Start-PoolWatchWindow -TestMode
if (-not $script:pw) { Write-Host 'FAIL  the test-mode window did not appear'; exit 1 }
$h = $script:pw.MainWindowHandle
[void](Press 'Schedule')
if (Test-Chosen $script:pw 'Run automatically') { [void](Press 'Run automatically'); [void](Wait-Until { $f = Facts; $f -and $f.Triggers -eq 0 } 20) }
[void](Press 'Every'); [void](Press 'minutes'); [void](Set-Field '5'); [void](Press 'Never skip')
if (Test-Chosen $script:pw 'Skip while something is full screen') { [void](Press 'Skip while something is full screen') }
if (-not (Test-Path $script:TestKey)) { [void](New-Item -Path $script:TestKey -Force) }
Set-ItemProperty $script:TestKey -Name FakeFullScreen -Value 0 -Type DWord
Check 'settings saved: every 5 minutes, never skip, full-screen rule off' ((TS 'AutoMode') -eq 'every' -and (TS 'AutoEveryMinutes') -eq 5 -and (TS 'AutoSkipBelowMB') -eq 0 -and (TS 'AutoSkipFullScreen') -eq 0) ("mode={0} minutes={1} below={2} fullscreen={3}" -f (TS 'AutoMode'), (TS 'AutoEveryMinutes'), (TS 'AutoSkipBelowMB'), (TS 'AutoSkipFullScreen'))
$d = D
Check 'off: the view says Next run Off' (@($d.Text | Where-Object { $_ -eq 'Off' }).Count -ge 1 -and -not (Test-Chosen $script:pw 'Run automatically')) ''

Write-Host '--- switching automatic runs on (no prompt in test mode) ---'
$t0 = Get-Date
[void](Press 'Run automatically' 300)
$on = Wait-Until { $f = Facts; $f -and $f.Triggers -eq 1 -and $f.Enabled } 20
Start-Sleep -Seconds 2
$f = Facts; $s = S; $d = D
Check 'the task now has one trigger' $on ("triggers={0}" -f $(if ($f) { $f.Triggers }))
Check 'the task runs this exe in test mode, at the ordinary run level' ($f -and ($f.Path.Trim('"') -ieq $exe) -and $f.Arguments -eq '--test-mode --task $(Arg0)' -and $f.RunLevel -eq 0) ("{0} {1} (run level {2})" -f $f.Path, $f.Arguments, $f.RunLevel)
Check 'the first run is 5 minutes after switching on' ($f -and (Near $f.NextRun $t0.AddMinutes(5) 1.2)) ("next run {0:HH:mm:ss}, switched on {1:HH:mm:ss}" -f $f.NextRun, $t0)
Check 'the app reports installed, current and active' ($s.Map['installed'] -eq 'True' -and $s.Map['current'] -eq 'True' -and $s.Map['active'] -eq 'True' -and $s.Map['auto_on'] -eq '1') ("installed={0} current={1} active={2} auto_on={3}" -f $s.Map['installed'], $s.Map['current'], $s.Map['active'], $s.Map['auto_on'])
Check 'the switch is on and the status line gives the next run' ((Test-Chosen $script:pw 'Run automatically') -and $d.Map['status'] -match 'Automatic runs are on\. Next run today \d\d:\d\d\.$') $d.Map['status']
Check 'the view shows the next run' (@($d.Text | Where-Object { $_ -match '^Today \d\d:\d\d$' }).Count -ge 1) ''
[void](Save-Capture $script:pw 'schedule_on')

Write-Host '--- a move by hand, through the task ---'
$n0 = Newest
Press-Move
$e = Wait-Entry $n0 'hand' 25
Check 'a run log entry of kind "hand" appears' ($null -ne $e) (Newest)
if ($e) { Check 'it says moved, status 0, and (simulated) half as much in RAM' ($e.Result -eq 'moved' -and $e.Status -eq '00000000' -and $e.After -gt 0 -and [math]::Abs($e.After * 2 - $e.Before) -le 8192) ("before {0:N0} MB, after {1:N0} MB" -f ($e.Before / 1MB), ($e.After / 1MB)) }
Start-Sleep -Seconds 8
$d = D
Check 'the status line reports the move' ($d.Map['status'] -match 'Moved out of RAM\. Paged pool in RAM: .+ Memory in use: .+\.$') $d.Map['status']
Check 'Recent runs lists it as By hand' (@($d.Text | Where-Object { $_ -eq 'By hand' }).Count -ge 1 -and @($d.Text | Where-Object { $_ -match '^(Moved .+ of paged pool out of RAM \(.+\)\.|Ran, but there was nothing more to move \(.+\)\.)$' }).Count -ge 1) ''
$btn = Find-Control $script:pw 'Move out of RAM now'
Check 'the button is enabled again and the window is not hung' ([Ui]::IsWindowEnabled($btn) -and -not [Ui]::IsHungAppWindow($h)) ''

Write-Host '--- changing the schedule ---'
$t2 = Get-Date
[void](Press 'hours'); [void](Set-Field '2')
$ok = Wait-Until { $f = Facts; $f -and (Near $f.NextRun (Get-Date).AddMinutes(120) 2.5) } 20
$f = Facts; $d = D
Check 'every 2 hours: saved as 120 minutes' ((TS 'AutoEveryMinutes') -eq 120 -and (TS 'AutoEveryUnit') -eq 'h') ("minutes={0} unit={1}" -f (TS 'AutoEveryMinutes'), (TS 'AutoEveryUnit'))
Check 'every 2 hours: the next run moved to two hours from now' $ok ("next run {0:yyyy-MM-dd HH:mm}" -f $f.NextRun)
Check 'the status line says Saved with the next run' ($d.Map['status'] -match 'Saved\. Next run (today|tomorrow) \d\d:\d\d\.$') $d.Map['status']
[void](Press 'Daily at'); [void](Set-Field '03:00')
$want = (Get-Date).Date.AddHours(3); if ($want -lt (Get-Date)) { $want = $want.AddDays(1) }
$ok = Wait-Until { $f = Facts; $f -and (Near $f.NextRun $want 1) } 20
$f = Facts; $d = D
Check 'daily at 03:00: saved' ((TS 'AutoMode') -eq 'daily' -and (TS 'AutoDailyAt') -eq '03:00') ("mode={0} at={1}" -f (TS 'AutoMode'), (TS 'AutoDailyAt'))
Check 'daily at 03:00: the next run is the next 03:00' $ok ("next run {0:yyyy-MM-dd HH:mm}" -f $f.NextRun)
Check 'daily: the task has a calendar trigger and catches up a missed run' ($f.Xml -match '<CalendarTrigger>' -and $f.Xml -match '<StartWhenAvailable>true</StartWhenAvailable>') ''
$word = if ($want.Date -eq (Get-Date).Date) { 'Today' } else { 'Tomorrow' }
Check "the view shows the next run as $word 03:00" (@($d.Text | Where-Object { $_ -eq "$word 03:00" }).Count -ge 1) ''
Set-FieldExpect '25:00' 'Enter a time such as 03:00'
$d = D
Check 'an impossible time is refused with an explanation' ((TS 'AutoDailyAt') -eq '03:00' -and $d.Map['status'] -match 'Enter a time such as 03:00\.$') $d.Map['status']
[void](Set-Field '03:00')
[void](Press 'Every'); [void](Press 'minutes')
Check 'back to minutes: 2 is brought into range as 5' ((TS 'AutoMode') -eq 'every' -and (TS 'AutoEveryMinutes') -eq 5 -and (TS 'AutoEveryUnit') -eq 'm') ("minutes={0}" -f (TS 'AutoEveryMinutes'))
Set-FieldExpect '3' 'Enter a whole number of minutes'
$d = D
Check 'three minutes is refused with an explanation' ((TS 'AutoEveryMinutes') -eq 5 -and $d.Map['status'] -match 'Enter a whole number of minutes from 5 to 1,440\.$') $d.Map['status']
Set-FieldExpect 'soon' 'Enter a whole number of minutes'
Check 'a word is refused too' ((TS 'AutoEveryMinutes') -eq 5 -and (D).Map['status'] -match 'Enter a whole number of minutes from 5 to 1,440\.$') ''
$t3 = Get-Date
[void](Set-Field '5')
$ok = Wait-Until { $f = Facts; $f -and (Near $f.NextRun (Get-Date).AddMinutes(5) 1.2) -and $f.Xml -notmatch '<StartWhenAvailable>true' } 20
$due = (Facts).NextRun
Check 'every 5 minutes again: the next run is five minutes from now' $ok ("next run {0:HH:mm:ss}" -f $due)

Write-Host '--- the skip rules, with runs started the way a trigger starts them ---'
[void](Press '8 GB')
# 2.1: with the limit at 8 GB the button asks first (SPEC section 6). Before the skipped run, so the
# order Recent runs is checked in below stays as it was.
if ((InRamMB) -lt 7800) {
    Write-Host '--- asking first when little is in RAM ---'
    $n0 = Newest
    [void](Press 'Move out of RAM now' 800)
    $d = D
    Check 'limit 8 GB: the button asks first' ((Shown 'Move anyway') -and (Shown 'Cancel') -and -not (Shown 'Move out of RAM now')) ''
    Check 'the status line holds the question' ($d.Map['status'] -match 'Only .+ of paged pool is in RAM\. Moving now mostly pushes programs'' memory out, and they take it back within minutes\. Move anyway\?$') $d.Map['status']
    [void](Save-Capture $script:pw 'schedule_ask')
    [void](Press 'Cancel' 1500)
    $d = D
    Check 'Cancel: nothing moves, the button is back and the status line says Cancelled' ((Newest) -eq $n0 -and (Shown 'Move out of RAM now') -and -not (Shown 'Move anyway') -and $d.Map['status'] -match 'Cancelled\. Nothing was changed\.$') $d.Map['status']
    [void](Press 'Move out of RAM now' 800)
    [void](Press 'Move anyway' 300)
    $e = Wait-Entry $n0 'hand' 25
    Check 'Move anyway: the move runs' ($e -and $e.Result -eq 'moved') (Newest)
    Start-Sleep -Seconds 6
} else { Skip ("asking first: {0:N0} MB of paged pool is in RAM, not below the 8 GB limit" -f (InRamMB)) }
$n0 = Newest; Run-AsTrigger; $e = Wait-Entry $n0 'auto' 20
Check 'limit 8 GB: the scheduled run is skipped as "low"' ($e -and $e.Result -eq 'low' -and $e.LimitMB -eq 8192 -and $e.After -eq $e.Before -and $e.Status -eq '00000000') (Newest)
Start-Sleep -Seconds 6
$d = D
Check 'Recent runs explains the skip' (@($d.Text | Where-Object { $_ -eq 'Scheduled' }).Count -ge 1 -and @($d.Text | Where-Object { $_ -match '^Skipped: only .+ of paged pool was in RAM \(limit 8\.00 GB\)\.$' }).Count -ge 1) ''
[void](Press 'Never skip'); [void](Press 'Skip while something is full screen')
Set-ItemProperty $script:TestKey -Name FakeFullScreen -Value 1 -Type DWord
Start-Sleep -Milliseconds 1100; $n0 = Newest; Run-AsTrigger; $e = Wait-Entry $n0 'auto' 20
Check 'something full screen: the scheduled run is skipped as "fullscreen"' ($e -and $e.Result -eq 'fullscreen') (Newest)
Set-ItemProperty $script:TestKey -Name FakeFullScreen -Value 0 -Type DWord
Start-Sleep -Milliseconds 1100; $n0 = Newest; Run-AsTrigger; $e = Wait-Entry $n0 'auto' 20
Check 'nothing in the way: the scheduled run moves memory' ($e -and $e.Result -eq 'moved' -and $e.Status -eq '00000000') (Newest)
Start-Sleep -Seconds 6
$d = D
# The list shows as many rows as fit the window; the newest is first.
$rows = @($d.Text | Where-Object { $_ -eq 'Scheduled' -or $_ -eq 'By hand' }).Count
$what = @($d.Text | Where-Object { $_ -match '^(Moved .+ of paged pool out of RAM \(.+\)\.|Ran, but there was nothing more to move \(.+\)\.|Skipped: .+|Windows refused the request .+)$' })
$wantRows = [math]::Min(3, $rows)
$okRows = ($rows -ge 1) -and ($what.Count -ge $rows) -and ($what[0] -match '^(Moved|Ran, but)') -and ($rows -lt 2 -or $what[1] -eq 'Skipped: something was full screen.') -and ($rows -lt 3 -or $what[2] -match '^Skipped: only ')
Check "Recent runs shows the newest runs first ($rows rows fit)" $okRows (($what | Select-Object -First 3) -join ' | ')
[void](Save-Capture $script:pw 'schedule_log')
[void](Press 'Monitor' 1500)
$d = D
if ($d.Map['bill_visible'] -eq 'True') { Check 'the Monitor view names the last run and the schedule' (@($d.Text | Where-Object { $_ -match '^Last run today \d\d:\d\d: ' }).Count -ge 1 -and @($d.Text | Where-Object { $_ -match '^Runs by itself every 5 minutes\. Next run today \d\d:\d\d\.$' }).Count -ge 1) (($d.Text | Where-Object { $_ -match '^(Last run|Runs by itself)' }) -join ' | ') }
else { Skip 'the bill pane is hidden at this window width' }
[void](Save-Capture $script:pw 'schedule_monitor')
[void](Press 'Schedule')

if (-not $SkipTriggerWait) {
    Write-Host ("--- waiting for the real trigger at {0:HH:mm:ss} ---" -f $due)
    $wait = ($due - (Get-Date)).TotalSeconds
    if ($wait -gt 420) { Check 'the next run is within reach' $false ("{0:N0} s away" -f $wait) }
    else {
        $nDue = Newest
        if ($wait -gt 0) { Start-Sleep -Seconds ([int]$wait) }
        $e = Wait-Entry $nDue 'auto' 45
        Check 'Windows started the scheduled run on time and it was logged' ($e -and $e.Result -eq 'moved' -and (Near $e.When $due 0.75)) (Newest)
    }
} else { Skip 'not waiting for a real trigger (-SkipTriggerWait)' }

Write-Host '--- switching off ---'
[void](Press 'Run automatically' 300)
$off = Wait-Until { $f = Facts; $f -and $f.Triggers -eq 0 } 20
Start-Sleep -Seconds 2
$f = Facts; $s = S; $d = D
Check 'the task has no triggers and is still there, enabled' ($off -and $f.Enabled) ("triggers={0}" -f $f.Triggers)
Check 'the app reports installed, not active' ($s.Map['installed'] -eq 'True' -and $s.Map['active'] -eq 'False' -and $s.Map['auto_on'] -eq '0') ("active={0} auto_on={1}" -f $s.Map['active'], $s.Map['auto_on'])
Check 'the switch is off and the status line says so' (-not (Test-Chosen $script:pw 'Run automatically') -and $d.Map['status'] -match 'Automatic runs are off\.$') $d.Map['status']
Check 'the run log holds at most 20 entries, each with 9 fields' ($s.Log.Count -le 20 -and @($s.Log | Where-Object { $_.Split('|').Length -ne 9 }).Count -eq 0) ("{0} entries" -f $s.Log.Count)
[void](Save-Capture $script:pw 'schedule_off')
Note-Foreground $script:pw 'the end of the window part'
Note-Activation $script:pw -TestMode
if (-not $KeepOpen) {
    [void](Invoke-PoolWatch @('--test-mode', '--quit') 15000)
    [void](Wait-Until { -not (Get-PoolWatchWindow -TestMode) } 8)
    Write-Host '--- with the window closed ---'
    Start-Sleep -Milliseconds 1100; $n0 = Newest
    $code = Invoke-PoolWatch @('--test-mode', '--auto-request', 'trim')
    $e = Wait-Entry $n0 'hand' 25
    Check 'a run can be asked for with no window open' ($code -eq 0 -and $e -and $e.Result -eq 'moved') (Newest)
}
$f = Facts
Check 'end state: the test task has no triggers' ($f -and $f.Triggers -eq 0) ''
Check-NeverInFront 'the test window never came to the front by itself'
$hl = Join-Path $env:LOCALAPPDATA 'PoolWatch\helper.test.log'
if (Test-Path $hl) { Write-Host 'last lines of the helper log:'; Get-Content $hl -Tail 12 | ForEach-Object { Write-Host "      $_" } } else { Write-Host "      (no helper log at $hl)" }
Complete-Test
