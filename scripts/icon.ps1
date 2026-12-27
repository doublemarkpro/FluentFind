# Regenerate the app icon and native Windows sizes using the runtime artwork.
#requires -Version 7.4
using namespace System.Drawing
using namespace System.Drawing.Imaging
using namespace System.IO
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$assets=[Path]::GetFullPath("$PSScriptRoot\..\app\Assets")
[Directory]::CreateDirectory($assets) | Out-Null
$art = (Add-Type -Path "$PSScriptRoot\..\app\AppIconArtwork.cs" -PassThru | Where-Object Name -eq 'AppIconArtwork')
$sizes=16,20,24,28,32,36,40,48,56,64,72,80,96,128,256
$streams=@()
foreach ($size in $sizes) {
    $pixels=$art::Render($size, $null)
    $bmp=[Bitmap]::new($size,$size,[PixelFormat]::Format32bppPArgb)
    try {
        $rect=[Rectangle]::new(0,0,$size,$size)
        $bits=$bmp.LockBits($rect,[ImageLockMode]::WriteOnly,[PixelFormat]::Format32bppPArgb)
        try { [Runtime.InteropServices.Marshal]::Copy($pixels,0,$bits.Scan0,$pixels.Length) }
        finally { $bmp.UnlockBits($bits) }
        $stream=[MemoryStream]::new()
        $bmp.Save($stream,[ImageFormat]::Png)
        if ($size -eq 96) { [File]::WriteAllBytes("$assets\Logo.png",$stream.ToArray()) }
        $streams+=$stream
    } finally { $bmp.Dispose() }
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
