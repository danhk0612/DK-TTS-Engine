#requires -Version 7.0
# Draw each native icon size separately. All coordinates use a 64-unit grid.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
function New-DkGlyph([int]$Size) {
    $bitmap=[Drawing.Bitmap]::new($Size,$Size)
    $g=[Drawing.Graphics]::FromImage($bitmap)
    $path=[Drawing.Drawing2D.GraphicsPath]::new()
    $brush=[Drawing.Drawing2D.LinearGradientBrush]::new(
        [Drawing.Point]::new(12,0),[Drawing.Point]::new(45,60),
        [Drawing.Color]::FromArgb(0,163,151),[Drawing.Color]::FromArgb(0,75,91))
    $pen=[Drawing.Pen]::new([Drawing.Color]::White,5)
    $stream=[IO.MemoryStream]::new()
    try {
        $g.SmoothingMode='AntiAlias'
        $g.PixelOffsetMode='Half'
        $g.ScaleTransform($Size/64.0,$Size/64.0)
        $path.AddArc(2,2,30,30,180,90)
        $path.AddArc(32,2,30,30,270,90)
        $path.AddArc(32,25,30,30,0,90)
        $path.AddLine(31,55,18,63)
        $path.AddLine(18,63,18,55)
        $path.AddArc(2,25,30,30,90,90)
        $path.CloseFigure()
        $g.FillPath($brush,$path)
        $pen.StartCap=$pen.EndCap='Round'
        $bars=if($Size -le 20){$pen.Width=7;@(6,15,9)}else{@(4,10,16,8,4)}
        $step=if($Size -le 20){13}else{9}
        for($i=0;$i -lt $bars.Count;$i++){
            $x=32+$step*($i-($bars.Count-1)/2)
            $pen.Color=if($i -eq ($bars.Count-1)/2){[Drawing.Color]::FromArgb(152,255,220)}else{[Drawing.Color]::White}
            $g.DrawLine($pen,[int]$x,29-$bars[$i],[int]$x,29+$bars[$i])
        }
        $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
        return ,$stream.ToArray()
    } finally {
        foreach($item in $stream,$pen,$brush,$path,$g,$bitmap){$item.Dispose()}
    }
}
$sizes=16,20,24,32,40,48,64,96,128,256
$frames=foreach($size in $sizes){New-DkGlyph $size}
$buffer=[IO.MemoryStream]::new()
$writer=[IO.BinaryWriter]::new($buffer)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset=6+16*$sizes.Count
    for($i=0;$i -lt $sizes.Count;$i++){
        $side=[byte]($sizes[$i] % 256)
        $writer.Write([byte[]]@($side,$side,0,0))
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([int]$frames[$i].Length)
        $writer.Write([int]$offset)
        $offset+=$frames[$i].Length
    }
    foreach($frame in $frames){$writer.Write([byte[]]$frame)}
    [IO.File]::WriteAllBytes("$PSScriptRoot/DK-TTS.ico",$buffer.ToArray())
} finally {$writer.Dispose();$buffer.Dispose()}
