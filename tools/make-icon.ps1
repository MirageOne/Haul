# Draws the Haul icon (a rounded tile with a download arrow) and writes Assets\AppLogo.png and Assets\AppIcon.ico.
#   powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
Add-Type -AssemblyName System.Drawing

$assets = Join-Path $PSScriptRoot "..\src\Haul.App\Assets"
New-Item -ItemType Directory -Force $assets | Out-Null

function New-IconBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 256.0
    $r = 56 * $s
    $rect = New-Object System.Drawing.RectangleF (8 * $s), (8 * $s), (240 * $s), (240 * $s)
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($rect.X, $rect.Y, $r, $r, 180, 90)
    $path.AddArc($rect.Right - $r, $rect.Y, $r, $r, 270, 90)
    $path.AddArc($rect.Right - $r, $rect.Bottom - $r, $r, $r, 0, 90)
    $path.AddArc($rect.X, $rect.Bottom - $r, $r, $r, 90, 90)
    $path.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect,
        ([System.Drawing.Color]::FromArgb(255, 0, 120, 212)),
        ([System.Drawing.Color]::FromArgb(255, 0, 188, 242)), 45.0
    $g.FillPath($brush, $path)

    # Arrow: shaft + head
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $g.FillRectangle($white, (110 * $s), (52 * $s), (36 * $s), (86 * $s))
    $head = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF (68 * $s), (126 * $s)),
        (New-Object System.Drawing.PointF (188 * $s), (126 * $s)),
        (New-Object System.Drawing.PointF (128 * $s), (190 * $s)))
    $g.FillPolygon($white, $head)
    # Tray
    $g.FillRectangle($white, (64 * $s), (200 * $s), (128 * $s), (16 * $s))

    $g.Dispose()
    return $bmp
}

$logo = New-IconBitmap 256
$logo.Save((Join-Path $assets "AppLogo.png"), [System.Drawing.Imaging.ImageFormat]::Png)

# ICO with PNG-compressed frames
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$frames = foreach ($sz in $sizes) {
    $b = New-IconBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $b.Dispose()
    , $ms.ToArray()
}

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$frames[$i].Length); $w.Write([UInt32]$offset)
    $offset += $frames[$i].Length
}
foreach ($f in $frames) { $w.Write($f) }
[System.IO.File]::WriteAllBytes((Join-Path $assets "AppIcon.ico"), $out.ToArray())
Write-Host "Icons written to $assets"

# Browser extension icons
$ext = Join-Path $PSScriptRoot "..\browser-extension\icons"
New-Item -ItemType Directory -Force $ext | Out-Null
foreach ($sz in 16, 32, 48, 128) {
    $b = New-IconBitmap $sz
    $b.Save((Join-Path $ext "icon$sz.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $b.Dispose()
}
Write-Host "Extension icons written to $ext"
