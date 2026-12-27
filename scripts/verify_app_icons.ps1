#requires -Version 7.4
# Read the checked-in assets without regenerating them or launching WinUI.
using namespace System.Drawing
using namespace System.Drawing.Imaging
using namespace System.IO

[CmdletBinding()]
param([string]$AssemblyPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$app = [Path]::GetFullPath("$PSScriptRoot\..\app")
$art = if ($AssemblyPath) {
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
    $assembly.GetType('FluentFind.AppIconArtwork', $true)
} else {
    Add-Type -Path "$app\AppIconArtwork.cs" -PassThru | Where-Object Name -eq 'AppIconArtwork'
}

function Assert-IconFrame([int]$Edge, [byte[]]$Png) {
    $stream = [MemoryStream]::new($Png, $false)
    try {
        $bitmap = [Bitmap]::new($stream)
        try {
            if ($bitmap.RawFormat.Guid -ne [ImageFormat]::Png.Guid -or
                $bitmap.Width -ne $Edge -or $bitmap.Height -ne $Edge) { throw "Invalid $Edge px PNG" }
            $actual = [byte[]]::new($Edge * $Edge * 4)
            $rect = [Rectangle]::new(0, 0, $Edge, $Edge)
            $bits = $bitmap.LockBits($rect, [ImageLockMode]::ReadOnly, [PixelFormat]::Format32bppPArgb)
            try {
                if ($bits.Stride -ne $Edge * 4) { throw "Unexpected stride for $Edge px PNG" }
                [Runtime.InteropServices.Marshal]::Copy($bits.Scan0, $actual, 0, $actual.Length)
            } finally { $bitmap.UnlockBits($bits) }
        } finally { $bitmap.Dispose() }
    } finally { $stream.Dispose() }

    $expected = $art::Render($Edge, $null)
    if ($expected.Length -ne $actual.Length) { throw "Invalid $Edge px render length" }
    for ($i = 0; $i -lt $actual.Length; $i++) {
        if ($actual[$i] -eq $expected[$i]) { continue }
        # PNG uses straight alpha. Premultiplying on decode may round an edge channel by one.
        if (($i % 4) -eq 3 -or $expected[$i -bor 3] -in 0,255 -or
            [Math]::Abs($actual[$i] - $expected[$i]) -gt 1) {
            throw "$Edge px ICO differs from default artwork at BGRA byte $i"
        }
    }
}

$sizes = 16,20,24,28,32,36,40,48,56,64,72,80,96,128,256
$ico = [File]::ReadAllBytes("$app\Assets\FluentFind.ico")
$logo = [File]::ReadAllBytes("$app\Assets\Logo.png")
if ([BitConverter]::ToUInt16($ico, 0) -ne 0 -or [BitConverter]::ToUInt16($ico, 2) -ne 1 -or
    [BitConverter]::ToUInt16($ico, 4) -ne $sizes.Count) {
    throw 'Invalid ICO header or frame count'
}
$next = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $edge = $sizes[$i]
    $entry = 6 + 16 * $i
    $length = [BitConverter]::ToUInt32($ico, $entry + 8)
    $offset = [BitConverter]::ToUInt32($ico, $entry + 12)
    # An ICO width or height byte of zero represents 256 pixels.
    if ($ico[$entry] -ne $edge % 256 -or $ico[$entry + 1] -ne $edge % 256 -or
        [BitConverter]::ToUInt16($ico, $entry + 4) -ne 1 -or [BitConverter]::ToUInt16($ico, $entry + 6) -ne 32 -or
        $offset -ne $next -or $length -eq 0 -or $length -gt $ico.Length - $offset) {
        throw "Invalid ICO directory entry for $edge px"
    }
    $frame = [byte[]]::new($length)
    [Array]::Copy($ico, $offset, $frame, 0, $length)
    Assert-IconFrame $edge $frame
    if ($edge -eq 96 -and ![Linq.Enumerable]::SequenceEqual[byte]($frame, $logo)) {
        throw 'Logo.png does not match the 96 px ICO frame'
    }
    $next += $length
}
if ($next -ne $ico.Length) { throw 'Unexpected data at end of ICO' }

# Check the actual 16 px taskbar silhouette, including fractional edge coverage.
$blue = $art::Render(16, $null)
$seeds = $null, 0x000000, 0xFFFFFF, 0xFF0000, 0x00FF00, 0x0000FF, 0x5619A5, 0xCF5912
foreach ($seed in $seeds) {
    $pixels = $art::Render(16, $seed)
    $alpha = $clear = $partial = $white = 0
    for ($i = 0; $i -lt $pixels.Length; $i += 4) {
        $a = $pixels[$i + 3]
        if ($a -ne $blue[$i + 3] -or $pixels[$i] -gt $a -or $pixels[$i + 1] -gt $a -or $pixels[$i + 2] -gt $a) {
            throw "Invalid premultiplied alpha or changed silhouette for seed '$seed' at byte $i"
        }
        $alpha += $a
        if (!$a) { $clear++ }
        elseif ($a -lt 255) { $partial++ }
        elseif ($pixels[$i] -eq 255 -and $pixels[$i + 1] -eq 255 -and $pixels[$i + 2] -eq 255) { $white++ }
    }
    $coverage = $alpha / (255.0 * 16 * 16)
    if ($coverage -lt 0.89 -or $coverage -gt 0.95 -or $clear -lt 8 -or $partial -lt 8) {
        throw "Unexpected 16 px coverage or transparency for seed '$seed' ($coverage)"
    }
    if ($white -notin 12..24) { throw "Unexpected white area for seed '$seed' ($white pixels)" }
    # White ring at top, bottom, left and right, with a bright diagonal handle.
    foreach ($point in (5*16+6), (11*16+6), (8*16+3), (8*16+10), (13*16+11)) {
        $i = 4 * $point
        $minimum = $point -eq (13*16+11) ? 235 : 255
        if ($pixels[$i] -lt $minimum -or $pixels[$i + 1] -lt $minimum -or
            $pixels[$i + 2] -lt $minimum -or $pixels[$i + 3] -ne 255) {
            throw "Missing white lens or handle for seed '$seed' at pixel $point"
        }
    }
    $i = 4 * (8 * 16 + 7)
    $b, $g, $r = $pixels[$i..($i + 2)]
    $valid = switch ($seed) {
        $null    { $b -gt 200 -and $g -in 60..145 -and $r -lt 60 }
        0x000000 { $r -eq $g -and $g -eq $b -and $r -in 32..90 }
        0xFFFFFF { $r -eq $g -and $g -eq $b -and $r -in 110..165 }
        0xFF0000 { $r -gt 180 -and $g -lt 60 -and $b -lt 60 }
        0x00FF00 { $g -gt 180 -and $r -lt 60 -and $b -lt 60 }
        0x0000FF { $b -gt 180 -and $r -lt 60 -and $g -lt 60 }
        0x5619A5 { $b -gt $r -and $r -gt $g }
        0xCF5912 { $r -gt $g -and $g -gt $b }
    }
    if (!$valid) { throw "Unexpected 16 px center color for seed '$seed' (RGB $r $g $b)" }
}
"PASS $($sizes.Count) ICO frames, Logo.png, $($seeds.Count) palettes, 16 px coverage $($coverage.ToString('P2')), $white white pixels"
