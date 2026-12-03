# The real thing, with you at the PC: sets up automatic runs in the REAL PoolWatch window and
# checks what cannot be checked without administrator rights.
#   1. Presses "Run automatically". PoolWatch raises ONE permission prompt: approve it.
#   2. Checks the scheduled task Windows now has: its name, that it runs with highest privileges,
#      that it runs the protected copy under Program Files, and its schedule.
#   3. Presses "Move out of RAM now". No prompt should appear this time. Memory really is moved
#      out of RAM, so the PC feels sluggish for up to a minute.
#   4. Starts a run the way the schedule would, to see the skip rule at work.
#   5. Puts automatic runs back the way they were (off, unless they were on or you pass -LeaveOn).
# Nothing is deleted. The task and the copy under Program Files stay; "off" means no triggers.
param([switch]$LeaveOn, [int]$WaitForPromptSeconds = 180)
. "$PSScriptRoot\common.ps1"
function S { Get-AutoStatus }
function Facts { Get-TaskFacts $script:RealTask }
function Newest { $l = @((S).Log); if ($l.Count) { $l[0] } else { '' } }
$copy = Join-Path $env:ProgramFiles 'PoolWatch\PoolWatch.exe'
$pw = Start-PoolWatchWindow -WarmUpSeconds 12
if (-not $pw) { Write-Host 'FAIL  the PoolWatch window did not appear'; exit 1 }
$h = $pw.MainWindowHandle
[void](Press-Control $pw 'Schedule' 1500)
$wasOn = Test-Chosen $pw 'Run automatically'
$s0 = S
Write-Host ("before: installed={0} current={1} active={2} auto_on={3}; schedule {4} {5} min / daily {6}; skip below {7} MB" -f $s0.Map['installed'], $s0.Map['current'], $s0.Map['active'], $s0.Map['auto_on'], $s0.Map['mode'], $s0.Map['every_minutes'], $s0.Map['daily_at'], $s0.Map['skip_below_mb'])

Write-Host '--- 1. switching automatic runs on ---'
if ($wasOn) { Write-Host 'automatic runs are already on; nothing to press' }
else {
    [void][Ui]::Click((Find-Control $pw 'Run automatically'))
    Write-Host ("pressed at {0:HH:mm:ss}. If a permission prompt appears, approve it (waiting up to {1} s)." -f (Get-Date), $WaitForPromptSeconds)
}
$on = Wait-Until { $f = Facts; $f -and $f.Triggers -ge 1 -and $f.Enabled } $WaitForPromptSeconds 1000
Start-Sleep -Seconds 3
$f = Facts; $s = S; $d = Get-Describe $pw
Check 'the task exists and has a trigger' $on ''
if (-not $on) { Write-Host ("status line: {0}" -f $d.Map['status']); [void](Save-Capture $pw 'live_setup_failed'); Complete-Test }
$me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Check 'it runs with highest privileges, as you, only while you are signed in' ($f.RunLevel -eq 1 -and $f.Xml -match [regex]::Escape("<UserId>$me</UserId>") -and $f.Xml -match '<LogonType>InteractiveToken</LogonType>') ("run level {0}" -f $f.RunLevel)
Check 'it runs the protected copy with the right arguments' ($f.Path.Trim('"') -ieq $copy -and $f.Arguments -eq '--task $(Arg0)') ("{0} {1}" -f $f.Path, $f.Arguments)
$same = (Test-Path $copy) -and ((Get-FileHash $copy).Hash -eq (Get-FileHash $script:PoolWatchExe).Hash)
Check 'the protected copy is this build' $same $copy
$acl = try { (Get-Acl $copy).Access | Where-Object { $_.IdentityReference -match 'Users$|Authenticated Users$' -or $_.IdentityReference -match [regex]::Escape($env:USERNAME) } | Where-Object { $_.FileSystemRights -match 'Write|Modify|FullControl' } } catch { $null }
Check 'ordinary programs cannot change the protected copy' (-not $acl) $(if ($acl) { ($acl | ForEach-Object { "$($_.IdentityReference): $($_.FileSystemRights)" }) -join '; ' } else { '' })
Check 'PoolWatch reports installed, current, active' ($s.Map['installed'] -eq 'True' -and $s.Map['current'] -eq 'True' -and $s.Map['active'] -eq 'True' -and $s.Map['auto_on'] -eq '1') ''
Check 'the switch is on and the view shows the next run' ((Test-Chosen $pw 'Run automatically') -and @($d.Text | Where-Object { $_ -match '^(Today|Tomorrow) \d\d:\d\d$' }).Count -ge 1) $d.Map['status']
$refused = $false
try { $f.Task.Enabled = $false; $f.Task.Enabled = $true } catch { $refused = $true }
Check 'a program without administrator rights cannot change the task' $refused ''
[void](Save-Capture $pw 'live_schedule_on')

