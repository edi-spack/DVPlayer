# Draws DVPlayer.ico (16-256 px) and DVPlayer.png (64 px): a dark rounded tile with a play triangle in an HDR-like colour gradient.
# Run from this folder: powershell -ExecutionPolicy Bypass -File make-icon.ps1 [preview.png]
param([string]$Preview)
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function RoundedRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); $p
}

function Blend([System.Drawing.Color[]]$colors, [float[]]$positions) {
    $b = New-Object System.Drawing.Drawing2D.ColorBlend; $b.Colors = $colors; $b.Positions = $positions; $b
}

function Draw([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.CompositingQuality = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    # Tile: small sizes use the whole square so the shape stays legible.
    $m = if ($s -le 24) { 0.5 } else { $s * 0.04 }
    $tile = RoundedRect $m $m ($s - 2 * $m) ($s - 2 * $m) ([Math]::Max(2, $s * 0.22))
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush ((New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $s, $s),
        [System.Drawing.Color]::FromArgb(255, 34, 30, 62), [System.Drawing.Color]::FromArgb(255, 8, 8, 18))
    $g.FillPath($bg, $tile)

    # A soft colour glow behind the triangle (not at tiny sizes, where it only muddies).
    if ($s -ge 48) {
        $glow = New-Object System.Drawing.Drawing2D.GraphicsPath
        $glow.AddEllipse($s * 0.18, $s * 0.18, $s * 0.66, $s * 0.66)
        $gb = New-Object System.Drawing.Drawing2D.PathGradientBrush $glow
        $gb.CenterColor = [System.Drawing.Color]::FromArgb(110, 160, 70, 255)
        $gb.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 160, 70, 255))
        $g.SetClip($tile); $g.FillPath($gb, $glow); $g.ResetClip()
    }

    # Play triangle with rounded corners, optically centred (a bit right of the middle).
    $cx = $s * 0.535; $cy = $s * 0.5; $h = $s * $(if ($s -le 24) { 0.56 } else { 0.50 }); $w = $h * 0.88
    $pts = @((New-Object System.Drawing.PointF ($cx - $w / 2), ($cy - $h / 2)),
             (New-Object System.Drawing.PointF ($cx + $w / 2), $cy),
             (New-Object System.Drawing.PointF ($cx - $w / 2), ($cy + $h / 2)))
    $tri = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tri.AddPolygon($pts)
    # Cyan at the top corner through violet and pink to warm orange at the bottom corner; the brush reaches past the
    # rounded outline so the gradient never wraps around.
    $pad = $s * 0.06
    $fill = New-Object System.Drawing.Drawing2D.LinearGradientBrush ((New-Object System.Drawing.PointF ($cx - $w / 2 - $pad), ($cy - $h / 2 - $pad)),
        (New-Object System.Drawing.PointF ($cx - $w / 2 + $pad), ($cy + $h / 2 + $pad)), [System.Drawing.Color]::White, [System.Drawing.Color]::White)
    $fill.WrapMode = [System.Drawing.Drawing2D.WrapMode]::TileFlipXY
    $fill.InterpolationColors = Blend @([System.Drawing.Color]::FromArgb(255, 0, 214, 255), [System.Drawing.Color]::FromArgb(255, 140, 92, 255),
                                        [System.Drawing.Color]::FromArgb(255, 255, 62, 165), [System.Drawing.Color]::FromArgb(255, 255, 160, 40)) @(0, 0.36, 0.68, 1)
    $g.FillPath($fill, $tri)
    $pen = New-Object System.Drawing.Pen $fill, ([Math]::Max(1, $s * 0.07))
    $pen.LineJoin = 'Round'
    $g.DrawPath($pen, $tri)

    # A thin light edge on the tile (only where it shows).
    if ($s -ge 32) {
        $edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(60, 255, 255, 255)), ([Math]::Max(1, $s / 128))
        $g.DrawPath($edge, $tile)
    }
    $g.Dispose()
    $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 96, 128, 256
$pngs = foreach ($s in $sizes) {
    $b = Draw $s; $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    if ($Preview) { $b.Save("$Preview-$s.png") }
    if ($s -eq 64) { $b.Save((Join-Path $PSScriptRoot 'DVPlayer.png')) } # shown in the fullscreen title bar
    $b.Dispose(); , $ms.ToArray()
}

# .ico: header, one directory entry per size, then the PNG images.
$out = New-Object System.IO.MemoryStream; $w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $w.Write($p) }
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'DVPlayer.ico'), $out.ToArray())
"DVPlayer.ico: $($sizes -join ', ') px, $($out.Length) bytes"
