# Rebuild the Windows multi-size icon from the same filled SVG paths as the splash.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\chaser-splash.ps1"
$window = New-ChaserSplash
$art = $window.FindName('Carton')
$art.Measure([Windows.Size]::new(200, 200))
$art.Arrange([Windows.Rect]::new(0, 0, 200, 200))
$art.UpdateLayout()
$brush = [Windows.Media.VisualBrush]::new($art)
$brush.Stretch = 'Uniform'
$sizes = 16,20,24,32,40,48,64,96,128,256
$images = foreach ($size in $sizes) {
    $drawing = [Windows.Media.DrawingVisual]::new()
    $ctx = $drawing.RenderOpen()
    $ctx.DrawRectangle($brush, $null, [Windows.Rect]::new(0, 0, $size, $size))
    $ctx.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($drawing)
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = [IO.MemoryStream]::new()
    $encoder.Save($stream)
    ,$stream.ToArray()
    $stream.Dispose()
}
$window.Close()
$path = Join-Path $PSScriptRoot '..\apps\larp\chaser.ico'
$writer = [IO.BinaryWriter]::new([IO.File]::Create($path))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dim = [byte]($sizes[$i] % 256)
        $writer.Write([byte[]]@($dim,$dim,0,0))
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($png in $images) { $writer.Write([byte[]]$png) }
} finally {
    $writer.Dispose()
}
