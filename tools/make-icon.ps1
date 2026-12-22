# Generates Assets\app.ico (the exe + manager tray icon).
# Small sizes are stored as classic 32-bit DIB frames, 256px as PNG.
# Usage: powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing

$out = Join-Path $PSScriptRoot '..\Assets\app.ico'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function New-Frame([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'

    # Dark slate tile with a subtle vertical gradient.
    $rect = New-Object System.Drawing.RectangleF(0.5, 0.5, ($s - 1), ($s - 1))
    $tile = New-RoundedRect 0.5 0.5 ($s - 1) ($s - 1) ($s * 0.22)
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect,
        [System.Drawing.Color]::FromArgb(255, 58, 66, 84), [System.Drawing.Color]::FromArgb(255, 24, 28, 38), 90.0)
    $g.FillPath($grad, $tile)

    # Three stacked "tray slots" on the left, a play arrow on the right.
    $accent = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 86, 182, 255))
    $slotX = $s * 0.18; $slotW = $s * 0.20; $slotH = [Math]::Max(1.6, $s * 0.12)
    foreach ($i in 0..2) {
        $slotY = $s * 0.24 + $i * ($s * 0.20)
        $slot = New-RoundedRect $slotX $slotY $slotW $slotH ([Math]::Min($slotH, $slotW) * 0.35)
        $g.FillPath($accent, $slot)
    }

    $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $pts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(($s * 0.47), ($s * 0.24))),
        (New-Object System.Drawing.PointF(($s * 0.84), ($s * 0.50))),
        (New-Object System.Drawing.PointF(($s * 0.47), ($s * 0.76))))
    $g.FillPolygon($white, $pts)

    $g.Dispose()
    return $bmp
}

function Get-DibBytes([System.Drawing.Bitmap]$bmp) {
    $s = $bmp.Width
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($ms)
    # BITMAPINFOHEADER; height is doubled to account for the AND mask.
    $w.Write([int]40); $w.Write([int]$s); $w.Write([int]($s * 2)); $w.Write([int16]1); $w.Write([int16]32)
    $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0); $w.Write([int]0)
    for ($y = $s - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $s; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A)
        }
    }
    $maskStride = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskStride * $s)))
    $w.Flush()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = foreach ($s in $sizes) {
    $bmp = New-Frame $s
    if ($s -ge 256) {
        $pngStream = New-Object System.IO.MemoryStream
        $bmp.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
        , $pngStream.ToArray()
    } else {
        , (Get-DibBytes $bmp)
    }
    $bmp.Dispose()
}

$fs = [System.IO.File]::Create($out)
$w = New-Object System.IO.BinaryWriter($fs)
$w.Write([int16]0); $w.Write([int16]1); $w.Write([int16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([int16]1); $w.Write([int16]32); $w.Write([int]$images[$i].Length); $w.Write([int]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write([byte[]]$img) }
$w.Close()
Write-Host "Wrote $out"
