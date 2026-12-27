#requires -Version 7.7
# Run against a published FluentFind.dll. All checks are in memory, with
# deterministic seeds instead of querying the current Windows accent.
[CmdletBinding()]
param([string]$AssemblyPath = "$PSScriptRoot\..\artifacts\FluentFind\FluentFind.dll")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$theme = $assembly.GetType('FluentFind.ThemeScheme', $true)
$palette = $assembly.GetType('FluentFind.Palette', $true)

# Relative luminance plus the 0.05 offset in the WCAG contrast ratio.
$linear = foreach ($i in 0..255) {
    $c = $i / 255.0
    if ($c -le 0.04045) { $c / 12.92 } else { [Math]::Pow(($c + 0.055) / 1.055, 2.4) }
}
function Get-ContrastWeight([uint32]$Rgb) {
    0.05 + 0.2126 * $linear[$Rgb -shr 16] + 0.7152 * $linear[($Rgb -shr 8) -band 255] + 0.0722 * $linear[$Rgb -band 255]
}
function Get-RowWeight($Color) {
    0.05 + 0.2126 * $linear[$Color.R] + 0.7152 * $linear[$Color.G] + 0.0722 * $linear[$Color.B]
}

$random = [Random]::new(4217)
$samples = @(
    0xFF0000, 0x00FF00, 0x0000FF, 0xFFFF00, 0x00FFFF, 0xFF00FF
    0x000001, 0xFFFFFE, 0x7F8081, 0x80817F, 0x0067B9, 0xC1733F
    foreach ($i in 0..255) { $i * 0x010101 }
    foreach ($i in 1..256) { $random.Next(0x1000000) }
)
$minimum = 21.0
$checks = 0
foreach ($rgb in $samples) {
    $hex = '#{0:X6}' -f $rgb
    $scheme = $theme::Generate($rgb)
    if ($scheme.Id -cne 'Custom' -or $scheme.Name -cne '自定义' -or $scheme.Accent -cne $hex -or $scheme.RowContrast -ne 2) {
        throw "Invalid generated scheme for $hex"
    }
    $original = Get-ContrastWeight $rgb
    foreach ($dark in $false, $true) {
        $surface = $scheme.For($dark)
        $accent = $theme::AccentFor($rgb, $dark)
        $weight = Get-ContrastWeight $accent
        $inks = @($weight, (Get-ContrastWeight $surface.Text), (Get-ContrastWeight $surface.Detail))
        $button = $dark ? ($weight / 0.05) : (1.05 / $weight)
        if ($button -lt 4.5) { throw "Insufficient button contrast for $hex (dark=$dark)" }
        $minimum = [Math]::Min($minimum, $button)
        $checks++
        $readable = $true
        foreach ($name in 'Frame','Input','Header','Paper','Alternate') {
            $background = Get-ContrastWeight $surface.$name
            $sourceRatio = $dark ? ($original / $background) : ($background / $original)
            if ($sourceRatio -lt 4.5) { $readable = $false }
            foreach ($ink in $inks) {
                $ratio = $dark ? ($ink / $background) : ($background / $ink)
                if ($ratio -lt 4.5) { throw "Low contrast on $name for $hex (dark=$dark, ratio=$ratio)" }
                $minimum = [Math]::Min($minimum, $ratio)
                $checks++
            }
        }
        if ($readable -and $accent -ne $rgb) { throw "Unnecessary change to $hex (dark=$dark)" }

        $previous = 0.0
        foreach ($level in 0..3) {
            $rows = $palette::ForRows($surface, $palette::Rgb($accent), $level, $dark)
            $paper = Get-RowWeight $rows.Paper
            $stripe = Get-RowWeight $rows.Stripe
            $gap = $dark ? ($stripe / $paper) : ($paper / $stripe)
            if (($level -eq 0 -and $gap -ne 1) -or $gap -lt $previous + 0.04) {
                throw "Indistinct stripe level $level for $hex (dark=$dark)"
            }
            $previous = $gap
            $backgrounds = @($paper, $stripe, (Get-RowWeight $rows.Hover), (Get-RowWeight $rows.Selection))
            foreach ($name in 'Text','Detail','Match') {
                $ink = Get-RowWeight $rows.$name
                foreach ($background in $backgrounds) {
                    $ratio = $dark ? ($ink / $background) : ($background / $ink)
                    if ($ratio -lt 4.5) { throw "Low $name contrast for $hex (level=$level, dark=$dark, ratio=$ratio)" }
                    $minimum = [Math]::Min($minimum, $ratio)
                    $checks++
                }
            }
        }
    }
}
"PASS $($assembly.GetName().Version), $($samples.Count) seeds, both modes, $checks checks, minimum contrast $($minimum.ToString('F5'))"
