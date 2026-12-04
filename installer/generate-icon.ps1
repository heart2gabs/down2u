Add-Type -AssemblyName System.Drawing

function New-SquirclePath {
    param([float]$x, [float]$y, [float]$w, [float]$h, [float]$r)
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = $r * 2.0
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Create-MultiCornerGradientBrush {
    param([float]$s)
    # Render a silky 2D bilinear gradient texture matching the exact reference flow:
    # Top-Left: Luminous Cyan (#3CEEFF) | Top-Right: Pastel Pink-Lilac (#F2A0FF)
    # Bottom-Left: Electric Blue (#4A7EFF) | Bottom-Right: Soft Violet (#9A66FF)
    $texSize = 128
    $tex = [System.Drawing.Bitmap]::new($texSize, $texSize, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)

    $tl = @(42.0, 244.0, 255.0)   # #2AF4FF Luminous Cyan
    $tr = @(248.0, 162.0, 255.0)  # #F8A2FF Pastel Pink-Lilac
    $bl = @(64.0, 120.0, 255.0)   # #4078FF Electric Sky Blue
    $br = @(154.0, 96.0, 255.0)   # #9A60FF Vivid Soft Violet

    for ($py = 0; $py -lt $texSize; $py++) {
        $v = [double]$py / ($texSize - 1)
        for ($px = 0; $px -lt $texSize; $px++) {
            $u = [double]$px / ($texSize - 1)
            $r = (1 - $u) * (1 - $v) * $tl[0] + $u * (1 - $v) * $tr[0] + (1 - $u) * $v * $bl[0] + $u * $v * $br[0]
            $g = (1 - $u) * (1 - $v) * $tl[1] + $u * (1 - $v) * $tr[1] + (1 - $u) * $v * $bl[1] + $u * $v * $br[1]
            $b = (1 - $u) * (1 - $v) * $tl[2] + $u * (1 - $v) * $tr[2] + (1 - $u) * $v * $bl[2] + $u * $v * $br[2]
            $tex.SetPixel($px, $py, [System.Drawing.Color]::FromArgb(255, [int]$r, [int]$g, [int]$b))
        }
    }

    $brush = [System.Drawing.TextureBrush]::new($tex)
    $scale = $s / [float]$texSize
    $brush.ScaleTransform($scale, $scale)
    $tex.Dispose()
    return $brush
}

function Render-Down2uIconPngBytes {
    param([int]$size)
    # Render at 2x supersampling for ultra-silky anti-aliasing even at 16px and 32px
    $ss = if ($size -lt 128) { $size * 2 } else { $size }
    $hiBmp = [System.Drawing.Bitmap]::new($ss, $ss, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($hiBmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    [float]$s = $ss
    [float]$pad = [Math]::Max(1.0, $s * 0.035)
    [float]$w = $s - ($pad * 2.0)
    [float]$r = $w * 0.255

    # Deep Midnight Navy Obsidian squircle (#0E1020 -> #090A15)
    $bgPath = New-SquirclePath -x $pad -y $pad -w $w -h $w -r $r
    $bgGrad = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
        [System.Drawing.PointF]::new($pad, $pad),
        [System.Drawing.PointF]::new($pad + $w, $pad + $w),
        [System.Drawing.Color]::FromArgb(255, 16, 18, 34),
        [System.Drawing.Color]::FromArgb(255, 9, 10, 22)
    )
    $g.FillPath($bgGrad, $bgPath)

    # Subtle glossy hairline rim
    [float]$rimW = [Math]::Max(1.0, $s * 0.012)
    $rimPen = [System.Drawing.Pen]::new([System.Drawing.Color]::FromArgb(40, 175, 200, 255), $rimW)
    $g.DrawPath($rimPen, $bgPath)

    # Multi-corner silky cyan -> blue -> violet -> pink-lilac gradient brush
    $gradBrush = Create-MultiCornerGradientBrush -s $s
    [float]$strokeW = $s * 0.074
    $pen = [System.Drawing.Pen]::new($gradBrush, $strokeW)
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    [float]$cx = $s * 0.50

    # 1. Open-Bottom Heart Arc with crisp symmetrical negative-space gap before the arrow wings
    $heartPath = [System.Drawing.Drawing2D.GraphicsPath]::new()
    # Left diagonal up to outer-left cheek
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($s * 0.312, $s * 0.592),
        [System.Drawing.PointF]::new($s * 0.252, $s * 0.530),
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.482),
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.398)
    )
    # Left upper lobe to center cleft
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.398),
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.242),
        [System.Drawing.PointF]::new($s * 0.415, $s * 0.212),
        [System.Drawing.PointF]::new($cx, $s * 0.348)
    )
    # Center cleft over right upper lobe to outer-right cheek
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($cx, $s * 0.348),
        [System.Drawing.PointF]::new($s * 0.585, $s * 0.212),
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.242),
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.398)
    )
    # Outer-right cheek down along right diagonal stopping cleanly before the arrow wing
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.398),
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.482),
        [System.Drawing.PointF]::new($s * 0.748, $s * 0.530),
        [System.Drawing.PointF]::new($s * 0.688, $s * 0.592)
    )
    $g.DrawPath($pen, $heartPath)

    # 2. Downward Arrow completing the bottom V-point of the heart with crisp breathing gap
    [float]$shaftTop = $s * 0.480
    [float]$tipY = $s * 0.772
    [float]$wingX = $s * 0.095
    [float]$wingY = $tipY - $wingX

    $g.DrawLine($pen, $cx, $shaftTop, $cx, $tipY)
    $arrowHead = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $arrowHead.AddLines([System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new(($cx - $wingX), $wingY),
        [System.Drawing.PointF]::new($cx, $tipY),
        [System.Drawing.PointF]::new(($cx + $wingX), $wingY)
    ))
    $g.DrawPath($pen, $arrowHead)

    # Downsample cleanly if supersampled
    $finalBmp = if ($ss -ne $size) {
        $small = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $sg = [System.Drawing.Graphics]::FromImage($small)
        $sg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $sg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $sg.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $sg.DrawImage($hiBmp, 0, 0, $size, $size)
        $sg.Dispose()
        $hiBmp.Dispose()
        $small
    } else {
        $hiBmp
    }

    $ms = [System.IO.MemoryStream]::new()
    $finalBmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()

    $ms.Dispose()
    $arrowHead.Dispose()
    $heartPath.Dispose()
    $pen.Dispose()
    $gradBrush.Dispose()
    $rimPen.Dispose()
    $bgGrad.Dispose()
    $bgPath.Dispose()
    $g.Dispose()
    $finalBmp.Dispose()
    return $bytes
}

