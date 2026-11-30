# Does the token-leak workaround switch work, and does PoolWatch keep it on (spec section 8)?
# The live setting is one per sign-in session, so what this test can do depends on whether your
# own PoolWatch is running with "Keep it on":
#   - if it is, the test switches the workaround off from outside and checks that your PoolWatch
#     switches it back on within a few seconds and writes that to its log;
#   - if it is not, the test checks the command line (on, off, status), the hard case and the
#     sign-in helper (--logon) the long way, switching the workaround off and on several times.
# Either way a TEST-MODE window (behind your other windows) is used to press the switches, with
# its own settings. The app's own ApplyAtSignIn setting is put back the way it was, and the Run
# key is never touched. End state: workaround ON (timeout 0), test-mode "Keep it on" off.
param([switch]$SkipSignIn, [switch]$KeepOpen)
. "$PSScriptRoot\common.ps1"
function Read-Line([string]$file) { if (Test-Path $file) { ([IO.File]::ReadAllText($file)).Trim() } else { '(no file)' } }
function Out-File-Path([string]$name) { '"' + (Join-Path $script:OutDir $name) + '"' }
function Log-Lines([string]$file) { if (Test-Path $file) { @([IO.File]::ReadAllLines($file)) } else { @() } }
$realLog = Join-Path $env:LOCALAPPDATA 'PoolWatch\workaround.log'
$testLog = Join-Path $env:LOCALAPPDATA 'PoolWatch\workaround.test.log'

$real = [Ui]::FindTop('PoolWatch')
$keeper = $false
if ($real -ne [IntPtr]::Zero) { $rd = Get-DescribeByHandle $real; $keeper = ($rd.Ok -and $rd.Map['flt_keep'] -eq '1') }
Write-Host ("live timeout at start: {0}; your own PoolWatch running: {1}; it keeps the workaround on: {2}; seconds since last input: {3:N0}" -f [Flt]::Get(), ($real -ne [IntPtr]::Zero), $keeper, [Flt]::IdleSeconds())

$code = Invoke-PoolWatch @('--workaround', 'status', (Out-File-Path 'wa_status.txt'))
Check 'status exits 0 and reports the live value' ($code -eq 0 -and (Read-Line (Join-Path $script:OutDir 'wa_status.txt')) -match ('live=' + [Flt]::Get() + '\b')) (Read-Line (Join-Path $script:OutDir 'wa_status.txt'))

if ($keeper) {
    Write-Host '--- your PoolWatch keeps it on: switch it off from outside and watch ---'
    if ([Flt]::Get() -ne 0) { [void](Wait-Until { [Flt]::Get() -eq 0 } 10) }
    Check 'the workaround is on to begin with' ([Flt]::Get() -eq 0) ("live {0}" -f [Flt]::Get())
    $n0 = (Log-Lines $realLog).Count
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $code = Invoke-PoolWatch @('--workaround', 'off', (Out-File-Path 'wa_off.txt'))
    $back = Wait-Until { [Flt]::Get() -eq 0 } 8 100
    Check 'switched off from outside, your PoolWatch switches it back on within 8 s' ($code -eq 0 -and $back) ("{0}; back on after {1:N1} s" -f (Read-Line (Join-Path $script:OutDir 'wa_off.txt')), $sw.Elapsed.TotalSeconds)
    Start-Sleep -Seconds 2
    $new = @(Log-Lines $realLog | Select-Object -Skip $n0)
    Check 'its log says it found the workaround off and set it again' (@($new | Where-Object { $_ -match 'found off' }).Count -ge 1 -and @($new | Where-Object { $_ -match 'set by PoolWatch' }).Count -ge 1) (($new | Select-Object -Last 3) -join ' || ')
    Check 'each log line names the foreground program' (@($new | Where-Object { $_ -notmatch '; foreground: \S' }).Count -eq 0 -and $new.Count -ge 1) ''
    $code = Invoke-PoolWatch @('--workaround', 'on', (Out-File-Path 'wa_on2.txt'))
    Check 'on when already on exits 0' ($code -eq 0 -and [Flt]::Get() -eq 0) (Read-Line (Join-Path $script:OutDir 'wa_on2.txt'))
    Skip 'the long command-line and sign-in checks need the workaround to stay off for a while, which your running PoolWatch (rightly) prevents'
} else {
    $code = Invoke-PoolWatch @('--workaround', 'off', (Out-File-Path 'wa_off.txt'))
    Check 'off exits 0 and leaves a non-zero value' ($code -eq 0 -and [Flt]::Get() -ne 0) (Read-Line (Join-Path $script:OutDir 'wa_off.txt'))
    $code = Invoke-PoolWatch @('--workaround', 'on', (Out-File-Path 'wa_on.txt'))
    Check 'on exits 0 and sets the value to 0' ($code -eq 0 -and [Flt]::Get() -eq 0) (Read-Line (Join-Path $script:OutDir 'wa_on.txt'))
    $code = Invoke-PoolWatch @('--workaround', 'on', (Out-File-Path 'wa_on2.txt'))
    Check 'on when already on still exits 0' ($code -eq 0 -and [Flt]::Get() -eq 0) (Read-Line (Join-Path $script:OutDir 'wa_on2.txt'))

    Write-Host '--- the hard case: Windows'' own sign-in value ---'
    if ([Flt]::TrySet(2147483647)) {
        $refused = -not [Flt]::TrySet(0)
        if (-not $refused) {
            Skip 'Windows accepted a plain background call just now, so the fallback is not needed and cannot be forced'
            [void][Flt]::TrySet(2147483647)
        }
        $code = Invoke-PoolWatch @('--workaround', 'on', (Out-File-Path 'wa_hard.txt'))
        $line = Read-Line (Join-Path $script:OutDir 'wa_hard.txt')
        Check 'on works from Windows'' own value' ($code -eq 0 -and [Flt]::Get() -eq 0) $line
        if ($refused) { Check 'it used the debugged-child fallback' ($line -match 'method=debugged-child') $line }
    } else { Skip 'could not put the timeout at Windows'' own value to set the test up' }
}

