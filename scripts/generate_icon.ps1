Add-Type -AssemblyName System.Drawing
$sizes = @(16, 32, 48, 64, 256)
$pngList = New-Object System.Collections.Generic.List[byte[]]

foreach ($sz in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap($sz, $sz)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$sz
    $pad = $s * 0.06
    $w = $s - 2 * $pad
    $r = $s * 0.22

    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc($pad, $pad, $r*2, $r*2, 180, 90)
    $path.AddArc($pad + $w - $r*2, $pad, $r*2, $r*2, 270, 90)
    $path.AddArc($pad + $w - $r*2, $pad + $w - $r*2, $r*2, $r*2, 0, 90)
    $path.AddArc($pad, $pad + $w - $r*2, $r*2, $r*2, 90, 90)
    $path.CloseFigure()

    $rect = New-Object System.Drawing.RectangleF($pad, $pad, $w, $w)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, [System.Drawing.Color]::FromArgb(15, 39, 68), [System.Drawing.Color]::FromArgb(16, 163, 127), 45)
    $g.FillPath($brush, $path)

    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(140, 255, 255, 255), [Math]::Max(1, $s * 0.035))
    $g.DrawPath($borderPen, $path)

    $bx = $s * 0.23
    $by = $s * 0.23
    $bw = $s * 0.54
    $bh = $s * 0.42
    $br = $s * 0.12
    $bPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $bPath.AddArc($bx, $by, $br*2, $br*2, 180, 90)
    $bPath.AddArc($bx + $bw - $br*2, $by, $br*2, $br*2, 270, 90)
    $bPath.AddArc($bx + $bw - $br*2, $by + $bh - $br*2, $br*2, $br*2, 0, 90)
    $bPath.AddLine($bx + $bw * 0.45, $by + $bh, $bx + $bw * 0.24, $by + $bh + $s * 0.12)
    $bPath.AddLine($bx + $bw * 0.24, $by + $bh + $s * 0.12, $bx + $bw * 0.26, $by + $bh)
    $bPath.AddArc($bx, $by + $bh - $br*2, $br*2, $br*2, 90, 90)
    $bPath.CloseFigure()

    $bubbleBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(38, 255, 255, 255))
    $g.FillPath($bubbleBrush, $bPath)
    $bubblePen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, [Math]::Max(1.2, $s * 0.055))
    $bubblePen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
    $g.DrawPath($bubblePen, $bPath)

    $arrowPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(167, 243, 208), [Math]::Max(1.3, $s * 0.065))
    $arrowPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $arrowPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $cx = $s * 0.50
    $g.DrawLine($arrowPen, $cx, $s * 0.31, $cx, $s * 0.55)
    $g.DrawLine($arrowPen, $cx - $s * 0.11, $s * 0.45, $cx, $s * 0.55)
    $g.DrawLine($arrowPen, $cx + $s * 0.11, $s * 0.45, $cx, $s * 0.55)

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngList.Add($ms.ToArray())
    $ms.Dispose(); $g.Dispose(); $bmp.Dispose()
}

$outIcon = Join-Path (Split-Path $PSScriptRoot -Parent) "src\app_icon.ico"
New-Item -ItemType Directory -Force -Path (Split-Path $outIcon -Parent) | Out-Null

$fs = [System.IO.File]::Create($outIcon)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$sizes.Count)

$offset = 6 + (16 * $sizes.Count)
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]
    $data = $pngList[$i]
    $bw.Write([byte]($(if ($sz -eq 256) { 0 } else { $sz })))
    $bw.Write([byte]($(if ($sz -eq 256) { 0 } else { $sz })))
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$data.Length)
    $bw.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($data in $pngList) {
    $bw.Write($data)
}
$bw.Close()
$fs.Close()
Write-Host "Generated:" $outIcon
