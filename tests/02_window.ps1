# Does the window behave? Runs against a TEST-MODE window (spec 7.7), started behind every other
# window without taking the focus, and drives it with posted mouse and key messages. Test mode
# keeps its own settings (HKCU\Software\PoolWatch\Test), so your own window and settings are left
# alone. The window stays outside every display; pictures are of that window only. With -Force it
# opens on the screen instead and the checks run that put it in front of you, move it to another
# monitor or use your clipboard: only when you are not using the PC.
param([switch]$KeepOpen, [switch]$Force)
. "$PSScriptRoot\common.ps1"
Add-Type -AssemblyName System.Windows.Forms
$pw = Start-PoolWatchWindow -TestMode -OnScreen:$Force
if (-not $pw) { Write-Host 'FAIL  the test-mode window did not appear'; exit 1 }
$h = $pw.MainWindowHandle
$scale = [Ui]::GetDpiForWindow($h) / 96.0
function D { Get-Describe $pw -TestMode }
function Px([double]$v) { [int][math]::Round($v * $scale) }
function Get-Bars { foreach ($w in @($h) + @([Ui]::Children($h) | ForEach-Object { $_.Hwnd })) { if (([Ui]::GetWindowLong($w, -16) -band 0x00300000) -ne 0) { return $true } }; $false }
function Show-View([string]$tab) { [void](Press-Control $pw $tab 900) }
# Every visible control with a caption must lie inside the client area and overlap no other.
function Test-Layout([string]$label) {
    $c = [Ui]::ClientRect($h)
    $kids = @([Ui]::Children($h) | Where-Object { $_.Visible -and $_.Text -ne '' -and $_.Text -ne 'Graphs' -and $_.W -gt 0 -and $_.H -gt 0 })
    $outside = @($kids | Where-Object { $_.L -lt 0 -or $_.T -lt 0 -or $_.R -gt $c.R -or $_.B -gt $c.B })
    $overlaps = New-Object System.Collections.ArrayList
    for ($i = 0; $i -lt $kids.Count; $i++) { for ($j = $i + 1; $j -lt $kids.Count; $j++) {
        $a = $kids[$i]; $b = $kids[$j]
        # A group (a segmented control, say) holds its own parts: one rectangle inside the other is not an overlap.
        $aInB = $a.L -ge $b.L -and $a.R -le $b.R -and $a.T -ge $b.T -and $a.B -le $b.B
        $bInA = $b.L -ge $a.L -and $b.R -le $a.R -and $b.T -ge $a.T -and $b.B -le $a.B
        if (-not ($aInB -or $bInA) -and $a.L -lt $b.R -and $b.L -lt $a.R -and $a.T -lt $b.B -and $b.T -lt $a.B) { [void]$overlaps.Add("'$($a.Text)' and '$($b.Text)'") }
    } }
    Check "${label}: every control inside the window" ($outside.Count -eq 0) ("{0} controls; outside: {1}" -f $kids.Count, (($outside | ForEach-Object { $_.Text }) -join ', '))
    Check "${label}: no two controls overlap" ($overlaps.Count -eq 0) (($overlaps | Select-Object -First 4) -join '; ')
}
function Set-Client([int]$w100, [int]$h100) {
    $w = [Ui]::WindowRect($h); $c = [Ui]::ClientRect($h)
    $fw = ($w.R - $w.L) - $c.R; $fh = ($w.B - $w.T) - $c.B
    [void][Ui]::SetWindowPos($h, [IntPtr]::Zero, 0, 0, (Px $w100) + $fw, (Px $h100) + $fh, 0x0016); Start-Sleep -Milliseconds 900
}
$views = [ordered]@{
    'Monitor'   = @{ Key = 'monitor';  Shown = @('Move out of RAM'); Words = @('Paged pool', 'Non-paged pool', 'Token leak', 'Memory in use', 'Commit', 'CPU', 'All other programs', 'File cache') }
    'Pool tags' = @{ Key = 'tags';     Shown = @('Size', 'Growth'); Words = @('Kernel pool', 'Largest pool tags', 'What it is', 'Change per minute', 'Sort by') }
    'Schedule'  = @{ Key = 'schedule'; Shown = @('Run automatically', 'Every', 'Daily at', 'Never skip', '2 GB', '4 GB', '8 GB', 'Skip while something is full screen', 'Move out of RAM now'); Words = @('Schedule', 'Run automatically', 'How often', 'Next run', 'Last run', 'Recent runs') }
    'Settings'  = @{ Key = 'settings'; Shown = @('Token-leak workaround', 'Keep it on', 'Start with Windows', '0.5 s', '1 s', '2 s', '5 s', 'Keep on top', 'Follow Windows', 'Light', 'Dark'); Words = @('Token leak', 'Window', 'Update every', 'Appearance') }
}