Write-Host '--- the switches in the Settings view (test-mode window) ---'
if (-not (Test-Path $script:TestKey)) { [void](New-Item -Path $script:TestKey -Force) }
Set-ItemProperty $script:TestKey -Name ApplyAtSignIn -Value 0 -Type DWord
$pw = Start-PoolWatchWindow -TestMode
if (-not $pw) { Check 'the test-mode window appears' $false '' }
else {
    [void](Press-Control $pw 'Settings' 900)
    Start-Sleep -Seconds 3
    $d = Get-Describe $pw -TestMode
    Check 'the workaround switch shows the live state (on)' ((Test-Chosen $pw 'Token-leak workaround') -and [Flt]::Get() -eq 0 -and $d.Map['flt_live'] -eq '0') ("live {0}, flt_live={1}" -f [Flt]::Get(), $d.Map['flt_live'])
    Check 'its help text says On' (@($d.Text | Where-Object { $_ -like 'On. Windows'' focus timeout is 0*' }).Count -ge 1) ''
    $keep = Find-Control $pw 'Keep it on'
    Check 'there is a "Keep it on" switch, enabled and off, and "Start with Windows" is disabled in test mode' ($keep -ne [IntPtr]::Zero -and [Ui]::IsWindowEnabled($keep) -and -not (Test-Chosen $pw 'Keep it on') -and -not [Ui]::IsWindowEnabled((Find-Control $pw 'Start with Windows'))) ("flt_keep={0}" -f $d.Map['flt_keep'])

    $t0 = (Log-Lines $testLog).Count
    [void](Press-Control $pw 'Keep it on' 1500)
    $d = Get-Describe $pw -TestMode
    Check 'switching "Keep it on" on is saved and reported' ((Test-Chosen $pw 'Keep it on') -and (Get-Setting 'ApplyAtSignIn' -TestMode) -eq 1 -and $d.Map['flt_keep'] -eq '1' -and $d.Map['status'] -match 'PoolWatch will keep the workaround on\.$') $d.Map['status']
    # Switched off from outside: one of the PoolWatch copies that keep it on must put it back.
    $sw = [Diagnostics.Stopwatch]::StartNew()
    [void](Invoke-PoolWatch @('--workaround', 'off'))
    $back = Wait-Until { [Flt]::Get() -eq 0 } 8 100
    Check 'switched off from outside, it is back on within 8 s' $back ("after {0:N1} s" -f $sw.Elapsed.TotalSeconds)
    Start-Sleep -Seconds 2
    $lines = @((Log-Lines $testLog | Select-Object -Skip $t0)) + @(Log-Lines $realLog | Select-Object -Last 6)
    Check 'a PoolWatch log records setting it again' (@($lines | Where-Object { $_ -match 'set by PoolWatch' }).Count -ge 1) ((Log-Lines $testLog | Select-Object -Last 2) -join ' || ')

    # By hand: switching the workaround off also switches "Keep it on" off (in this copy).
    [void](Press-Control $pw 'Token-leak workaround' 1500)
    $d = Get-Describe $pw -TestMode
    Check 'switching the workaround off by hand also switches "Keep it on" off' (-not (Test-Chosen $pw 'Keep it on') -and (Get-Setting 'ApplyAtSignIn' -TestMode) -eq 0 -and $d.Map['status'] -match 'Workaround turned off\. PoolWatch will no longer keep it on\.$') $d.Map['status']
    if ($keeper) {
        # Windows can refuse the change for some seconds while another program takes the foreground;
        # PoolWatch then keeps trying (spec section 8), so allow it up to 90 s and say what happened.
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $back = Wait-Until { [Flt]::Get() -eq 0 } 90 200
        $refused = @(Log-Lines $realLog | Select-Object -Last 12 | Where-Object { $_ -match 'not accepted|waiting' })
        $why = if ($refused.Count) { ' (Windows refused at first: ' + ($refused[-1] -replace '^.*foreground: ', 'foreground ') + ')' } else { '' }
        Check 'your own PoolWatch, which still keeps it on, switched it back on' $back ("after {0:N1} s{1}" -f $sw.Elapsed.TotalSeconds, $why)
    } else {
        Check 'the workaround is off now' ([Flt]::Get() -ne 0) ("live {0}" -f [Flt]::Get())
        [void](Press-Control $pw 'Token-leak workaround' 300)
        $on = Wait-Until { [Flt]::Get() -eq 0 } 40
        Start-Sleep -Milliseconds 1500
        $d = Get-Describe $pw -TestMode
        Check 'pressing the switch again turns the workaround on' ($on -and (Test-Chosen $pw 'Token-leak workaround') -and $d.Map['status'] -match 'Workaround turned on\.$') $d.Map['status']
    }
    Check 'the window is not hung' (-not [Ui]::IsHungAppWindow($pw.MainWindowHandle)) ''
    [void](Save-Capture $pw 'workaround_switch')
    Note-Foreground $pw 'the end of the switch test'
    Note-Activation $pw -TestMode
    Check-NeverInFront
    if (-not $KeepOpen) { [void](Invoke-PoolWatch @('--test-mode', '--quit') 15000) }
}

