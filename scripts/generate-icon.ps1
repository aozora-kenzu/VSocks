<#
.SYNOPSIS
    Generates Assets/icon.ico (multi-size, GitHub Dark style) and Assets/appicon.png for VSocks.
#>
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

$rootDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$assetsDir = Join-Path $rootDir 'src\VSocks.App\Assets'
New-Item -ItemType Directory -Force -Path $assetsDir | Out-Null

function New-IconBitmap([int]$Size) {
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    # Rounded square background, GitHub Dark panel color with border.
    $radius = [int]($Size * 0.22)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $radius * 2
    $path.AddArc(0, 0, $d, $d, 180, 90)
    $path.AddArc($Size - $d, 0, $d, $d, 270, 90)
    $path.AddArc($Size - $d, $Size - $d, $d, $d, 0, 90)
    $path.AddArc(0, $Size - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    $bg = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 22, 27, 34))
    $g.FillPath($bg, $path)
    $border = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 48, 54, 61), [Math]::Max(1, $Size / 64))
    $g.DrawPath($border, $path)

    # Letter V in accent blue, plus a green dot (alive proxy).
    $fontSize = $Size * 0.58
    $font = New-Object System.Drawing.Font('Segoe UI', $fontSize, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 88, 166, 255))
    $format = New-Object System.Drawing.StringFormat
    $format.Alignment = [System.Drawing.StringAlignment]::Center
    $format.LineAlignment = [System.Drawing.StringAlignment]::Center
    $rect = New-Object System.Drawing.RectangleF(0, (-$Size * 0.04), $Size, $Size)
    $g.DrawString('V', $font, $brush, $rect, $format)

    $dot = [Math]::Max(2, $Size * 0.13)
    $green = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 63, 185, 80))
    $g.FillEllipse($green, ($Size * 0.70), ($Size * 0.68), $dot, $dot)

    $g.Dispose()
    return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngs = @()
foreach ($size in $sizes) {
    $bmp = New-IconBitmap $size
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += , @{ Size = $size; Bytes = $ms.ToArray() }
    if ($size -eq 256) {
        $bmp.Save((Join-Path $assetsDir 'appicon.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    }
    $bmp.Dispose()
    $ms.Dispose()
}

# Write ICO container with PNG-compressed entries.
$icoPath = Join-Path $assetsDir 'icon.ico'
$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$pngs.Count)
$offset = 6 + (16 * $pngs.Count)
foreach ($png in $pngs) {
    $dim = if ($png.Size -ge 256) { 0 } else { $png.Size }
    $bw.Write([byte]$dim)
    $bw.Write([byte]$dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$png.Bytes.Length)
    $bw.Write([uint32]$offset)
    $offset += $png.Bytes.Length
}
foreach ($png in $pngs) { $bw.Write($png.Bytes) }
$bw.Flush()
$bw.Dispose()
$fs.Dispose()

Write-Host "Icon written: $icoPath"
