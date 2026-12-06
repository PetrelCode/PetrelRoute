# 生成多尺寸 app.ico
#   16~128 用传统 DIB(32bpp BGRA) 条目，兼容性最好
#   256 用 PNG 条目（Windows Vista+ 支持）
# 图形：琥珀圆角底 + 分流符号（主干分成两条支路，上支实心、下支淡出）
#Requires -Version 5.1
param(
    [string]$OutFile = (Join-Path $PSScriptRoot '..\assets\app.ico')
)

Add-Type -AssemblyName System.Drawing

$dibSizes = @(16, 24, 32, 48, 64, 128)
$pngSizes = @(256)

$amberTop = [System.Drawing.Color]::FromArgb(242, 173, 74)
$amberBottom = [System.Drawing.Color]::FromArgb(196, 112, 24)
$glyph = [System.Drawing.Color]::FromArgb(17, 21, 19)
$glyphFaint = [System.Drawing.Color]::FromArgb(110, 17, 21, 19)

function New-MarkBitmap {
    param([int]$Size)

    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # 圆角底
    $rect = New-Object System.Drawing.Rectangle(0, 0, $Size, $Size)
    $r = [math]::Max(2.0, $Size * 0.24)
    $d = $r * 2
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $d, $d, 180, 90)
    $path.AddArc($Size - $d, 0, $d, $d, 270, 90)
    $path.AddArc($Size - $d, $Size - $d, $d, $d, 0, 90)
    $path.AddArc(0, $Size - $d, $d, $d, 90, 90)
    $path.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($rect, $amberTop, $amberBottom, 60.0)
    $g.FillPath($brush, $path)

    # 分流符号
    $penW = [math]::Max(1.4, $Size * 0.108)
    $penMain = New-Object System.Drawing.Pen($glyph, $penW)
    $penMain.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $penMain.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $penFaint = New-Object System.Drawing.Pen($glyphFaint, $penW)
    $penFaint.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $penFaint.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

    $ax = $Size * 0.235; $ay = $Size * 0.5
    $jx = $Size * 0.5;   $jy = $Size * 0.5
    $ux = $Size * 0.775; $uy = $Size * 0.285
    $dx = $Size * 0.775; $dy = $Size * 0.715

    $g.DrawLine($penMain, [float]$ax, [float]$ay, [float]$jx, [float]$jy)
    $g.DrawLine($penMain, [float]$jx, [float]$jy, [float]$ux, [float]$uy)
    $g.DrawLine($penFaint, [float]$jx, [float]$jy, [float]$dx, [float]$dy)

    $penMain.Dispose(); $penFaint.Dispose(); $brush.Dispose(); $path.Dispose(); $g.Dispose()
    return $bmp
}

function New-WizardImage {
    param([int]$Size)

    # 四周留白，使标记在向导右上角只占画布约 45%：
    # 安装向导的画布约 71px（125% DPI），45% ≈ 32px，正好与卸载器图标区（32px）一样大
    $pad = [int][math]::Round($Size * 0.275)
    $inner = $Size - $pad * 2

    $canvas = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($canvas)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $mark = New-MarkBitmap -Size $inner
    $g.DrawImage($mark, $pad, $pad, $inner, $inner)

    $mark.Dispose(); $g.Dispose()
    return $canvas
}

function ConvertTo-DibPayload {
    param([System.Drawing.Bitmap]$Bmp)

    $size = $Bmp.Width
    $rect = New-Object System.Drawing.Rectangle(0, 0, $size, $size)
    $lock = $Bmp.LockBits($rect,
        [System.Drawing.Imaging.ImageLockMode]::ReadOnly,
        [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $stride = $lock.Stride
    $buf = New-Object byte[] ($stride * $size)
    [System.Runtime.InteropServices.Marshal]::Copy($lock.Scan0, $buf, 0, $buf.Length)
    $Bmp.UnlockBits($lock)

    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter($ms)

    # BITMAPINFOHEADER（高度写两倍：XOR + AND）
    $bw.Write([uint32]40)
    $bw.Write([int32]$size)
    $bw.Write([int32]($size * 2))
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]0)
    $bw.Write([uint32]($size * $size * 4))
    $bw.Write([int32]0)
    $bw.Write([int32]0)
    $bw.Write([uint32]0)
    $bw.Write([uint32]0)

    # 像素自下而上
    $rowBytes = $size * 4
    for ($y = $size - 1; $y -ge 0; $y--) { $bw.Write($buf, $y * $stride, $rowBytes) }

    # AND 掩码（32bpp 用不到，全 0 即可，但必须存在且按 4 字节对齐）
    $maskStride = [math]::Floor(($size + 31) / 32) * 4
    $mask = New-Object byte[] ($maskStride * $size)
    $bw.Write($mask, 0, $mask.Length)

    $bw.Flush()
    $out = $ms.ToArray()
    $bw.Dispose(); $ms.Dispose()
    return , $out
}

