$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$outIco = Join-Path $PSScriptRoot "eve.ico"
$sizes = @(16, 20, 24, 32, 48, 64, 128, 256)
$pngBuffers = @()

function Draw-EFlowBitmap([int]$sz) {
    $bmp = New-Object System.Drawing.Bitmap($sz, $sz, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$sz / 256.0
    $r = [float](56.0 * $s)
    $pad = [float](8.0 * $s)
    $w = [float](240.0 * $s)

    # Rounded squircle path
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2.0
    $path.AddArc($pad, $pad, $d, $d, 180, 90)
    $path.AddArc($pad + $w - $d, $pad, $d, $d, 270, 90)
    $path.AddArc($pad + $w - $d, $pad + $w - $d, $d, $d, 0, 90)
    $path.AddArc($pad, $pad + $w - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $rect = New-Object System.Drawing.RectangleF($pad, $pad, $w, $w)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, [System.Drawing.Color]::FromArgb(255, 30, 48, 52), [System.Drawing.Color]::FromArgb(255, 20, 32, 35), 90.0)
    $g.FillPath($bgBrush, $path)

    if ($sz -ge 24) {
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(42, 255, 255, 255), [math]::Max(1.0, 2.5 * $s))
        $g.DrawPath($pen, $path)
        $pen.Dispose()
    }

    # E / Flow chamfered bars (slightly bolder at <=24px for crisp 16px legibility!)
    $barBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 184, 228, 216))
    $left = if ($sz -le 20) { 52.0 } else { 62.0 }
    $rTop = if ($sz -le 20) { 206.0 } else { 198.0 }
    $rMid = if ($sz -le 20) { 170.0 } else { 164.0 }
    $chm  = if ($sz -le 20) { 22.0 } else { 20.0 }

    $bars = @(
        @(60.0, 96.0, $rTop),
        @(110.0, 146.0, $rMid),
        @(160.0, 196.0, $rTop)
    )
    foreach ($b in $bars) {
        $y1 = [float]($b[0] * $s)
        $y2 = [float]($b[1] * $s)
        $xr = [float]($b[2] * $s)
        $pts = [System.Drawing.PointF[]]@(
            (New-Object System.Drawing.PointF([float]($left * $s), $y1)),
            (New-Object System.Drawing.PointF($xr, $y1)),
            (New-Object System.Drawing.PointF([float]($xr - $chm * $s), $y2)),
            (New-Object System.Drawing.PointF([float]($left * $s), $y2))
        )
        $g.FillPolygon($barBrush, $pts)
    }

    $barBrush.Dispose()
    $bgBrush.Dispose()
    $path.Dispose()
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

foreach ($sz in $sizes) {
    $pngBuffers += ,@($sz, (Draw-EFlowBitmap $sz))
}

# Write standard multi-resolution ICO with embedded PNG frames (16..256px)
$fs = [System.IO.File]::Create($outIco)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([uint16]0) # Reserved
$bw.Write([uint16]1) # Type = ICO
$bw.Write([uint16]$pngBuffers.Count)

$offset = 6 + (16 * $pngBuffers.Count)
foreach ($entry in $pngBuffers) {
    $sz = $entry[0]
    $bytes = $entry[1]
    $bSz = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$bSz)
    $bw.Write([byte]$bSz)
    $bw.Write([byte]0) # Color palette
    $bw.Write([byte]0) # Reserved
    $bw.Write([uint16]1) # Planes
    $bw.Write([uint16]32) # BPP
    $bw.Write([uint32]$bytes.Length)
    $bw.Write([uint32]$offset)
    $offset += $bytes.Length
}
foreach ($entry in $pngBuffers) {
    $bw.Write([byte[]]$entry[1])
}
$bw.Flush()
$bw.Dispose()
$fs.Dispose()
Write-Output ("Generated multi-resolution E / Flow ICO (" + ($sizes -join ",") + " px) at " + $outIco + " (" + [math]::Round((Get-Item $outIco).Length/1KB, 1) + " KB)")
