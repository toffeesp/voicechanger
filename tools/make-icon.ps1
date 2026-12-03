# Generates Assets\AppIcon.ico — a gradient rounded-square with an audio
# waveform glyph. Uses System.Drawing (GDI+) and assembles a multi-size ICO
# container with embedded PNGs (supported by Windows Vista+).

Add-Type -AssemblyName System.Drawing

$ErrorActionPreference = 'Stop'

$outDir = Join-Path $PSScriptRoot '..\Assets'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$outPath = Join-Path $outDir 'AppIcon.ico'

$sizes = @(256, 128, 64, 48, 32, 16)

function New-RoundedRectPath {
    param($X, $Y, $W, $H, $R)
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $R * 2
    $p.AddArc($X, $Y, $d, $d, 180, 90)
    $p.AddArc($X + $W - $d, $Y, $d, $d, 270, 90)
    $p.AddArc($X + $W - $d, $Y + $H - $d, $d, $d, 0, 90)
    $p.AddArc($X, $Y + $H - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-IconBitmap {
    param($S)
    $bmp = New-Object System.Drawing.Bitmap($S, $S, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    # gradient background (rounded square)
    $rect = New-Object System.Drawing.Rectangle(0, 0, $S, $S)
    $c1 = [System.Drawing.Color]::FromArgb(255, 124, 108, 255)   # #7C6CFF
    $c2 = [System.Drawing.Color]::FromArgb(255, 79, 143, 255)    # #4F8FFF
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect, $c1, $c2, 45.0)
    $bgPath = New-RoundedRectPath 0 0 $S $S ($S * 0.18)
    $g.FillPath($brush, $bgPath)

    # white waveform bars
    $white = [System.Drawing.Brushes]::White
    $bars = 5
    $barW = $S * 0.085
    $gap = $S * 0.06
    $totalW = ($bars * $barW) + (($bars - 1) * $gap)
    $startX = ($S - $totalW) / 2.0
    $heights = @(0.72, 1.0, 0.5, 0.86, 0.64)  # normalized bar heights
    $maxBarH = $S * 0.5
    for ($i = 0; $i -lt $bars; $i++) {
        $x = $startX + $i * ($barW + $gap)
        $h = $heights[$i] * $maxBarH
        $y = ($S - $h) / 2.0
        $bp = New-RoundedRectPath $x $y $barW $h ($barW / 2.0)
        $g.FillPath($white, $bp)
    }

    $g.Dispose()
    $brush.Dispose()
    $bgPath.Dispose()
    return $bmp
}

# Build PNG blobs + directory entries
$pngs = New-Object System.Collections.Generic.List[object]
foreach ($s in $sizes) {
    $bmp = Draw-IconBitmap $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose()
    $bmp.Dispose()
    $pngs.Add(@{ Size = $s; Bytes = $bytes })
}

# Assemble ICO
$ico = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($ico)
$bw.Write([UInt16]0)            # reserved
$bw.Write([UInt16]1)            # type = icon
$bw.Write([UInt16]$pngs.Count)  # count

$offset = 6 + (16 * $pngs.Count)
foreach ($p in $pngs) {
    $s = $p.Size
    $dim = if ($s -ge 256) { 0 } else { $s }   # 0 => 256
    $bw.Write([Byte]$dim)        # width
    $bw.Write([Byte]$dim)        # height
    $bw.Write([Byte]0)           # color count
    $bw.Write([Byte]0)           # reserved
    $bw.Write([UInt16]1)         # planes
    $bw.Write([UInt16]32)        # bit count
    $bw.Write([UInt32]$p.Bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += $p.Bytes.Length
}
foreach ($p in $pngs) {
    $bw.Write($p.Bytes)
}
$bw.Flush()
[System.IO.File]::WriteAllBytes($outPath, $ico.ToArray())
$bw.Dispose()
$ico.Dispose()

Write-Output "Icon written to $outPath ($((Get-Item $outPath).Length) bytes)"
