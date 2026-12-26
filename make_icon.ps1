#requires -Version 5.1
# Рисует иконку приложения assets/temp.ico (термометр на тёмной скруглённой плитке).
Add-Type -AssemblyName System.Drawing

$outDir = Join-Path $PSScriptRoot "assets"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$icoPath = Join-Path $outDir "temp.ico"

function New-RoundRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = [float]$size / 256.0
    $g.ScaleTransform($s, $s)

    # фон: тёмная скруглённая плитка
    $bgRect = New-Object System.Drawing.RectangleF(0, 0, 256, 256)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($bgRect,
        [System.Drawing.Color]::FromArgb(255, 32, 32, 44),
        [System.Drawing.Color]::FromArgb(255, 14, 14, 22), 90)
    $bgPath = New-RoundRectPath 10 10 236 236 54
    $g.FillPath($bgBrush, $bgPath)
    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(70, 255, 255, 255), 5)
    $g.DrawPath($borderPen, $bgPath)

    # термометр: трубка
    $tubeRect = New-Object System.Drawing.RectangleF(106, 42, 44, 140)
    $tubePath = New-RoundRectPath 106 42 44 140 22
    $g.FillPath([System.Drawing.Brushes]::White, $tubePath)

    # колба
    $g.FillEllipse([System.Drawing.Brushes]::White, 88, 160, 80, 80)

    # столбик ртути: градиент mint -> yellow -> orange -> red
    $leadRect = New-Object System.Drawing.RectangleF(118, 100, 20, 126)
    $leadBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($leadRect,
        [System.Drawing.Color]::FromArgb(255, 248, 113, 113),
        [System.Drawing.Color]::FromArgb(255, 110, 231, 183), 90)
    $cb = New-Object System.Drawing.Drawing2D.ColorBlend(4)
    $cb.Colors = @(
        [System.Drawing.Color]::FromArgb(255, 248, 113, 113),
        [System.Drawing.Color]::FromArgb(255, 251, 146, 60),
        [System.Drawing.Color]::FromArgb(255, 252, 211, 77),
        [System.Drawing.Color]::FromArgb(255, 110, 231, 183)
    )
    $cb.Positions = @(0.0, 0.28, 0.58, 1.0)
    $leadBrush.set_InterpolationColors($cb)
    $leadPath = New-RoundRectPath 118 92 20 134 10
    $g.FillPath($leadBrush, $leadPath)
    $g.FillEllipse($leadBrush, 102, 174, 52, 52)

    # блик на колбе
    $shineBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(90, 255, 255, 255))
    $g.FillEllipse($shineBrush, 112, 184, 14, 10)

    $g.Dispose()
    $bgBrush.Dispose(); $bgPath.Dispose(); $borderPen.Dispose()
    $leadBrush.Dispose(); $tubePath.Dispose(); $shineBrush.Dispose()
    return $bmp
}

# Готовим PNG-кадры разных размеров и собираем ICO (PNG внутри ICO).
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngs = @()
foreach ($sz in $sizes) {
    $bmp = New-IconBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += ,@($sz, $ms.ToArray())
    $bmp.Dispose(); $ms.Dispose()
}

$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0)            # reserved
$bw.Write([UInt16]1)            # type = icon
$bw.Write([UInt16]$pngs.Count)  # count
$offset = 6 + 16 * $pngs.Count
foreach ($item in $pngs) {
    $sz = [int]$item[0]
    $bytes = [byte[]]$item[1]
    $dim = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$dim)
    $bw.Write([byte]$dim)
    $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$bytes.Length)
    $bw.Write([UInt32]$offset)
    $offset += $bytes.Length
}
foreach ($item in $pngs) { $bw.Write([byte[]]$item[1]) }
$bw.Flush(); $fs.Close()
Write-Host "Saved $icoPath ($([math]::Round((Get-Item $icoPath).Length/1KB,1)) KB)"
