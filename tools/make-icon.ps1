# Draws assets/app.ico (16-256 px PNG frames): a white bell on a blue tile. Run once; the .ico is committed.
#   powershell -ExecutionPolicy Bypass -File tools/make-icon.ps1
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot '..\assets\app.ico'
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

function Draw([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 64.0

    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 16 * $s; $x = 2 * $s; $y = 2 * $s; $w = 60 * $s
    $tile.AddArc($x, $y, $r, $r, 180, 90); $tile.AddArc($x + $w - $r, $y, $r, $r, 270, 90)
    $tile.AddArc($x + $w - $r, $y + $w - $r, $r, $r, 0, 90); $tile.AddArc($x, $y + $w - $r, $r, $r, 90, 90)
    $tile.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(37, 99, 235))), $tile)

    $white = [System.Drawing.Brushes]::White
    $bell = New-Object System.Drawing.Drawing2D.GraphicsPath
    $bell.AddArc([single](19 * $s), [single](13 * $s), [single](26 * $s), [single](26 * $s), 180, 180)
    $bell.AddLine([single](45 * $s), [single](26 * $s), [single](46 * $s), [single](39 * $s))
    $bell.AddLine([single](46 * $s), [single](39 * $s), [single](51 * $s), [single](45 * $s))
    $bell.AddLine([single](51 * $s), [single](45 * $s), [single](13 * $s), [single](45 * $s))
    $bell.AddLine([single](13 * $s), [single](45 * $s), [single](18 * $s), [single](39 * $s))
    $bell.AddLine([single](18 * $s), [single](39 * $s), [single](19 * $s), [single](26 * $s))
    $bell.CloseFigure()
    $g.FillPath($white, $bell)
    $g.FillEllipse($white, [single](27 * $s), [single](45 * $s), [single](10 * $s), [single](9 * $s))
    $g.FillEllipse($white, [single](29 * $s), [single](9 * $s), [single](6 * $s), [single](6 * $s))
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$frames = $sizes | ForEach-Object { ,(Draw $_) }
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $frames[$i].Length
    $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz }))); $bw.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$len); $bw.Write([uint32]$offset); $offset += $len
}
foreach ($f in $frames) { $bw.Write($f) }
$bw.Close()
"Wrote $out"