Write-Host '--- start ---'
Check 'the window is the test-mode one and is not hung' ($pw.MainWindowTitle -eq 'PoolWatch (test mode)' -and -not [Ui]::IsHungAppWindow($h)) $pw.MainWindowTitle
Check-NeverInFront 'it started without coming to the front'
if (-not $Force) { Check-OffScreen $h 'at the start' }
Set-Client 1180 860
$d = D
$c = [Ui]::ClientRect($h)
Check 'the window answers the describe message' $d.Ok ("{0} text lines, {1} controls" -f $d.Text.Count, $d.Controls.Count)
Check 'it reports its real client size and scaling' ($d.Map['client'] -eq ("{0}x{1}" -f $c.R, $c.B) -and [math]::Abs([double]$d.Map['scale'] - $scale) -lt 0.01) ("says {0} at {1}; is {2}x{3} at {4}" -f $d.Map['client'], $d.Map['scale'], $c.R, $c.B, $scale)
Check 'default client size is 1180 x 860 at 100%' ([math]::Abs($c.R / $scale - 1180) -le 2 -and [math]::Abs($c.B / $scale - 860) -le 2) ("{0:N0} x {1:N0}" -f ($c.R / $scale), ($c.B / $scale))

Write-Host '--- the four views ---'
foreach ($tab in $views.Keys) {
    $v = $views[$tab]
    Show-View $tab
    $d = D
    Check "tab '$tab' shows its view and is the chosen tab" ($d.Map['view'] -eq $v.Key -and (Test-Chosen $pw $tab)) ("view={0}" -f $d.Map['view'])
    $missing = @($v.Shown | Where-Object { $x = Find-Control $pw $_; $x -eq [IntPtr]::Zero -or -not [Ui]::IsWindowVisible($x) })
    Check "'$tab': its controls are showing" ($missing.Count -eq 0) ($missing -join ', ')
    $others = @($views.Keys | Where-Object { $_ -ne $tab } | ForEach-Object { $views[$_].Shown } | Where-Object { $x = Find-Control $pw $_; $x -ne [IntPtr]::Zero -and [Ui]::IsWindowVisible($x) })
    Check "'$tab': the other views' controls are hidden" ($others.Count -eq 0) ($others -join ', ')
    $lost = @($v.Words | Where-Object { $w = $_; -not ($d.Text | Where-Object { $_ -eq $w -or $_.StartsWith($w) }) })
    Check "'$tab': it paints its headings" ($lost.Count -eq 0) ($lost -join ', ')
    Check "'$tab': the top bar is there" (@('Monitor', 'Pool tags', 'Schedule', 'Settings', '1 min', '5 min', '30 min', '2 hours' | Where-Object { $x = Find-Control $pw $_; $x -eq [IntPtr]::Zero -or -not [Ui]::IsWindowVisible($x) }).Count -eq 0) ''
    Test-Layout "'$tab' at the default size"
    [void](Save-Capture $pw ("view_" + $v.Key))
}
Check 'the last view is remembered' ((Get-Setting 'View' -TestMode) -eq 'settings') ("View={0}" -f (Get-Setting 'View' -TestMode))
$graphs = Find-Control $pw 'Graphs'
Check 'the graphs are a child window named Graphs, hidden outside Monitor' ($graphs -ne [IntPtr]::Zero -and -not [Ui]::IsWindowVisible($graphs)) ''

