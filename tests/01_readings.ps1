# Are PoolWatch's numbers right? Read-only.
#  1. PoolWatch's own self-test.
#  2. poolmon snapshot, "PoolWatch.exe --dump", second poolmon snapshot. Kernel counters only ever
#     rise, so every counter PoolWatch reports must lie between the two poolmon readings.
#  3. Totals against the performance counters read straight after.
. "$PSScriptRoot\common.ps1"
$exe = $script:PoolWatchExe

$selfFile = Join-Path $script:OutDir 'selftest.txt'
$p = Start-Process -FilePath $exe -ArgumentList '--selftest', ('"' + $selfFile + '"') -Wait -PassThru
$lines = if (Test-Path $selfFile) { [IO.File]::ReadAllLines($selfFile) } else { @() }
$bad = @($lines | Where-Object { $_ -notmatch '^PASS ' })
Check 'self-test exits 0 with every line PASS' ($p.ExitCode -eq 0 -and $lines.Count -gt 0 -and $bad.Count -eq 0) ("{0} lines, {1} not PASS" -f $lines.Count, $bad.Count)
$bad | Select-Object -First 10 | ForEach-Object { Write-Host "      $_" }

$dumpFile = Join-Path $script:OutDir 'dump.txt'
$snapA = Read-PoolSnapOrdinal (Save-PoolSnap 'readings_a')
$sw = [Diagnostics.Stopwatch]::StartNew()
$p = Start-Process -FilePath $exe -ArgumentList '--dump', ('"' + $dumpFile + '"') -Wait -PassThru
$snapB = Read-PoolSnapOrdinal (Save-PoolSnap 'readings_b')
$bracketSecs = $sw.Elapsed.TotalSeconds
$names = 'Pool Paged Bytes', 'Pool Paged Resident Bytes', 'Pool Nonpaged Bytes', 'Available MBytes', 'Committed Bytes', 'Commit Limit',
         'Modified Page List Bytes', 'Standby Cache Core Bytes', 'Standby Cache Normal Priority Bytes', 'Standby Cache Reserve Bytes', 'Free & Zero Page List Bytes'