Write-Host '--- 2. a move by hand: no prompt should appear ---'
$before = Get-MemSnap 'before the move'; Write-Host (Format-MemSnap $before)
$newest0 = Newest
[void][Ui]::Click((Find-Control $pw 'Move out of RAM now'))
# 2.1 (SPEC section 6): with little paged pool in RAM the button asks first; answer after 0.5 s.
Start-Sleep -Milliseconds 800
$anyway = Find-Control $pw 'Move anyway'
if ($anyway -ne [IntPtr]::Zero -and [Ui]::IsWindowVisible($anyway)) { Write-Host 'asked first; pressing Move anyway'; [void][Ui]::Click($anyway) }
$moved = Wait-Until { $n = Newest; $n -ne $newest0 -and $n -match '\|hand\|' } 45 500
$a = Get-MemSnap 'after the move'; Write-Host (Format-MemSnap $a)
$n = Newest
Check 'a "hand" entry appeared in the run log without a prompt' $moved $n
Check 'Windows accepted it (status 00000000, result moved)' ($n -match '\|hand\|moved\|' -and $n -match '\|00000000\|') $n
Check 'working sets dropped by at least half' ($a.SumWorkingSetsMB -lt $before.SumWorkingSetsMB * 0.5) ("{0:N0} -> {1:N0} MB" -f $before.SumWorkingSetsMB, $a.SumWorkingSetsMB)
Start-Sleep -Seconds 8
$d = Get-Describe $pw
Check 'the status line reports the move' ($d.Map['status'] -match 'Moved out of RAM\. Paged pool in RAM: .+ Memory in use: .+\.$') $d.Map['status']
[void](Save-Capture $pw 'live_after_move')

Write-Host '--- 3. a run started the way the schedule starts it ---'
$limit = [int]$s.Map['skip_below_mb']; $inRam = (Get-MemSnap 'now').PagedInRamMB
$newest0 = Newest
[void]$f.Task.Run($null)
$ran = Wait-Until { $n = Newest; $n -ne $newest0 -and $n -match '\|auto\|' } 45 500
$n = Newest
Check 'an "auto" entry appeared in the run log' $ran $n
if ($limit -gt 0 -and $inRam -lt $limit) { Check ("with {0:N0} MB in RAM and a limit of {1:N0} MB it was skipped" -f $inRam, $limit) ($n -match '\|auto\|low\|') $n }
else { Check 'it ran (or was skipped because something is full screen)' ($n -match '\|auto\|(moved|fullscreen)\|') $n }

Write-Host '--- 4. putting things back ---'
if ($wasOn -or $LeaveOn) { Write-Host 'automatic runs are left ON' }
else {
    [void][Ui]::Click((Find-Control $pw 'Run automatically'))
    $off = Wait-Until { $x = Facts; $x -and $x.Triggers -eq 0 } 30 500
    Start-Sleep -Seconds 2
    $d = Get-Describe $pw
    Check 'switched off with no prompt: the task has no triggers and is still there' $off $d.Map['status']
}
$hl = Join-Path $env:LOCALAPPDATA 'PoolWatch\helper.log'
if (Test-Path $hl) { Write-Host 'last lines of the helper log:'; Get-Content $hl -Tail 12 | ForEach-Object { Write-Host "      $_" } }
Complete-Test