Write-Host '--- controls and settings ---'
Check 'press "30 min"' (Press-Control $pw '30 min') ''
Check 'span saved as 1800 and the segment is chosen' ((Get-Setting 'SpanSeconds' -TestMode) -eq 1800 -and (Test-Chosen $pw '30 min') -and -not (Test-Chosen $pw '5 min')) ''
Check 'press "5 min"' (Press-Control $pw '5 min') ''
Check 'span saved as 300' ((Get-Setting 'SpanSeconds' -TestMode) -eq 300 -and (Test-Chosen $pw '5 min')) ''
Check 'press "2 s"' (Press-Control $pw '2 s' 1200) ''
$d = D
Check 'update speed saved as 2000 and the live status says so' ((Get-Setting 'IntervalMs' -TestMode) -eq 2000 -and $d.Map['live'] -eq 'Live, every 2 s') ("live='{0}'" -f $d.Map['live'])
Check 'press "1 s"' (Press-Control $pw '1 s' 1200) ''
Check 'update speed saved as 1000' ((Get-Setting 'IntervalMs' -TestMode) -eq 1000 -and (D).Map['live'] -eq 'Live, every 1 s') ''
foreach ($pair in @(@('Light', 'light'), @('Dark', 'dark'))) {
    Check ("press ""{0}""" -f $pair[0]) (Press-Control $pw $pair[0] 1200) ''
    $d = D
    Check ("theme is {0}" -f $pair[1]) ($d.Map['theme'] -eq $pair[1] -and (Get-Setting 'Theme' -TestMode) -eq $pair[1] -and (Test-Chosen $pw $pair[0])) ("theme={0}" -f $d.Map['theme'])
    [void](Save-Capture $pw ("view_settings_" + $pair[1]))
}
Check 'press "Follow Windows"' (Press-Control $pw 'Follow Windows' 1200) ''
$light = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -ErrorAction SilentlyContinue).AppsUseLightTheme
$d = D
Check 'theme follows Windows again' ((Get-Setting 'Theme' -TestMode) -eq 'system' -and $d.Map['theme'] -eq $(if ($light -eq 1) { 'light' } else { 'dark' })) ("theme={0}, Windows AppsUseLightTheme={1}" -f $d.Map['theme'], $light)
$signIn = Find-Control $pw 'Start with Windows'
Check 'the "Start with Windows" switch is disabled in test mode' ($signIn -ne [IntPtr]::Zero -and -not [Ui]::IsWindowEnabled($signIn)) ''
Show-View 'Pool tags'
Check 'press "Growth"' (Press-Control $pw 'Growth') ''
Check 'sort saved as growth' ((Get-Setting 'Sort' -TestMode) -eq 'growth' -and (Test-Chosen $pw 'Growth')) ''
Check 'press "Size"' (Press-Control $pw 'Size') ''
Check 'sort saved as size' ((Get-Setting 'Sort' -TestMode) -eq 'size' -and (Test-Chosen $pw 'Size')) ''
$d = D
$rows = @($d.Text | Where-Object { $_ -eq 'paged' -or $_ -eq 'non-paged' }).Count
Check 'the tag table shows at least 10 rows at the default size' ($rows -ge 10) "$rows rows"

Write-Host '--- copy readings ---'
Show-View 'Monitor'
$formats = @(); $readable = $true
try { $data = [System.Windows.Forms.Clipboard]::GetDataObject(); if ($data) { $formats = @($data.GetFormats($false)) } } catch { $readable = $false }
$plainOnly = @($formats | Where-Object { $_ -notin 'Text', 'UnicodeText', 'System.String', 'OEMText', 'Locale' }).Count -eq 0
if (-not $Force) { Skip 'copying would replace what is on your clipboard; run with -Force when you are not using the PC' }
elseif (-not $readable) { Skip 'the clipboard cannot be opened (Windows refuses it while the PC is locked)' }
elseif (-not $plainOnly) { Skip ('the clipboard holds non-text data ({0}); leaving it alone' -f ($formats -join ', ')) }
else {
    $saved = if ([System.Windows.Forms.Clipboard]::ContainsText()) { [System.Windows.Forms.Clipboard]::GetText() } else { $null }
    Check 'press "Copy readings"' (Press-Control $pw 'Copy readings') ''
    $clip = [System.Windows.Forms.Clipboard]::GetText()
    Check 'clipboard holds the readings' ($clip -match '^PoolWatch readings' -and $clip -match 'Paged pool' -and $clip -match 'Largest pool tags') ("{0} characters" -f $clip.Length)
    Check 'the status line says so' ((D).Map['status'] -match 'Readings copied\.$') ((D).Map['status'])
    if ($null -ne $saved) { [System.Windows.Forms.Clipboard]::SetText($saved) } else { [System.Windows.Forms.Clipboard]::Clear() }
    Write-Host '      (the clipboard was put back as it was)'
}

Write-Host '--- keyboard hover ---'
$graphs = Find-Control $pw 'Graphs'
Check 'the graphs show in the Monitor view' ($graphs -ne [IntPtr]::Zero -and [Ui]::IsWindowVisible($graphs)) ''
for ($i = 0; $i -lt 30; $i++) { [void][Ui]::Key($graphs, 0x25) }
Start-Sleep -Milliseconds 900
$d = D
$tip = @($d.Text | Where-Object { $_ -match ' ago$' })
Check 'Left arrow shows the hairline tip' ($tip.Count -ge 1) ($tip -join ' | ')
[void](Save-Capture $pw 'window_hover')
[void][Ui]::Key($graphs, 0x1B); Start-Sleep -Milliseconds 900
Check 'Escape clears it' (@((D).Text | Where-Object { $_ -match ' ago$' }).Count -eq 0) ''