if (-not $SkipSignIn -and -not $keeper) {
    Write-Host '--- sign-in helper (--logon), switched off: must do nothing ---'
    if (-not (Test-Path $script:RealKey)) { [void](New-Item -Path $script:RealKey) }
    $signInBefore = (Get-ItemProperty $script:RealKey).ApplyAtSignIn
    if ($null -eq $signInBefore) { $signInBefore = 0 }
    Set-ItemProperty $script:RealKey -Name ApplyAtSignIn -Value 0 -Type DWord
    [void](Invoke-PoolWatch @('--workaround', 'off'))
    $before = [Flt]::Get(); $sw = [Diagnostics.Stopwatch]::StartNew()
    $code = Invoke-PoolWatch @('--logon') 150000
    Check 'exits 0 at once and leaves the value alone' ($code -eq 0 -and $sw.Elapsed.TotalSeconds -lt 20 -and [Flt]::Get() -eq $before -and $before -ne 0) ("{0:N1} s, live {1}" -f $sw.Elapsed.TotalSeconds, [Flt]::Get())

    Write-Host '--- sign-in helper, switched on: applies at once and again at 30 s ---'
    Set-ItemProperty $script:RealKey -Name ApplyAtSignIn -Value 1 -Type DWord
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $script:PoolWatchExe -ArgumentList '--logon' -PassThru
    while ($sw.Elapsed.TotalSeconds -lt 25 -and [Flt]::Get() -ne 0) { Start-Sleep -Milliseconds 400 }
    Check 'applies 0 straight away' ([Flt]::Get() -eq 0) ("after {0:N1} s" -f $sw.Elapsed.TotalSeconds)
    Start-Sleep -Seconds 3
    [void](Invoke-PoolWatch @('--workaround', 'off'))          # stand in for something switching it off again
    $changed = [Flt]::Get() -ne 0
    $reapplied = $null
    while ($sw.Elapsed.TotalSeconds -lt 60 -and -not $p.HasExited -and $null -eq $reapplied) { if ([Flt]::Get() -eq 0) { $reapplied = $sw.Elapsed.TotalSeconds } else { Start-Sleep -Seconds 1 } }
    if ($changed) { Check 're-applies at the 30 s check' ($null -ne $reapplied) ("after {0:N1} s" -f $reapplied) }
    else { Skip 'could not switch the workaround off to set this check up' }
    Write-Host '      (the helper keeps checking until 5 minutes after its start and then ends by itself)'
    Set-ItemProperty $script:RealKey -Name ApplyAtSignIn -Value ([int]$signInBefore) -Type DWord
    Write-Host ("      (your own setting was put back: ApplyAtSignIn={0})" -f $signInBefore)
}
Set-ItemProperty $script:TestKey -Name ApplyAtSignIn -Value 0 -Type DWord
if ([Flt]::Get() -ne 0) { [void](Invoke-PoolWatch @('--workaround', 'on')) }
Check 'end state: workaround on' ([Flt]::Get() -eq 0) ("live {0}" -f [Flt]::Get())
Complete-Test
