#requires -Version 7.7
# Decode every frame independently, then let Windows select it from a temporary ICO.
# No shortcuts, application settings or shell caches are modified.
using namespace System.IO

[CmdletBinding()]
param([string]$AssemblyPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
if ($AssemblyPath) {
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
} else {
    $app = "$PSScriptRoot\..\app"
    $types = Add-Type -Path "$app\AppIconArtwork.cs", "$app\ShortcutIconFile.cs" -PassThru
    $assembly = $types[0].Assembly
}
$art = $assembly.GetType('FluentFind.AppIconArtwork', $true)
$encoder = $assembly.GetType('FluentFind.ShortcutIconFile', $true)

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class ShortcutIconCheck
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    public static extern nint LoadImageW(nint module, string file, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(nint icon);

    public static void Pixels(byte[] file, int start, int edge, byte[] expected)
    {
        int mask = start + 4 * edge * edge, stride = ((edge + 31) & ~31) / 8;
        for (int y = 0; y < edge; y++)
        {
            int row = edge - 1 - y;
            for (int x = 0; x < stride * 8; x++)
            {
                bool clear = (file[mask + row * stride + x / 8] & (0x80 >> (x % 8))) != 0;
                int source = (y * edge + x) * 4;
                if (clear != (x < edge && expected[source + 3] == 0))
                    throw new InvalidOperationException($"Bad {edge}px AND mask at {x},{y}");
                if (x >= edge) continue;
                int stored = start + (row * edge + x) * 4, alpha = file[stored + 3];
                if (alpha != expected[source + 3])
                    throw new InvalidOperationException($"Bad {edge}px alpha at {x},{y}");
                for (int c = 0; c < 3; c++)
                {
                    int value = file[stored + c];
                    if ((alpha == 0 && value != 0) || (value * alpha + 127) / 255 != expected[source + c])
                        throw new InvalidOperationException($"Bad {edge}px BGRA at {x},{y}, channel {c}");
                }
            }
        }
    }
}
'@

function Assert-WindowsIcon([string]$Path, [int]$Edge, [byte[]]$Expected) {
    $handle = [ShortcutIconCheck]::LoadImageW(0, $Path, 1, $Edge, $Edge, 0x10) # IMAGE_ICON, LR_LOADFROMFILE
    if (!$handle) { throw "LoadImageW failed at $Edge px ($([Runtime.InteropServices.Marshal]::GetLastWin32Error()))" }
    try {
        $icon = [Drawing.Icon]::FromHandle($handle)
        try {
            $bitmap = $icon.ToBitmap()
            try {
                if ($bitmap.Width -ne $Edge -or $bitmap.Height -ne $Edge -or $bitmap.GetPixel($Edge - 1, 0).A -ne 0) {
                    throw "Windows loaded incorrect dimensions or transparency at $Edge px"
                }
                $x = [int]($Edge * 7 / 16)
                $y = $Edge / 2
                $i = 4 * ($y * $Edge + $x)
                $center = $bitmap.GetPixel($x, $y)
                if ($center.A -ne 255 -or $center.B -ne $Expected[$i] -or
                    $center.G -ne $Expected[$i + 1] -or $center.R -ne $Expected[$i + 2]) {
                    throw "Wrong shortcut color loaded by Windows at $Edge px"
                }
            } finally { $bitmap.Dispose() }
        } finally { $icon.Dispose() }
    } finally { [void][ShortcutIconCheck]::DestroyIcon($handle) }
}

$sizes = 16,20,24,28,32,40,48,64,96,128,256
$seeds = 0x5619A5, 0xCF5912, 0x000000, 0xFFFFFF
foreach ($seed in $seeds) {
    $bytes = $encoder::Encode($seed)
    if ([BitConverter]::ToUInt16($bytes, 0) -ne 0 -or [BitConverter]::ToUInt16($bytes, 2) -ne 1 -or
        [BitConverter]::ToUInt16($bytes, 4) -ne $sizes.Count) { throw 'Invalid ICONDIR' }
    $path = [Path]::Combine([Path]::GetTempPath(), "FluentFind-$([Guid]::NewGuid().ToString('N')).ico")
    try {
        [File]::WriteAllBytes($path, $bytes)
        $next = 6 + 16 * $sizes.Count
        for ($i = 0; $i -lt $sizes.Count; $i++) {
            $edge = $sizes[$i]
            $entry = 6 + 16 * $i
            $length = [BitConverter]::ToUInt32($bytes, $entry + 8)
            $offset = [BitConverter]::ToUInt32($bytes, $entry + 12)
            $stride = 4 * [Math]::Ceiling($edge / 32)
            if ($bytes[$entry] -ne $edge % 256 -or $bytes[$entry + 1] -ne $edge % 256 -or
                [BitConverter]::ToUInt16($bytes, $entry + 2) -ne 0 -or
                [BitConverter]::ToUInt16($bytes, $entry + 4) -ne 1 -or [BitConverter]::ToUInt16($bytes, $entry + 6) -ne 32 -or
                $offset -ne $next -or $length -ne 40 + (4 * $edge + $stride) * $edge) {
                throw "Invalid $edge px ICO directory entry"
            }
            if ([BitConverter]::ToUInt32($bytes, $offset) -ne 40 -or
                [BitConverter]::ToInt32($bytes, $offset + 4) -ne $edge -or
                [BitConverter]::ToInt32($bytes, $offset + 8) -ne 2 * $edge -or
                [BitConverter]::ToUInt16($bytes, $offset + 12) -ne 1 -or
                [BitConverter]::ToUInt16($bytes, $offset + 14) -ne 32 -or
                [BitConverter]::ToUInt32($bytes, $offset + 16) -ne 0) { throw "Invalid $edge px DIB" }
            $expected = $art::Render($edge, $seed)
            [ShortcutIconCheck]::Pixels($bytes, $offset + 40, $edge, $expected)
            Assert-WindowsIcon $path $edge $expected
            $next += $length
        }
        if ($next -ne $bytes.Length) { throw 'Unexpected trailing ICO data' }
    } finally { [File]::Delete($path) }
}
"PASS $($seeds.Count) colors, $($sizes.Count) sizes, $($bytes.Length) bytes per ICO, $($seeds.Count * $sizes.Count) Windows icon loads"