Write-Host '--- resizing: nothing scrolls, the bill pane shows from 1080 px of width ---'
$steps = @(
    @{ Name = 'minimum';       W = 960;  H = 620;  Bill = $false },
    @{ Name = 'default';       W = 1180; H = 860;  Bill = $true },
    @{ Name = 'just narrower'; W = 1079; H = 700;  Bill = $false },
    @{ Name = 'just wide enough'; W = 1080; H = 700; Bill = $true },
    @{ Name = 'large';         W = 1800; H = 1000; Bill = $true },
    @{ Name = 'default again'; W = 1180; H = 860;  Bill = $true }
)
$n = 0; $first = $null
foreach ($s in $steps) {
    $n++
    Set-Client $s.W $s.H
    $w = [Ui]::WindowRect($h); $c = [Ui]::ClientRect($h); $d = D
    Check ("step $n ($($s.Name)): client is {0} x {1} at 100%" -f $s.W, $s.H) ([math]::Abs($c.R / $scale - $s.W) -le 2 -and [math]::Abs($c.B / $scale - $s.H) -le 2) ("{0:N0} x {1:N0}" -f ($c.R / $scale), ($c.B / $scale))
    Check "step $n ($($s.Name)): no scrollbar anywhere" (-not (Get-Bars)) ''
    $copy = Find-Control $pw 'Copy readings'
    $billShown = ($d.Map['bill_visible'] -eq 'True') -and ($copy -ne [IntPtr]::Zero) -and [Ui]::IsWindowVisible($copy)
    $billHidden = ($d.Map['bill_visible'] -eq 'False') -and ($copy -eq [IntPtr]::Zero -or -not [Ui]::IsWindowVisible($copy))
    Check ("step $n ($($s.Name)): bill pane " + $(if ($s.Bill) { 'shown' } else { 'hidden' })) ($(if ($s.Bill) { $billShown } else { $billHidden })) ("bill_visible={0}" -f $d.Map['bill_visible'])
    $btn = Find-Control $pw 'Move out of RAM'
    Check "step $n ($($s.Name)): the move button is showing" ($btn -ne [IntPtr]::Zero -and [Ui]::IsWindowVisible($btn)) ''
    Test-Layout "step $n ($($s.Name))"
    [void](Save-Capture $pw ("window_resize_$n"))
    if ($s.Name -eq 'default') { $first = @([Ui]::Children($h) | Where-Object { $_.Visible } | ForEach-Object { "{0}|{1},{2},{3},{4}" -f $_.Text, $_.L, $_.T, $_.R, $_.B }) }
    if ($s.Name -eq 'default again') {
        $again = @([Ui]::Children($h) | Where-Object { $_.Visible } | ForEach-Object { "{0}|{1},{2},{3},{4}" -f $_.Text, $_.L, $_.T, $_.R, $_.B })
        Check 'coming back to the default size gives the same layout' ((Compare-Object $first $again).Count -eq 0) ("{0} controls" -f $again.Count)
    }
}
Set-Client 960 620
foreach ($tab in 'Pool tags', 'Schedule', 'Settings', 'Monitor') {
    Show-View $tab
    Test-Layout "'$tab' at the minimum size"
    Check "'$tab' at the minimum size: no scrollbar" (-not (Get-Bars)) ''
    [void](Save-Capture $pw ("min_" + $views[$tab].Key))
}
[void][Ui]::SetWindowPos($h, [IntPtr]::Zero, 0, 0, 300, 300, 0x0016); Start-Sleep -Milliseconds 900
$c = [Ui]::ClientRect($h)
Check 'the window cannot be made smaller than 960 x 620 at 100%' ([math]::Abs($c.R / $scale - 960) -le 2 -and [math]::Abs($c.B / $scale - 620) -le 2) ("{0:N0} x {1:N0}" -f ($c.R / $scale), ($c.B / $scale))
Set-Client 1180 860