function Render-Down2uMarkPngBytes {
    param([int]$size)
    # Render ONLY the glowing open-heart + downward arrow mark on a 100% transparent background
    # Tightly framed (~90% fill) so it aligns seamlessly with wordmark + slogan without any dark box
    $ss = if ($size -lt 256) { $size * 2 } else { $size }
    $hiBmp = [System.Drawing.Bitmap]::new($ss, $ss, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($hiBmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    [float]$s = $ss

    # Transform coordinate space so the glyph (originally spanning x:0.16..0.84, y:0.24..0.81)
    # fills ~90% of the transparent square canvas optically centered
    $zoom = 1.36
    $g.TranslateTransform($s * 0.50, $s * 0.50)
    $g.ScaleTransform($zoom, $zoom)
    $g.TranslateTransform(-$s * 0.50, -$s * 0.525)

    $gradBrush = Create-MultiCornerGradientBrush -s $s
    [float]$strokeW = $s * 0.078
    $pen = [System.Drawing.Pen]::new($gradBrush, $strokeW)
    $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $pen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round

    [float]$cx = $s * 0.50

    $heartPath = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($s * 0.312, $s * 0.592),
        [System.Drawing.PointF]::new($s * 0.252, $s * 0.530),
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.482),
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.398)
    )
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.398),
        [System.Drawing.PointF]::new($s * 0.200, $s * 0.242),
        [System.Drawing.PointF]::new($s * 0.415, $s * 0.212),
        [System.Drawing.PointF]::new($cx, $s * 0.348)
    )
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($cx, $s * 0.348),
        [System.Drawing.PointF]::new($s * 0.585, $s * 0.212),
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.242),
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.398)
    )
    $heartPath.AddBezier(
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.398),
        [System.Drawing.PointF]::new($s * 0.800, $s * 0.482),
        [System.Drawing.PointF]::new($s * 0.748, $s * 0.530),
        [System.Drawing.PointF]::new($s * 0.688, $s * 0.592)
    )
    $g.DrawPath($pen, $heartPath)

    [float]$shaftTop = $s * 0.480
    [float]$tipY = $s * 0.772
    [float]$wingX = $s * 0.095
    [float]$wingY = $tipY - $wingX

    $g.DrawLine($pen, $cx, $shaftTop, $cx, $tipY)
    $arrowHead = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $arrowHead.AddLines([System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new(($cx - $wingX), $wingY),
        [System.Drawing.PointF]::new($cx, $tipY),
        [System.Drawing.PointF]::new(($cx + $wingX), $wingY)
    ))
    $g.DrawPath($pen, $arrowHead)

    $finalBmp = if ($ss -ne $size) {
        $small = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $sg = [System.Drawing.Graphics]::FromImage($small)
        $sg.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $sg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
        $sg.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $sg.DrawImage($hiBmp, 0, 0, $size, $size)
        $sg.Dispose()
        $hiBmp.Dispose()
        $small
    } else {
        $hiBmp
    }

    $ms = [System.IO.MemoryStream]::new()
    $finalBmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()

    $ms.Dispose()
    $arrowHead.Dispose()
    $heartPath.Dispose()
    $pen.Dispose()
    $gradBrush.Dispose()
    $g.Dispose()
    $finalBmp.Dispose()
    return $bytes
}