function Save-IcoFile {
    param([string]$Path, [scriptblock]$Renderer)

    $entries = @()

    foreach ($size in $dibSizes) {
        $bmp = & $Renderer $size
        $payload = ConvertTo-DibPayload -Bmp $bmp
        $bmp.Dispose()
        $entries += , @{ Size = $size; Data = $payload }
    }

    foreach ($size in $pngSizes) {
        $bmp = & $Renderer $size
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        $entries += , @{ Size = $size; Data = $ms.ToArray() }
        $ms.Dispose()
    }

    $fs = [System.IO.File]::Create($Path)
    $bw = New-Object System.IO.BinaryWriter($fs)

    $bw.Write([uint16]0)             # reserved
    $bw.Write([uint16]1)             # type = icon
    $bw.Write([uint16]$entries.Count)

    $offset = 6 + 16 * $entries.Count
    foreach ($e in $entries) {
        $dim = if ($e.Size -ge 256) { 0 } else { $e.Size }
        $bw.Write([byte]$dim)
        $bw.Write([byte]$dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([uint16]1)
        $bw.Write([uint16]32)
        $bw.Write([uint32]$e.Data.Length)
        $bw.Write([uint32]$offset)
        $offset += $e.Data.Length
    }

    foreach ($e in $entries) { $bw.Write($e.Data) }

    $bw.Flush(); $bw.Dispose(); $fs.Dispose()

    Write-Host "已生成 $Path ($([math]::Round((Get-Item $Path).Length / 1KB, 1)) KB, $($entries.Count) 个尺寸)"
}

# ---------- 程序图标（图形撑满画布） ----------
$dir = Split-Path $OutFile -Parent
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }

Save-IcoFile -Path $OutFile -Renderer { param($s) New-MarkBitmap -Size $s }

