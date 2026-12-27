# Regenerate the vector-derived app icon and all native Windows sizes.
using namespace System.Drawing
using namespace System.Drawing.Drawing2D
using namespace System.IO
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$assets=[Path]::GetFullPath("$PSScriptRoot\..\app\Assets")
[Directory]::CreateDirectory($assets) | Out-Null
$sizes=16,20,24,32,40,48,64,96,128,256
$streams=@()
foreach ($size in $sizes) {
    $bmp=[Bitmap]::new($size,$size)
    $g=[Graphics]::FromImage($bmp)
    $g.SmoothingMode='AntiAlias'
    $g.ScaleTransform($size/64.0,$size/64.0)
    $back=[GraphicsPath]::new()
    $back.AddArc(3,7,14,14,180,90)
    $back.AddLine(10,7,24,7)
    $back.AddLine(24,7,31,14)
    $back.AddArc(47,14,14,14,270,90)
    $back.AddArc(47,42,14,14,0,90)
    $back.AddArc(3,42,14,14,90,90)
    $back.CloseFigure()
    $fill=[LinearGradientBrush]::new([Rectangle]::new(0,4,64,54),[Color]::FromArgb(63,206,247),[Color]::FromArgb(22,112,234),70)
    $g.FillPath($fill,$back)
    $front=[GraphicsPath]::new()
    $front.AddArc(3,18,14,14,180,90)
    $front.AddArc(47,18,14,14,270,90)
    $front.AddArc(47,43,14,14,0,90)
    $front.AddArc(3,43,14,14,90,90)
    $front.CloseFigure()
    $blue=[LinearGradientBrush]::new([Rectangle]::new(1,14,61,47),[Color]::FromArgb(17,166,251),[Color]::FromArgb(25,59,200),57)
    $g.FillPath($blue,$front)
    $pen=[Pen]::new([Color]::White,4.6)
    $pen.StartCap='Round'; $pen.EndCap='Round'
    $g.DrawLine($pen,37,42,45,50)
    $g.DrawEllipse($pen,19,24,21,21)
    $stream=[MemoryStream]::new()
    $bmp.Save($stream,[Imaging.ImageFormat]::Png)
    if ($size -eq 96) { [File]::WriteAllBytes("$assets\Logo.png",$stream.ToArray()) }
    $streams+=$stream
    $g.Dispose();$bmp.Dispose();$pen.Dispose();$blue.Dispose();$front.Dispose();$fill.Dispose();$back.Dispose()
}
$writer=[BinaryWriter]::new([File]::Create("$assets\FluentFind.ico"))
$writer.Write([uint16]0);$writer.Write([uint16]1);$writer.Write([uint16]$sizes.Length)
$offset=6+16*$sizes.Length
for ($i=0; $i -lt $sizes.Length; $i++) {
    $edge=[byte]($sizes[$i]%256)
    $writer.Write($edge);$writer.Write($edge);$writer.Write([uint16]0)
    $writer.Write([uint16]1);$writer.Write([uint16]32)
    $writer.Write([uint32]$streams[$i].Length); $writer.Write([uint32]$offset)
    $offset+=$streams[$i].Length
}
foreach ($s in $streams) { $writer.Write($s.ToArray()); $s.Dispose() }
$writer.Dispose()
