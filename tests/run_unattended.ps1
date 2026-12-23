# Runs the tests that need nobody at the keyboard and prints one line per test. About 15 minutes.
# The window tests use a TEST-MODE window outside every display: nothing appears on the screen or
# takes the focus, and your own PoolWatch window and settings are not touched. The token-leak
# workaround is switched off and on a few times and left on (04_workaround.ps1); that setting is
# shared by the whole session, so your own PoolWatch may notify you about it. See each script's
# header for exactly what it touches.
# 05_elevated.ps1, 06_trim_button.ps1 and 08_schedule_live.ps1 need you to approve a permission
# prompt and really move memory out of RAM; run them yourself.
param([string[]]$Only)
# With -File, PowerShell hands "03,04" over as one string: split it.
$Only = @($Only | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$all = '01_readings.ps1', '02_window.ps1', '03_cost.ps1', '04_workaround.ps1', '07_schedule.ps1', '09_tray.ps1'
$results = foreach ($t in $(if ($Only) { $all | Where-Object { $n = $_; $Only | Where-Object { $n -like "$_*" } } } else { $all })) {
    $log = Join-Path $PSScriptRoot ("out\" + [IO.Path]::GetFileNameWithoutExtension($t) + '.log')
    if (-not (Test-Path (Join-Path $PSScriptRoot 'out'))) { [void](New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot 'out')) }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $out = & powershell.exe -NoProfile -STA -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot $t) 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    [IO.File]::WriteAllLines($log, [string[]]$out)
    [pscustomobject]@{ Test = $t; Failed = $code; Passed = @($out | Where-Object { $_ -like 'PASS*' }).Count; Skipped = @($out | Where-Object { $_ -like 'SKIP*' }).Count; Seconds = [math]::Round($sw.Elapsed.TotalSeconds); Log = $log }
    $out | Where-Object { $_ -like 'FAIL*' -or $_ -like 'SKIP*' } | ForEach-Object { Write-Host "  [$t] $_" }
}
$results | Format-Table Test, Passed, Failed, Skipped, Seconds -AutoSize | Out-String | Write-Host
$total = ($results | Measure-Object Failed -Sum).Sum
Write-Host ("{0} checks passed, {1} failed. Full output: {2}" -f ($results | Measure-Object Passed -Sum).Sum, $total, (Join-Path $PSScriptRoot 'out'))
exit $total