function Convert-BitmapToIcoDibBytes {
    param([System.Drawing.Bitmap]$bmp)
    # Standard Microsoft Windows ICO 32-bit BGRA DIB format (BITMAPINFOHEADER + bottom-up BGRA pixels + 1-bpp AND mask)
    # 100% compatible with Win32 Explorer, WPF, Inno Setup, AND System.Drawing.Icon (System Tray)!
    $w = $bmp.Width
    $h = $bmp.Height
    $andStride = [int](([Math]::Floor(($w + 31) / 32)) * 4)
    $xorSize = $w * $h * 4
    $andSize = $andStride * $h

    $ms = [System.IO.MemoryStream]::new()
    $bw = [System.IO.BinaryWriter]::new($ms)

    # BITMAPINFOHEADER (40 bytes)
    $bw.Write([uint32]40)                 # biSize
    $bw.Write([int32]$w)                  # biWidth
    $bw.Write([int32]($h * 2))            # biHeight (XOR + AND)
    $bw.Write([uint16]1)                  # biPlanes
    $bw.Write([uint16]32)                 # biBitCount
    $bw.Write([uint32]0)                  # biCompression (BI_RGB)
    $bw.Write([uint32]($xorSize + $andSize)) # biSizeImage
    $bw.Write([int32]0)                   # biXPelsPerMeter
    $bw.Write([int32]0)                   # biYPelsPerMeter
    $bw.Write([uint32]0)                  # biClrUsed
    $bw.Write([uint32]0)                  # biClrImportant

    # Bottom-up BGRA XOR bitmap
    for ($y = $h - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $y)
            $bw.Write([byte]$c.B)
            $bw.Write([byte]$c.G)
            $bw.Write([byte]$c.R)
            $bw.Write([byte]$c.A)
        }
    }

    # Bottom-up 1-bpp AND mask (1 = transparent where alpha == 0, 0 = opaque)
    $andRow = New-Object byte[] $andStride
    for ($y = $h - 1; $y -ge 0; $y--) {
        [Array]::Clear($andRow, 0, $andStride)
        for ($x = 0; $x -lt $w; $x++) {
            $c = $bmp.GetPixel($x, $y)
            if ($c.A -eq 0) {
                $byteIdx = [int][Math]::Floor($x / 8)
                $bitIdx = 7 - ($x % 8)
                $andRow[$byteIdx] = $andRow[$byteIdx] -bor (1 -shl $bitIdx)
            }
        }
        $bw.Write($andRow)
    }

    $bw.Flush()
    $bytes = $ms.ToArray()
    $bw.Dispose()
    $ms.Dispose()
    return $bytes
}

