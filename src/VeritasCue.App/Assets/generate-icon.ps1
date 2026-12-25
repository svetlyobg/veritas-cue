#Requires -Version 5.1
<#
.SYNOPSIS
    Generates src/VeritasCue.App/Assets/veritascue.ico from app-icon.svg.
.DESCRIPTION
    Renders sizes 16, 20, 24, 32, 40, 48, 64, 256 into a multi-resolution Windows ICO.
    The 16x16 frame is hand-aligned to whole pixels (3 vertical bars, 2 px wide).
    Sizes 20..256 are rendered directly from app-icon.svg with 4x supersampling.
#>
[CmdletBinding()]
param(
    [string]$SvgPath = (Join-Path $PSScriptRoot 'app-icon.svg'),
    [string]$OutPath = (Join-Path $PSScriptRoot 'veritascue.ico')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

function Convert-HexToColor {
    param([Parameter(Mandatory)][string]$Hex)
    return [System.Drawing.ColorTranslator]::FromHtml($Hex)
}

function New-RoundedRectPath {
    param(
        [float]$X,
        [float]$Y,
        [float]$Width,
        [float]$Height,
        [float]$Rx,
        [float]$Ry
    )
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $rX = [Math]::Min($Rx, $Width / 2.0)
    $rY = [Math]::Min($Ry, $Height / 2.0)
    if ($rX -le 0.01 -or $rY -le 0.01) {
        $path.AddRectangle([System.Drawing.RectangleF]::new($X, $Y, $Width, $Height))
        return $path
    }

    $dX = [float]($rX * 2.0)
    $dY = [float]($rY * 2.0)
    $path.AddArc($X, $Y, $dX, $dY, 180, 90)
    $path.AddArc($X + $Width - $dX, $Y, $dX, $dY, 270, 90)
    $path.AddArc($X + $Width - $dX, $Y + $Height - $dY, $dX, $dY, 0, 90)
    $path.AddArc($X, $Y + $Height - $dY, $dX, $dY, 90, 90)
    $path.CloseFigure()
    return $path
}

function Render-Icon16 {
    param(
        [System.Drawing.Color]$BgColor,
        [System.Drawing.Color]$PrimaryColor,
        [System.Drawing.Color]$AccentColor
    )
    # Hand-aligned 16x16 frame: 3 bars, 2 px wide, whole pixels, 2 px gaps, 3 px outer margins.
    $bmp = [System.Drawing.Bitmap]::new(16, 16, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::None
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Default
        $g.Clear($BgColor)

        $primaryBrush = [System.Drawing.SolidBrush]::new($PrimaryColor)
        $accentBrush = [System.Drawing.SolidBrush]::new($AccentColor)
        try {
            $g.FillRectangle($primaryBrush, 3, 4, 2, 8)
            $g.FillRectangle($primaryBrush, 7, 2, 2, 12)
            $g.FillRectangle($accentBrush, 11, 4, 2, 8)
        }
        finally {
            $primaryBrush.Dispose()
            $accentBrush.Dispose()
        }
    }
    finally {
        $g.Dispose()
    }
    return $bmp
}

function Render-SvgAtSize {
    param(
        [int]$Size,
        [double]$ViewBoxWidth,
        [double]$ViewBoxHeight,
        [object[]]$Rects
    )
    $super = 4
    $hiSize = $Size * $super
    $hiBmp = [System.Drawing.Bitmap]::new($hiSize, $hiSize, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($hiBmp)
        try {
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.Clear([System.Drawing.Color]::Transparent)

            $scaleX = $hiSize / $ViewBoxWidth
            $scaleY = $hiSize / $ViewBoxHeight

            foreach ($r in $Rects) {
                $brush = [System.Drawing.SolidBrush]::new($r.Color)
                try {
                    if ($r.Rx -le 0 -and $r.Ry -le 0) {
                        $g.FillRectangle(
                            $brush,
                            [float]($r.X * $scaleX),
                            [float]($r.Y * $scaleY),
                            [float]($r.W * $scaleX),
                            [float]($r.H * $scaleY))
                    }
                    else {
                        $path = New-RoundedRectPath `
                            -X ([float]($r.X * $scaleX)) `
                            -Y ([float]($r.Y * $scaleY)) `
                            -Width ([float]($r.W * $scaleX)) `
                            -Height ([float]($r.H * $scaleY)) `
                            -Rx ([float]($r.Rx * $scaleX)) `
                            -Ry ([float]($r.Ry * $scaleY))
                        try {
                            $g.FillPath($brush, $path)
                        }
                        finally {
                            $path.Dispose()
                        }
                    }
                }
                finally {
                    $brush.Dispose()
                }
            }
        }
        finally {
            $g.Dispose()
        }

        $outBmp = [System.Drawing.Bitmap]::new($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $gOut = [System.Drawing.Graphics]::FromImage($outBmp)
        try {
            $gOut.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $gOut.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $gOut.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $gOut.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $gOut.DrawImage($hiBmp, 0, 0, $Size, $Size)
        }
        finally {
            $gOut.Dispose()
        }
        return $outBmp
    }
    finally {
        $hiBmp.Dispose()
    }
}

function Convert-BitmapToPngBytes {
    param([System.Drawing.Bitmap]$Bitmap)
    $ms = [System.IO.MemoryStream]::new()
    try {
        $Bitmap.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        return ,([byte[]]$ms.ToArray())
    }
    finally {
        $ms.Dispose()
    }
}

function Convert-BitmapToIcoDibBytes {
    param([System.Drawing.Bitmap]$Bitmap)
    $w = $Bitmap.Width
    $h = $Bitmap.Height
    $andStride = [int]([Math]::Ceiling($w / 32.0) * 4)
    $xorSize = $w * $h * 4
    $andSize = $andStride * $h

    $ms = [System.IO.MemoryStream]::new(40 + $xorSize + $andSize)
    $bw = [System.IO.BinaryWriter]::new($ms)
    try {
        # BITMAPINFOHEADER (40 bytes); height is doubled for XOR + AND masks in ICO format.
        $bw.Write([uint32]40)
        $bw.Write([int32]$w)
        $bw.Write([int32]($h * 2))
        $bw.Write([uint16]1)
        $bw.Write([uint16]32)
        $bw.Write([uint32]0)
        $bw.Write([uint32]($xorSize + $andSize))
        $bw.Write([int32]0)
        $bw.Write([int32]0)
        $bw.Write([uint32]0)
        $bw.Write([uint32]0)

        # Bottom-up BGRA pixel rows
        for ($y = $h - 1; $y -ge 0; $y--) {
            for ($x = 0; $x -lt $w; $x++) {
                $px = $Bitmap.GetPixel($x, $y)
                $bw.Write([byte]$px.B)
                $bw.Write([byte]$px.G)
                $bw.Write([byte]$px.R)
                $bw.Write([byte]$px.A)
            }
        }

        # Bottom-up 1-bpp AND mask (0 = opaque)
        $andRow = [byte[]]::new($andStride)
        for ($y = 0; $y -lt $h; $y++) {
            $bw.Write($andRow)
        }

        $bw.Flush()
        return ,([byte[]]$ms.ToArray())
    }
    finally {
        $bw.Dispose()
        $ms.Dispose()
    }
}

if (-not (Test-Path -LiteralPath $SvgPath)) {
    throw "SVG file not found: $SvgPath"
}

[xml]$svg = Get-Content -LiteralPath $SvgPath -Raw -Encoding UTF8
$vbParts = ($svg.svg.viewBox -split '\s+') | ForEach-Object { [double]::Parse($_, [System.Globalization.CultureInfo]::InvariantCulture) }
$vbW = $vbParts[2]
$vbH = $vbParts[3]

$rects = @()
foreach ($node in $svg.svg.rect) {
    $x = if ($node.HasAttribute('x')) { [double]::Parse($node.GetAttribute('x'), [System.Globalization.CultureInfo]::InvariantCulture) } else { 0.0 }
    $y = if ($node.HasAttribute('y')) { [double]::Parse($node.GetAttribute('y'), [System.Globalization.CultureInfo]::InvariantCulture) } else { 0.0 }
    $w = [double]::Parse($node.GetAttribute('width'), [System.Globalization.CultureInfo]::InvariantCulture)
    $h = [double]::Parse($node.GetAttribute('height'), [System.Globalization.CultureInfo]::InvariantCulture)
    $rx = if ($node.HasAttribute('rx')) { [double]::Parse($node.GetAttribute('rx'), [System.Globalization.CultureInfo]::InvariantCulture) } else { 0.0 }
    $ry = if ($node.HasAttribute('ry')) { [double]::Parse($node.GetAttribute('ry'), [System.Globalization.CultureInfo]::InvariantCulture) } else { 0.0 }
    $color = Convert-HexToColor -Hex $node.GetAttribute('fill')
    $rects += [pscustomobject]@{ X = $x; Y = $y; W = $w; H = $h; Rx = $rx; Ry = $ry; Color = $color }
}

$bgColor = $rects[0].Color
$primaryColor = $rects[1].Color
$accentColor = ($rects | Select-Object -Skip 1 | Where-Object { $_.Color.ToArgb() -ne $primaryColor.ToArgb() } | Select-Object -First 1).Color
if (-not $accentColor) {
    $accentColor = $primaryColor
}

$sizes = @(16, 20, 24, 32, 40, 48, 64, 256)
$entries = @()

foreach ($size in $sizes) {
    $bmp = if ($size -eq 16) {
        Render-Icon16 -BgColor $bgColor -PrimaryColor $primaryColor -AccentColor $accentColor
    }
    else {
        Render-SvgAtSize -Size $size -ViewBoxWidth $vbW -ViewBoxHeight $vbH -Rects $rects
    }

    try {
        $bytes = if ($size -ge 256) {
            Convert-BitmapToPngBytes -Bitmap $bmp
        }
        else {
            Convert-BitmapToIcoDibBytes -Bitmap $bmp
        }
        $entries += [pscustomobject]@{ Size = $size; Bytes = $bytes }
    }
    finally {
        $bmp.Dispose()
    }
}

$outDir = Split-Path -Parent $OutPath
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Path $outDir | Out-Null
}

$fs = [System.IO.File]::Create($OutPath)
$bw = [System.IO.BinaryWriter]::new($fs)
try {
    # ICONDIR header
    $bw.Write([uint16]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]$entries.Count)

    $offset = 6 + (16 * $entries.Count)
    foreach ($entry in $entries) {
        $dim = if ($entry.Size -ge 256) { [byte]0 } else { [byte]$entry.Size }
        $bw.Write($dim)
        $bw.Write($dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]32)
        $bw.Write([uint32]$entry.Bytes.Length)
        $bw.Write([uint32]$offset)
        $offset += $entry.Bytes.Length
    }

    foreach ($entry in $entries) {
        [byte[]]$data = $entry.Bytes
        $bw.Write($data)
    }
    $bw.Flush()
}
finally {
    $bw.Dispose()
    $fs.Dispose()
}

Write-Host "Generated $OutPath ($($entries.Count) frames: $($sizes -join ', '))"
