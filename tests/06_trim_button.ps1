# End-to-end test of PoolWatch's own "Move out of RAM" button, in the REAL window (not test mode):
# memory really is moved out of RAM, and everything on the PC feels sluggish for up to a minute.
# If automatic runs have been set up (the scheduled task exists and is current), no permission
# prompt appears; otherwise PoolWatch raises its own prompt: approve it.
# To test the "declined" path instead, run with -ExpectDecline and answer No to the prompt
# (only meaningful while the scheduled task is not set up).
param([int]$WaitForPromptSeconds = 150, [switch]$ExpectDecline)
. "$PSScriptRoot\common.ps1"
$pw = Start-PoolWatchWindow -WarmUpSeconds 20
if (-not $pw) { Write-Host 'FAIL  the PoolWatch window did not appear'; exit 1 }
$h = $pw.MainWindowHandle
[void](Press-Control $pw 'Monitor' 1200)
$btn = Find-Control $pw 'Move out of RAM'
Check 'the button exists, shows and is enabled' ($btn -ne [IntPtr]::Zero -and [Ui]::IsWindowVisible($btn) -and [Ui]::IsWindowEnabled($btn)) ''
if ($btn -eq [IntPtr]::Zero) { Complete-Test }
$st = Get-AutoStatus
$viaTask = ($st.Map['installed'] -eq 'True' -and $st.Map['current'] -eq 'True')
Write-Host ("scheduled task installed and current: {0} -> {1}" -f $viaTask, $(if ($viaTask) { 'no prompt expected' } else { 'a permission prompt will appear' }))
$logBefore = @($st.Log).Count; $newestBefore = if ($logBefore) { $st.Log[0] } else { '' }

$before = Get-MemSnap 'before the move'
Write-Host (Format-MemSnap $before)
[void][Ui]::Click($btn)
Write-Host ("pressed at {0:HH:mm:ss}" -f (Get-Date))
# 2.1 (SPEC section 6): with less paged pool in RAM than the skip limit (1 GB when it is "Never
# skip") the button asks first, and "Move anyway" answers only after 0.5 s.
Start-Sleep -Milliseconds 800
$anyway = Find-Control $pw 'Move anyway'
if ($anyway -ne [IntPtr]::Zero -and [Ui]::IsWindowVisible($anyway)) {
    $d = Get-Describe $pw
    $q = @($d.Text | Where-Object { $_ -match '^Only .+ of paged pool is in RAM\.' }) + @($d.Map['status'] | Where-Object { $_ -match 'Only .+ of paged pool is in RAM\.' })
    Check 'asked first: the question shows' ($q.Count -gt 0) $d.Map['status']
    Check 'asked first: the move button is hidden while asking' (-not [Ui]::IsWindowVisible($btn)) ''
    Write-Host ("asked first ({0}); pressing Move anyway" -f ($q | Select-Object -First 1))
    [void][Ui]::Click($anyway)
    Write-Host ("Move anyway pressed at {0:HH:mm:ss}" -f (Get-Date))
} else { Write-Host 'no question asked (enough paged pool in RAM)' }
Start-Sleep -Milliseconds 1500
Check 'the button is disabled while the move is pending' (-not [Ui]::IsWindowEnabled($btn)) ''
$d = Get-Describe $pw
Check 'the live status says what is happening' ($d.Map['live'] -match '^(Waiting for permission|Moving memory out of RAM)') $d.Map['live']

# A real move shows up as the modified page list growing by gigabytes within a second.
$sw = [Diagnostics.Stopwatch]::StartNew(); $hit = $false
while ($sw.Elapsed.TotalSeconds -lt $WaitForPromptSeconds) {
    $m = (Get-Counter '\Memory\Modified Page List Bytes').CounterSamples[0].CookedValue / 1MB
    if ($m -gt $before.ModifiedMB + 1500) { $hit = $true; break }
    if ($ExpectDecline -and [Ui]::IsWindowEnabled($btn)) { break }
    Start-Sleep -Milliseconds 400
}
if ($ExpectDecline) {
    Start-Sleep -Seconds 2
    $d = Get-Describe $pw
    Check 'declined: nothing was moved' (-not $hit) ''
    Check 'declined: the button is enabled again' ([Ui]::IsWindowEnabled($btn)) ''
    Check 'declined: the status line says Cancelled' ($d.Map['status'] -match 'Cancelled\. Nothing was changed\.$') $d.Map['status']
    [void](Save-Capture $pw 'trim_declined')
    Complete-Test
}
Check 'memory was moved out of RAM' $hit ("after {0:N1} s" -f $sw.Elapsed.TotalSeconds)
if (-not $hit) { [void](Save-Capture $pw 'trim_none'); Complete-Test }
Start-Sleep -Seconds 3;  $a3 = Get-MemSnap '+3 s'; Write-Host (Format-MemSnap $a3)
Start-Sleep -Seconds 9
$d = Get-Describe $pw
[void](Save-Capture $pw 'trim_after_12s')
Check 'the status line reports the move' ($d.Map['status'] -match 'Moved out of RAM\. Paged pool in RAM: .+ Memory in use: .+\.$') $d.Map['status']
$st = Get-AutoStatus
$newest = if (@($st.Log).Count) { $st.Log[0] } else { '' }
Check 'the run log has a new entry of kind "hand", result "moved"' ($newest -ne $newestBefore -and $newest -match '\|hand\|moved\|') $newest
Start-Sleep -Seconds 18; Write-Host (Format-MemSnap (Get-MemSnap '+30 s'))
Start-Sleep -Seconds 30; Write-Host (Format-MemSnap (Get-MemSnap '+60 s'))
[void](Save-Capture $pw 'trim_after_60s')
Check 'working sets dropped by at least half' ($a3.SumWorkingSetsMB -lt $before.SumWorkingSetsMB * 0.5) ("{0:N0} -> {1:N0} MB" -f $before.SumWorkingSetsMB, $a3.SumWorkingSetsMB)
Check 'paged pool in RAM did not grow' ($a3.PagedInRamMB -le $before.PagedInRamMB) ("{0:N0} -> {1:N0} MB" -f $before.PagedInRamMB, $a3.PagedInRamMB)
Check 'the button is enabled again' ([Ui]::IsWindowEnabled($btn)) ''
Check 'window is not hung' (-not [Ui]::IsHungAppWindow($h)) ''
Check 'no helper process left behind' (@(Get-Process $script:ProcName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -eq [IntPtr]::Zero }).Count -eq 0) ''
Write-Host '      (trim_after_12s.png should show a "moved" marker on the paged pool graph)'
Complete-Test
