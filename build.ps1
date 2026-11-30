# Builds PoolWatch.exe with the C# compiler that ships with Windows (C# 5).
# Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 [-Dev]
#   -Dev  builds PoolWatch.dev.exe beside it and leaves a running PoolWatch alone.
# Never stops a process by force and never deletes a file.
param([switch]$Dev)

$ErrorActionPreference = 'Stop'
$root     = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc      = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$ico      = Join-Path $root 'app.ico'
$icoMark  = Join-Path $root 'app.ico.design'
$manifest = Join-Path $root 'app.manifest'
$exe      = Join-Path $root $(if ($Dev) { 'PoolWatch.dev.exe' } else { 'PoolWatch.exe' })
$sources  = @(Get-ChildItem (Join-Path $root 'src') -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName })
if ($sources.Count -eq 0) { throw "No sources found in $(Join-Path $root 'src')" }

# Bump this whenever New-AppIcon draws something different; the icon is then redrawn in place.
$iconDesign = 4

# Multi-size PNG icon: the brand mark of the top bar. A rounded square (corner radius 23%) in
# PoolWatch's teal (#00896f) with a white Bahnschrift bold P, cap height about 56% of the square.
function New-AppIcon([string]$path) {
    Add-Type -AssemblyName System.Drawing
    $sizes = 16, 20, 24, 32, 40, 48, 64, 256
    $family = $null
    try { $family = New-Object System.Drawing.FontFamily 'Bahnschrift' } catch { $family = [System.Drawing.FontFamily]::GenericSansSerif }
    $fill = [System.Drawing.Color]::FromArgb(0x00, 0x89, 0x6f)
    $pngs = foreach ($s in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap $s, $s
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = 'AntiAlias'
        $g.PixelOffsetMode = 'HighQuality'

        $e = [single]$s
        $d = [single]($s * 0.46)
        $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
        $tile.AddArc(0, 0, $d, $d, 180, 90)
        $tile.AddArc($e - $d, 0, $d, $d, 270, 90)
        $tile.AddArc($e - $d, $e - $d, $d, $d, 0, 90)
        $tile.AddArc(0, $e - $d, $d, $d, 90, 90)
        $tile.CloseFigure()
        $g.FillPath((New-Object System.Drawing.SolidBrush $fill), $tile)

        # The P as a path, scaled so its ink is 56% of the square tall, centred on its ink box
        # and nudged a little right of centre, where a P's open bowl makes it look centred.
        # Winding fill: Bahnschrift's outlines overlap where its strokes meet, and the default
        # alternate fill would punch holes there.
        $glyph = New-Object System.Drawing.Drawing2D.GraphicsPath ([System.Drawing.Drawing2D.FillMode]::Winding)
        $glyph.AddString('P', $family, [int][System.Drawing.FontStyle]::Bold, [single]100, (New-Object System.Drawing.PointF 0, 0), [System.Drawing.StringFormat]::GenericTypographic)
        $b = $glyph.GetBounds()
        $k = ($s * 0.56) / $b.Height
        $m = New-Object System.Drawing.Drawing2D.Matrix
        $m.Translate([single]($s / 2.0 + $s * 0.02), [single]($s / 2.0))
        $m.Scale([single]$k, [single]$k)
        $m.Translate([single](-($b.X + $b.Width / 2.0)), [single](-($b.Y + $b.Height / 2.0)))
        $glyph.Transform($m)
        $g.FillPath([System.Drawing.Brushes]::White, $glyph)
        $g.Dispose()

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        , $ms.ToArray()
    }

    # Written over in place (never deleted first).
    $writer = New-Object System.IO.BinaryWriter ([System.IO.File]::Open($path, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write))
    try {
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
            $writer.Write([byte]$dim); $writer.Write([byte]$dim)
            $writer.Write([byte]0); $writer.Write([byte]0)
            $writer.Write([uint16]1); $writer.Write([uint16]32)
            $writer.Write([uint32]$pngs[$i].Length); $writer.Write([uint32]$offset)
            $offset += $pngs[$i].Length
        }
        foreach ($png in $pngs) { $writer.Write([byte[]]$png) }
    }
    finally { $writer.Close() }
}

$haveDesign = 0
if (Test-Path $icoMark) { [void][int]::TryParse(((Get-Content $icoMark -Raw) -replace '\s', ''), [ref]$haveDesign) }
if (-not (Test-Path $ico) -or $haveDesign -lt $iconDesign) {
    New-AppIcon $ico
    Set-Content -Path $icoMark -Value $iconDesign -Encoding ASCII
    "Icon redrawn (design $iconDesign)"
}

if (-not $Dev) {
    # A running copy locks the exe. Ask it to close and wait; if it stays, stop and say so.
    if (Get-Process PoolWatch -ErrorAction SilentlyContinue) {
        if (Test-Path $exe) { Start-Process -FilePath $exe -ArgumentList '--quit' -Wait }
        $deadline = (Get-Date).AddSeconds(5)
        while ((Get-Process PoolWatch -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) { Start-Sleep -Milliseconds 200 }
        if (Get-Process PoolWatch -ErrorAction SilentlyContinue) {
            throw "PoolWatch is still running 5 s after 'PoolWatch.exe --quit' (a --logon or --trim helper may still be working). Close it, then build again."
        }
    }
}

& $csc /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /unsafe /warn:4 `
    "/win32icon:$ico" "/win32manifest:$manifest" "/out:$exe" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Core.dll /r:Microsoft.CSharp.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw "Build failed (csc exit code $LASTEXITCODE)" }
"Built $exe"