function Render-Down2uIconEntryBytes {
    param([int]$size, [bool]$asPng)
    $pngBytes = Render-Down2uIconPngBytes -size $size
    if ($asPng) {
        return $pngBytes
    }
    $ms = [System.IO.MemoryStream]::new($pngBytes)
    $bmp = [System.Drawing.Bitmap]::new($ms)
    try {
        return Convert-BitmapToIcoDibBytes -bmp $bmp
    } finally {
        $bmp.Dispose()
        $ms.Dispose()
    }
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$images = @()
foreach ($sz in $sizes) {
    # Per Microsoft ICO spec: 32-bit DIB BMP for <=128px (fixes System.Drawing.Icon & legacy Shell), PNG for 256px
    $usePng = ($sz -ge 256)
    $images += ,@($sz, (Render-Down2uIconEntryBytes -size $sz -asPng $usePng))
}

$Root = Split-Path -Parent $PSScriptRoot
$appAssetsDir = Join-Path $Root "src\UniversalVideoDownloader.App\Assets"
$rootAssetsDir = Join-Path $Root "assets"
New-Item -ItemType Directory -Force -Path $appAssetsDir, $rootAssetsDir | Out-Null

# Save crisp 256px and 512px PNG assets for UI & branding (framed squircle + frameless transparent mark)
$png256 = Render-Down2uIconPngBytes -size 256
[System.IO.File]::WriteAllBytes("$rootAssetsDir\app-icon-256.png", $png256)
[System.IO.File]::WriteAllBytes("$appAssetsDir\logo.png", $png256)
[System.IO.File]::WriteAllBytes("$rootAssetsDir\app-icon-512.png", (Render-Down2uIconPngBytes -size 512))
$markBytes = Render-Down2uMarkPngBytes -size 256
[System.IO.File]::WriteAllBytes("$appAssetsDir\logo-mark.png", $markBytes)
[System.IO.File]::WriteAllBytes("$rootAssetsDir\logo-mark-256.png", $markBytes)

# Build valid multi-resolution Windows ICO
$icoPath = "$appAssetsDir\app.ico"
$fs = [System.IO.File]::Create($icoPath)
$bw = [System.IO.BinaryWriter]::new($fs)

$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$images.Count)

$offset = 6 + (16 * $images.Count)
foreach ($img in $images) {
    $sz = [int]$img[0]
    $data = [byte[]]$img[1]
    $dim = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
    $bw.Write($dim)
    $bw.Write($dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$data.Length)
    $bw.Write([uint32]$offset)
    $offset += $data.Length
}

foreach ($img in $images) {
    $bw.Write([byte[]]$img[1])
}

$bw.Flush()
$bw.Dispose()
$fs.Dispose()

Copy-Item $icoPath "$rootAssetsDir\app.ico" -Force
Write-Output "Generated crisp down2u open-heart arrow icon at $icoPath ($((Get-Item $icoPath).Length) bytes)"
