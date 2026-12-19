# Generates src/PhoneFiller.App/Assets/app.ico: a music note, an arrow and a phone on a blue rounded square.
# Each size is drawn directly (not downscaled) so small sizes stay crisp. Run: pwsh tools/make-icon.ps1
param([string]$Out = (Join-Path $PSScriptRoot '..\src\PhoneFiller.App\Assets\app.ico'),
      [string]$PreviewPng = $null)

Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-Icon([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $g.ScaleTransform($size / 256.0, $size / 256.0)   # design on a 256 grid
    $small = $size -le 32                              # bolder shapes for tiny sizes

    # Background: rounded square, blue diagonal gradient
    $bg = New-RoundRect 8 8 240 240 52
    $rect = New-Object System.Drawing.RectangleF 8, 8, 240, 240
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(59, 130, 246)), ([System.Drawing.Color]::FromArgb(30, 64, 175)), 45.0
    $g.FillPath($grad, $bg)

    $white = [System.Drawing.Brushes]::White
    $screen = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(30, 58, 138))
    $amber = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(251, 191, 36))

    # Phone (right)
    $px = 146; $py = 44; $pw = 82; $ph = 168
    $g.FillPath($white, (New-RoundRect $px $py $pw $ph 16))
    $g.FillPath($screen, (New-RoundRect ($px + 9) ($py + 18) ($pw - 18) ($ph - 40) 5))
    if (-not $small) {
        $g.FillEllipse($white, ($px + $pw / 2 - 7), ($py + $ph - 17), 14, 10)   # home bar
        # small note on the phone screen
        $g.FillEllipse($amber, 170, 140, 22, 17)
        $g.FillRectangle($amber, 187, 98, 6, 50)
        $g.FillRectangle($amber, 187, 98, 18, 7)
    }

    # Music note (left): eighth note with flag
    $stemW = if ($small) { 16 } else { 12 }
    $g.TranslateTransform(-4, 0)
    $head = New-Object System.Drawing.Drawing2D.GraphicsPath
    $head.AddEllipse(36, 150, 46, 34)
    $m = New-Object System.Drawing.Drawing2D.Matrix
    $m.RotateAt(-22, (New-Object System.Drawing.PointF 59, 167))
    $head.Transform($m)
    $g.FillPath($white, $head)
    $g.FillRectangle($white, (82 - $stemW), 62, $stemW, 104)
    $flag = New-Object System.Drawing.Drawing2D.GraphicsPath
    $flag.AddBezier(80, 62, 84, 88, 118, 92, 112, 128)
    $flag.AddBezier(112, 128, 106, 108, 92, 104, 80, 100)
    $flag.CloseFigure()
    $g.FillPath($white, $flag)
    $g.ResetTransform()
    $g.ScaleTransform($size / 256.0, $size / 256.0)

    # Arrow (amber) from note toward phone
    $arrow = New-Object System.Drawing.Drawing2D.GraphicsPath
    $t = if ($small) { 13 } else { 9 }
    $arrow.AddPolygon([System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF 98, (150 - $t)),
        (New-Object System.Drawing.PointF 118, (150 - $t)),
        (New-Object System.Drawing.PointF 118, 128),
        (New-Object System.Drawing.PointF 142, 150),
        (New-Object System.Drawing.PointF 118, 172),
        (New-Object System.Drawing.PointF 118, (150 + $t)),
        (New-Object System.Drawing.PointF 98, (150 + $t))))
    $g.FillPath($amber, $arrow)

    $g.Dispose()
    return $bmp
}

$sizes = 256, 128, 64, 48, 32, 24, 16
$pngs = foreach ($s in $sizes) {
    $bmp = Draw-Icon $s
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($PreviewPng -and $s -eq 256) { $bmp.Save($PreviewPng, [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
    , $ms.ToArray()
}

# ICO container with PNG-compressed entries (supported since Windows Vista)
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
$fs = [System.IO.File]::Create($Out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($png in $pngs) { $w.Write($png) }
$w.Dispose()
"Wrote $Out ($((Get-Item $Out).Length) bytes)"