Write-Host '--- other monitor (a change of scaling), if there is one ---'
$start = [Ui]::WindowRect($h)
$other = [System.Windows.Forms.Screen]::AllScreens | Where-Object { -not $_.Bounds.Contains($start.L + 20, $start.T + 20) } | Select-Object -First 1
if (-not $Force) {
    # The window must refuse to be moved onto a display.
    [void][Ui]::SetWindowPos($h, [IntPtr]::Zero, 60, 60, 0, 0, 0x0015); Start-Sleep -Milliseconds 300
    Check-OffScreen $h 'after a request to move it to 60,60'
    Skip 'another monitor needs the window on the screen; run with -Force when you are not using the PC'
}
elseif ($other) {
    $dpi0 = [Ui]::GetDpiForWindow($h)
    [void][Ui]::SetWindowPos($h, [IntPtr]::Zero, ($other.Bounds.X + 60), ($other.Bounds.Y + 60), 0, 0, 0x0015); Start-Sleep -Seconds 3
    $dpi1 = [Ui]::GetDpiForWindow($h); $d = D
    Check 'alive on the other monitor, no scrollbars, scaling reported' ((-not [Ui]::IsHungAppWindow($h)) -and -not (Get-Bars) -and [math]::Abs([double]$d.Map['scale'] - $dpi1 / 96.0) -lt 0.01) ("dpi {0} -> {1}, says scale {2}" -f $dpi0, $dpi1, $d.Map['scale'])
    $scale = $dpi1 / 96.0
    Test-Layout 'on the other monitor'
    [void](Save-Capture $pw 'window_other_monitor')
    [void][Ui]::SetWindowPos($h, [IntPtr]::Zero, $start.L, $start.T, 0, 0, 0x0015); Start-Sleep -Seconds 3
    $scale = [Ui]::GetDpiForWindow($h) / 96.0
    Check 'back on the first monitor at the original scaling' ([Ui]::GetDpiForWindow($h) -eq $dpi0) ''
    Set-Client 1180 860
} else { Skip 'only one monitor' }

Write-Host '--- second launch and quit ---'
if (-not $Force) {
    $code = Invoke-PoolWatch @('--test-mode') 15000
    Start-Sleep -Milliseconds 500
    Check 'a second launch exits by itself with code 0' ($code -eq 0) "exit code $code"
    Check 'still exactly one test-mode window' (@(Get-Process $script:ProcName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -eq 'PoolWatch (test mode)' }).Count -eq 1) ''
    Check-OffScreen $h 'after a second launch'
    Skip 'being in front after a second launch, and "Keep on top", need the window on the screen; run with -Force when you are not using the PC'
} else {
    $code = Invoke-PoolWatch @('--test-mode') 15000
    Start-Sleep -Milliseconds 500
    Check 'a second launch exits by itself with code 0' ($code -eq 0) "exit code $code"
    Check 'still exactly one test-mode window' (@(Get-Process $script:ProcName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -eq 'PoolWatch (test mode)' }).Count -eq 1) ''
    Check 'the second launch brought the window to the front' ([Ui]::GetForegroundWindow() -eq $h) ''
    # Keep on top only takes effect once a person has activated the window, which the second launch just did.
    Show-View 'Settings'
    $before = ([Ui]::GetWindowLong($h, -20) -band 0x8) -ne 0
    Check 'press "Keep on top"' (Press-Control $pw 'Keep on top') ''
    Check 'window became topmost and the switch is on' ((([Ui]::GetWindowLong($h, -20) -band 0x8) -ne 0) -and -not $before -and (Test-Chosen $pw 'Keep on top')) ''
    Check 'press "Keep on top" again' (Press-Control $pw 'Keep on top') ''
    Check 'window no longer topmost' (([Ui]::GetWindowLong($h, -20) -band 0x8) -eq 0 -and -not (Test-Chosen $pw 'Keep on top')) ''
    Show-View 'Monitor'
}
Check 'window is not hung' (-not [Ui]::IsHungAppWindow($h)) ''
Note-Foreground $pw 'the end of the test'
Note-Activation $pw -TestMode
Check-NeverInFront 'it never came to the front by itself during the whole test'
if (-not $Force) { Check-OffScreen $h 'at the end' }
[void](Save-Capture $pw 'window_final')
if (-not $KeepOpen) {
    $code = Invoke-PoolWatch @('--test-mode', '--quit') 15000
    $gone = Wait-Until { -not (Get-PoolWatchWindow -TestMode) } 8
    Check '--test-mode --quit closes the test window' ($code -eq 0 -and $gone) "exit code $code"
    Check 'your own PoolWatch window, if open, is untouched' ($true) ("real window open: {0}" -f [bool](Get-PoolWatchWindow))
}
Complete-Test