# ---------- 安装向导右上角小图（55/110/165 三档 DPI） ----------
foreach ($spec in @(
    @{ Size = 55;  Name = 'wizard-small.png' },
    @{ Size = 110; Name = 'wizard-small-2x.png' },
    @{ Size = 165; Name = 'wizard-small-3x.png' }
)) {
    $bmp = New-WizardImage -Size $spec.Size
    $target = Join-Path $dir $spec.Name
    $bmp.Save($target, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "已生成 $target"
}

# ---------- 安装向导左侧大图（164x314 基准，按 100/200/300% 各出一版） ----------

function Measure-TrackedText {
    param($G, [string]$Text, [System.Drawing.Font]$Font, [float]$Tracking)

    $fmt = [System.Drawing.StringFormat]::GenericTypographic
    $pt = New-Object System.Drawing.PointF(0, 0)
    $w = 0.0
    foreach ($ch in $Text.ToCharArray()) {
        $w += $G.MeasureString([string]$ch, $Font, $pt, $fmt).Width + $Tracking
    }
    if ($Text.Length -gt 0) { $w -= $Tracking }
    return $w
}

function Draw-TrackedText {
    param($G, [string]$Text, [System.Drawing.Font]$Font, [System.Drawing.Brush]$Brush, [float]$X, [float]$Y, [float]$Tracking)

    $fmt = [System.Drawing.StringFormat]::GenericTypographic
    $pt = New-Object System.Drawing.PointF(0, 0)
    $cx = $X
    foreach ($ch in $Text.ToCharArray()) {
        $G.DrawString([string]$ch, $Font, $Brush, $cx, $Y, $fmt)
        $cx += $G.MeasureString([string]$ch, $Font, $pt, $fmt).Width + $Tracking
    }
}

function New-WizardLargeImage {
    param([double]$Scale)

    $w = [int][math]::Round(164 * $Scale)
    $h = [int][math]::Round(314 * $Scale)

    $bmp = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit

    # 深炭底：垂直渐变，像一块工程图纸
    $rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $rect,
        [System.Drawing.Color]::FromArgb(15, 21, 25),
        [System.Drawing.Color]::FromArgb(27, 36, 41),
        90.0)
    $g.FillRectangle($bg, $rect)
    $bg.Dispose()

    # 极淡的水平细线，制造纵深
    $gridPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(7, 255, 255, 255), [float](1 * $Scale))
    $y = 16 * $Scale
    while ($y -lt $h) {
        $g.DrawLine($gridPen, 0, [float]$y, [float]$w, [float]$y)
        $y += 16 * $Scale
    }
    $gridPen.Dispose()

    $cx = 82 * $Scale
    $topY = 94 * $Scale
    $nodeY = 140 * $Scale
    $ctrlY = 162 * $Scale
    $armY = 182 * $Scale
    $armX = 33 * $Scale

    # 分叉点的暖色光晕
    $glowPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $gr = 26 * $Scale
    $glowPath.AddEllipse([float]($cx - $gr), [float]($nodeY - $gr), [float]($gr * 2), [float]($gr * 2))
    $glow = New-Object System.Drawing.Drawing2D.PathGradientBrush($glowPath)
    $glow.CenterColor = [System.Drawing.Color]::FromArgb(52, 242, 173, 74)
    $glow.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 242, 173, 74))
    $g.FillPath($glow, $glowPath)
    $glow.Dispose(); $glowPath.Dispose()

    # 分流路径：主干 + 两条对称支线
    $flowPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $flowPath.StartFigure()
    $flowPath.AddLine([float]$cx, [float]$topY, [float]$cx, [float]$nodeY)
    $flowPath.StartFigure()
    $flowPath.AddBezier(
        [float]$cx, [float]$nodeY,
        [float]$cx, [float]$ctrlY,
        [float]($cx + 22 * $Scale), [float]$ctrlY,
        [float]($cx + $armX), [float]$armY)
    $flowPath.StartFigure()
    $flowPath.AddBezier(
        [float]$cx, [float]$nodeY,
        [float]$cx, [float]$ctrlY,
        [float]($cx - 22 * $Scale), [float]$ctrlY,
        [float]($cx - $armX), [float]$armY)

    $flowRect = New-Object System.Drawing.Rectangle(0, [int]$topY, $w, [int]($armY - $topY))
    $flowBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        $flowRect,
        [System.Drawing.Color]::FromArgb(246, 199, 118),
        [System.Drawing.Color]::FromArgb(190, 106, 22),
        90.0)
    $flowPen = New-Object System.Drawing.Pen($flowBrush, [float](2.4 * $Scale))
    $flowPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $flowPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawPath($flowPen, $flowPath)
    $flowPen.Dispose(); $flowBrush.Dispose(); $flowPath.Dispose()

    # 起点、节点、两个末端
    $dotBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(242, 173, 74))
    $startBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(120, 237, 243, 246))
    $ringPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(55, 242, 173, 74), [float](1.2 * $Scale))

    $r = 4.2 * $Scale
    $g.FillEllipse($dotBrush, [float]($cx + $armX - $r), [float]($armY - $r), [float]($r * 2), [float]($r * 2))
    $g.FillEllipse($dotBrush, [float]($cx - $armX - $r), [float]($armY - $r), [float]($r * 2), [float]($r * 2))

    $nr = 5.4 * $Scale
    $g.FillEllipse($dotBrush, [float]($cx - $nr), [float]($nodeY - $nr), [float]($nr * 2), [float]($nr * 2))
    $rr = 11 * $Scale
    $g.DrawEllipse($ringPen, [float]($cx - $rr), [float]($nodeY - $rr), [float]($rr * 2), [float]($rr * 2))

    $sr = 2.6 * $Scale
    $g.FillEllipse($startBrush, [float]($cx - $sr), [float]($topY - $sr), [float]($sr * 2), [float]($sr * 2))

    $dotBrush.Dispose(); $startBrush.Dispose(); $ringPen.Dispose()

    # 品牌字标
    $titleSize = [float](15 * $Scale)
    $titleFont = New-Object System.Drawing.Font('Segoe UI Semibold', $titleSize, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $titleBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(238, 244, 247))
    $tracking = [float](0.6 * $Scale)
    $titleY = [float](218 * $Scale)
    $titleW = Measure-TrackedText -G $g -Text 'PetrelRoute' -Font $titleFont -Tracking $tracking
    Draw-TrackedText -G $g -Text 'PetrelRoute' -Font $titleFont -Brush $titleBrush -X ([float]($cx - $titleW / 2)) -Y $titleY -Tracking $tracking
    $titleFont.Dispose(); $titleBrush.Dispose()

    # 短横线 + 副标题
    $rulePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(210, 242, 173, 74), [float](1.6 * $Scale))
    $g.DrawLine($rulePen, [float]($cx - 14 * $Scale), [float](249 * $Scale), [float]($cx + 14 * $Scale), [float](249 * $Scale))
    $rulePen.Dispose()

    $subSize = [float](7.4 * $Scale)
    $subFont = New-Object System.Drawing.Font('Segoe UI', $subSize, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
    $subBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(126, 147, 158))
    $subTracking = [float](2.1 * $Scale)
    $subW = Measure-TrackedText -G $g -Text 'SPLIT ROUTING' -Font $subFont -Tracking $subTracking
    Draw-TrackedText -G $g -Text 'SPLIT ROUTING' -Font $subFont -Brush $subBrush -X ([float]($cx - $subW / 2)) -Y ([float](259 * $Scale)) -Tracking $subTracking
    $subFont.Dispose(); $subBrush.Dispose()

    $g.Dispose()
    return $bmp
}

foreach ($spec in @(
    @{ Scale = 1.0; Name = 'wizard-large.png' },
    @{ Scale = 2.0; Name = 'wizard-large-2x.png' },
    @{ Scale = 3.0; Name = 'wizard-large-3x.png' }
)) {
    $bmp = New-WizardLargeImage -Scale $spec.Scale
    $target = Join-Path $dir $spec.Name
    $bmp.Save($target, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "已生成 $target"
}

# ---------- 安装/卸载程序图标 ----------
# 卸载向导右上角画的是卸载器自身的程序图标（SetupIconFile），不是 WizardSmallImageFile。
# 用与向导小图相同的留白比例，两个界面看起来才一致；程序 exe 仍用满幅的 app.ico。
Save-IcoFile -Path (Join-Path $dir 'app-padded.ico') -Renderer { param($s) New-WizardImage -Size $s }
