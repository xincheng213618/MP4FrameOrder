$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
function New-IconShape([float]$x, [float]$y,[float]$w,[float]$h,[float]$r) {
    $path = [Drawing.Drawing2D.GraphicsPath]::new()
    $d = 2 * $r
    $path.AddArc($x,$y,$d,$d,180,90)
    $path.AddArc(($x+$w-$d),$y,$d,$d,270,90)
    $path.AddArc(($x+$w-$d),($y+$h-$d),$d,$d,0,90)
    $path.AddArc($x,($y+$h-$d),$d,$d,90,90)
    $path.CloseFigure()
    return $path
}
$sizes = @(16,20,24,32,40,48,64,96,128,256)
$items = [Collections.Generic.List[byte[]]]::new()
foreach ($s in $sizes) {
    $bmp = [Drawing.Bitmap]::new($s,$s,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.ScaleTransform(($s/256), ($s/256))
    $grad = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Rectangle]::new(0,0,256,256),[Drawing.Color]::FromArgb(98,129,255),[Drawing.Color]::FromArgb(51,58,195),52.0)
    $teal = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(120,247,214))
    $p = New-IconShape 4 4 248 248 62
    $g.FillPath($grad,$p)
    $p.Dispose()
    $white = [Drawing.Brushes]::White
    foreach ($item in @(@(52,64,28,126),@(96,43,28,168),@(140,75,28,106),@(184,99,27,58))) {
        $p = New-IconShape $item[0] $item[1] $item[2] $item[3] 12
        $g.FillPath($(if($item[0] -eq 96){$teal}else{$white}),$p)
        $p.Dispose()
    }
    $stream = [IO.MemoryStream]::new()
    $bmp.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
    $items.Add($stream.ToArray())
    $stream.Dispose(); $g.Dispose(); $bmp.Dispose(); $grad.Dispose(); $teal.Dispose()
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot "App\FrameOrder.ico")))
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + $sizes.Count * 16
    for ($i=0; $i -lt $sizes.Count; $i++) {
        $writer.Write([byte]($sizes[$i]%256)); $writer.Write([byte]($sizes[$i]%256))
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([int]$items[$i].Length); $writer.Write([int]$offset)
        $offset += $items[$i].Length
    }
    foreach ($bytes in $items) { $writer.Write($bytes) }
} finally { $writer.Dispose() }