$c = @{}
foreach ($s in (Get-Counter -Counter ($names | ForEach-Object { '\Memory\' + $_ })).CounterSamples) { $c[$s.Path.Substring($s.Path.LastIndexOf('\') + 1)] = [double]$s.CookedValue }
Check 'dump exits 0 and writes its file' ($p.ExitCode -eq 0 -and (Test-Path $dumpFile)) ''

$kv = @{}; $tags = New-Object System.Collections.Hashtable ([System.StringComparer]::Ordinal); $odd = 0
foreach ($line in [IO.File]::ReadAllLines($dumpFile)) {
    if ($line.StartsWith('tag=')) {
        if ($line.Length -gt 11 -and $line[8] -eq '|' -and $line[10] -eq '|') {
            $f = $line.Substring(11).Split('|')
            $key = $line.Substring(4, 4) + '|' + $(if ($line[9] -eq 'P') { 'Paged' } else { 'Nonp' })
            if ($f.Length -eq 4) { $tags[$key] = [pscustomobject]@{ Allocs = [int64]$f[0]; Frees = [int64]$f[1]; Diff = [int64]$f[2]; Bytes = [int64]$f[3] } } else { $odd++ }
        } else { $odd++ }
    } else { $i = $line.IndexOf('='); if ($i -gt 0) { $kv[$line.Substring(0, $i)] = $line.Substring($i + 1) } }
}
Write-Host ("dump: {0} keys, {1} tag lines ({2} unparseable); poolmon rows {3} / {4}" -f $kv.Count, $tags.Count, $odd, $snapA.Count, $snapB.Count)
$wanted = 'poolwatch_dump', 'page_size', 'phys_total_bytes', 'avail_bytes', 'in_use_bytes', 'standby_bytes', 'modified_bytes', 'free_bytes', 'commit_bytes', 'commit_limit_bytes',
          'paged_pool_bytes', 'paged_pool_resident_bytes', 'nonpaged_pool_bytes', 'cpu_total_pct', 'cpu_kernel_pct', 'process_starts_per_sec', 'tokens_held', 'tokens_leaked_per_sec',
          'flt_live_ms', 'resident_available', 'tag_count'
$missingKeys = @($wanted | Where-Object { -not $kv.ContainsKey($_) })
Check 'dump has every documented key' ($missingKeys.Count -eq 0) ($missingKeys -join ', ')
function D([string]$k) { [double]::Parse($kv[$k], [Globalization.CultureInfo]::InvariantCulture) }
function Near([string]$name, [double]$app, [double]$ref, [double]$tolPct) {
    $dev = if ($ref -ne 0) { 100.0 * ($app - $ref) / $ref } else { 0 }
    Check $name ([math]::Abs($dev) -le $tolPct) ("app {0:N0} MB, reference {1:N0} MB, {2:N2}% apart (allowed {3}%)" -f ($app / 1MB), ($ref / 1MB), $dev, $tolPct)
}
Near 'paged pool size'    (D 'paged_pool_bytes')          $c['pool paged bytes'] 1
Near 'paged pool in RAM'  (D 'paged_pool_resident_bytes') $c['pool paged resident bytes'] 3
Near 'non-paged pool'     (D 'nonpaged_pool_bytes')       $c['pool nonpaged bytes'] 1
Near 'commit'             (D 'commit_bytes')              $c['committed bytes'] 1
Near 'commit limit'       (D 'commit_limit_bytes')        $c['commit limit'] 0.1
Near 'available'          (D 'avail_bytes')               ($c['available mbytes'] * 1MB) 2
Near 'standby'            (D 'standby_bytes')             ($c['standby cache core bytes'] + $c['standby cache normal priority bytes'] + $c['standby cache reserve bytes']) 3
Near 'free and zero'      (D 'free_bytes')                $c['free & zero page list bytes'] 10      # these lists move by hundreds of MB a second under load
Near 'physical total'     (D 'phys_total_bytes')          ((Get-CimInstance Win32_OperatingSystem).TotalVisibleMemorySize * 1KB) 0.1
Check 'in use = total - available' ([math]::Abs((D 'in_use_bytes') - ((D 'phys_total_bytes') - (D 'avail_bytes'))) -lt 1MB) ''
Check 'CPU figures are sane' ((D 'cpu_total_pct') -ge 0 -and (D 'cpu_total_pct') -le 100 -and (D 'cpu_kernel_pct') -ge 0 -and (D 'cpu_kernel_pct') -le (D 'cpu_total_pct') + 0.5) ("total {0}, kernel {1}" -f $kv['cpu_total_pct'], $kv['cpu_kernel_pct'])

$compared = 0; $outside = New-Object System.Collections.ArrayList; $inconsistent = 0
foreach ($k in $tags.Keys) {
    $d = $tags[$k]; $a = $snapA[$k]; $b = $snapB[$k]
    if ([uint32](($d.Allocs - $d.Frees) -band 0xFFFFFFFFL) -ne [uint32]$d.Diff) { $inconsistent++ }
    if ($null -eq $a -or $null -eq $b -or $b.Allocs -lt $a.Allocs -or $b.Frees -lt $a.Frees) { continue }
    $compared++
    if ($d.Allocs -lt $a.Allocs -or $d.Allocs -gt $b.Allocs -or $d.Frees -lt $a.Frees -or $d.Frees -gt $b.Frees) { [void]$outside.Add($k) }
}
Check 'objects = allocations - frees for every tag' ($inconsistent -eq 0) "$inconsistent inconsistent"
Check 'every tag counter lies between the two poolmon snapshots' ($outside.Count -eq 0 -and $compared -gt 1000) ("{0} of {1} outside {2}" -f $outside.Count, $compared, (($outside | Select-Object -First 5) -join ', '))
# Only tags that both snapshots show above 1 MB: a tag that appears between them is no fault of the dump.
$missing = @($snapB.Keys | Where-Object { $snapB[$_].Bytes -gt 1MB -and $snapA.ContainsKey($_) -and $snapA[$_].Bytes -gt 1MB -and -not $tags.ContainsKey($_) })
Check 'every poolmon tag over 1 MB is reported' ($missing.Count -eq 0) (($missing | Select-Object -First 6) -join ', ')
$sizeFail = 0
foreach ($e in ($snapB.GetEnumerator() | Where-Object { $snapA.ContainsKey($_.Key) } | Sort-Object { $_.Value.Bytes } -Descending | Select-Object -First 20)) {
    $b = $e.Value; $a = $snapA[$e.Key]; $d = $tags[$e.Key]
    if ($null -eq $d -or $null -eq $a) { $sizeFail++; continue }
    if ($d.Bytes -lt [math]::Min($a.Bytes, $b.Bytes) * 0.995 -or $d.Bytes -gt [math]::Max($a.Bytes, $b.Bytes) * 1.005 -or
        $d.Diff -lt [math]::Min($a.Diff, $b.Diff) * 0.995 - 2 -or $d.Diff -gt [math]::Max($a.Diff, $b.Diff) * 1.005 + 2) { $sizeFail++ }
}
Check 'the 20 largest tags match poolmon within 0.5%' ($sizeFail -eq 0) "$sizeFail differ"
$tok = $tags['Toke|Paged']
Check 'tokens held equals the Toke tag' ($tok -and [int64](D 'tokens_held') -eq $tok.Diff) ("{0} vs {1}" -f $kv['tokens_held'], $tok.Diff)
$rateRef = ($snapB['Proc|Nonp'].Allocs - $snapA['Proc|Nonp'].Allocs) / $bracketSecs
Check 'process starts per second is plausible' ((D 'process_starts_per_sec') -ge 0 -and (D 'process_starts_per_sec') -le [math]::Max(20, $rateRef * 6)) ("app {0:N1}/s; poolmon average {1:N1}/s" -f (D 'process_starts_per_sec'), $rateRef)
Check 'focus timeout equals the live setting' ([uint32](D 'flt_live_ms') -eq [Flt]::Get()) ("{0} vs {1}" -f $kv['flt_live_ms'], [Flt]::Get())
Complete-Test
