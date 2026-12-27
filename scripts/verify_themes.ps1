#requires -Version 7.7
# Run in a fresh pwsh process (.NET 11) after publishing. All settings stay in
# memory. Never launch WinUI or call Preferences.Load/Save against the profile.
[CmdletBinding()]
param([string]$AssemblyPath = "$PSScriptRoot\..\artifacts\FluentFind\FluentFind.dll")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$preferences = $assembly.GetType('FluentFind.Preferences', $true)
$appearance = $assembly.GetType('FluentFind.Appearance', $true)
$schemeType = $assembly.GetType('FluentFind.ThemeScheme', $true)
$palette = $assembly.GetType('FluentFind.Palette', $true)
$options = [System.Text.Json.JsonSerializerOptions]::new()

function ConvertFrom-ThemeFixture([string]$Json) {
    [System.Text.Json.JsonSerializer]::Deserialize($Json, $preferences, $options)
}

function Assert-ThemeRoundTrip($Style) {
    $target = ConvertFrom-ThemeFixture '{"Pinyin":false,"MatchCase":true,"MatchPath":true,"Ntfs":true,"Shortcut":true,"Ratio":0.51,"Roots":["C:\\","E:\\"]}'
    $Style.Store($target)
    $read = ConvertFrom-ThemeFixture ([System.Text.Json.JsonSerializer]::Serialize($target, $preferences, $options))
    if (!$Style.Equals($appearance::Load($read)) -or $read.Compact -ne ($Style.Density -eq 'Compact') -or
        $read.Stripe -ne ($Style.RowContrast -gt 0) -or $read.RowContrast -ne $Style.RowContrast) {
        throw "Settings round trip failed for $Style"
    }
    if ($read.Pinyin -or !$read.MatchCase -or !$read.MatchPath -or !$read.Ntfs -or !$read.Shortcut -or
        $read.Ratio -ne 0.51 -or ($read.Roots -join '|') -cne 'C:\|E:\') {
        throw "Storing $Style changed unrelated preferences"
    }
}

function Get-RelativeLuminance([uint32]$Rgb) {
    $channels = foreach ($shift in 16, 8, 0) {
        $c = (($Rgb -shr $shift) -band 255) / 255.0
        if ($c -le 0.04045) { $c / 12.92 } else { [Math]::Pow(($c + 0.055) / 1.055, 2.4) }
    }
    0.2126 * $channels[0] + 0.7152 * $channels[1] + 0.0722 * $channels[2]
}

function Get-RowLuminance($Color) {
    Get-RelativeLuminance (([int]$Color.R -shl 16) -bor ([int]$Color.G -shl 8) -bor [int]$Color.B)
}

$legacy = ConvertFrom-ThemeFixture '{"Compact":true,"Stripe":true,"Theme":"Dark","Accent":"Violet","Highlight":false,"CategoryIcons":false}'
$style = $appearance::Load($legacy)
if ($style.Scheme -cne 'Classic' -or $style.Density -cne 'Compact' -or $style.IconStyle -cne 'System' -or
    $style.Theme -cne 'Dark' -or $style.Accent -cne 'Violet' -or $style.Highlight -or $style.CategoryIcons -or
    !$style.Stripe -or $style.RowContrast -ne 1) { throw 'Legacy appearance migration failed' }
Assert-ThemeRoundTrip $style
$defaults = $appearance::Load((ConvertFrom-ThemeFixture '{}'))
$invalid = ConvertFrom-ThemeFixture '{"Scheme":"?","Theme":"?","IconStyle":"?","Density":"?","Accent":"?","RowContrast":-1}'
if (!$defaults.Equals($appearance::Load($invalid)) -or $defaults.Stripe -or $defaults.Scheme -cne 'Classic') {
    throw 'Invalid appearance did not fall back to defaults'
}

$schemes = $schemeType::All
if ($schemes.Count -ne 8 -or ($schemes.Id | Sort-Object -Unique).Count -ne 8 -or $schemes.Id -cnotcontains 'Classic') {
    throw 'Expected eight distinct theme schemes including Classic'
}
$minimum = 21.0
$rounds = 1
$checks = 0
foreach ($scheme in $schemes) {
    $id = $scheme.Id
    if (!$id -or !$scheme.Name -or $scheme.RowContrast -notin 0..3 -or $scheme.Accent -cnotin $palette::Choices.Item1) {
        throw "Invalid defaults for $id"
    }
    foreach ($mode in 'Light', 'Dark') {
        $dark = $mode -eq 'Dark'
        foreach ($swatch in $palette::Choices) {
            if ($swatch.Item1 -eq 'System') { continue } # Depends on the desktop.
            $accent = $palette::Rgb($(if ($dark) { $swatch.Item4 } else { $swatch.Item3 }))
            $previous = -1.0
            foreach ($level in 0..3) {
                $rows = $palette::ForRows($scheme.$mode, $accent, $level, $dark)
                $gap = [Math]::Abs((Get-RowLuminance $rows.Paper) - (Get-RowLuminance $rows.Stripe))
                if (($level -eq 0 -and $gap -ne 0) -or $gap -le $previous) { throw "Invalid row contrast in $id $mode" }
                $previous = $gap
                foreach ($ink in 'Text', 'Detail', 'Match') {
                    $a = Get-RowLuminance $rows.$ink
                    foreach ($surface in 'Paper', 'Stripe', 'Hover', 'Selection') {
                        $b = Get-RowLuminance $rows.$surface
                        $ratio = ([Math]::Max($a, $b) + 0.05) / ([Math]::Min($a, $b) + 0.05)
                        if ($ratio -lt 4.5) { throw "Low contrast in $id $mode $ink on $surface ($ratio)" }
                        $minimum = [Math]::Min($minimum, $ratio)
                        $checks++
                    }
                }
            }
        }
        foreach ($ink in 'Text', 'Detail') {
            foreach ($paper in 'Paper', 'Alternate') {
                $a = Get-RelativeLuminance $scheme.$mode.$ink
                $b = Get-RelativeLuminance $scheme.$mode.$paper
                $ratio = ([Math]::Max($a, $b) + 0.05) / ([Math]::Min($a, $b) + 0.05)
                if ($ratio -le 4.5) { throw "Low contrast in $id $mode $ink on $paper ($ratio)" }
                $minimum = [Math]::Min($minimum, $ratio)
            }
        }
    }
    $invalid.Scheme = $id
    foreach ($bad in -1, 4) {
        $invalid.RowContrast = $bad
        $chosen = $defaults.WithScheme($id)
        if (!$chosen.Equals($appearance::Load($invalid))) { throw "Invalid overrides for $id" }
    }
    foreach ($theme in 'Default', 'Light', 'Dark') {
        foreach ($density in 'Compact', 'Standard', 'Roomy') {
            foreach ($icon in 'System', 'Fluent', 'None') {
                $legacy.Theme = $theme
                $legacy.Density = $density
                $legacy.IconStyle = $icon
                $before = $appearance::Load($legacy)
                $next = $before.WithScheme($id)
                if ($next.Scheme -cne $id -or $next.Accent -cne $scheme.Accent -or $next.RowContrast -ne $scheme.RowContrast -or
                    $next.Theme -cne $theme -or $next.Density -cne $density -or $next.RowHeight -ne $before.RowHeight -or
                    $next.IconStyle -cne $icon -or $next.Highlight -or $next.CategoryIcons -or $before.Scheme -cne 'Classic') {
                    throw "Unexpected switch to $id for $theme $density $icon"
                }
                Assert-ThemeRoundTrip $next
                $rounds++
            }
        }
    }
    $custom = ConvertFrom-ThemeFixture '{}'
    $custom.Scheme = $id
    foreach ($accent in $palette::Choices.Item1) {
        foreach ($level in 0..3) {
            $custom.Accent = $accent
            $custom.RowContrast = $level
            $custom.Stripe = $level -eq 0  # Explicit RowContrast overrides the legacy flag.
            $adjusted = $appearance::Load($custom)
            if ($adjusted.Scheme -cne $id -or $adjusted.Accent -cne $accent -or
                $adjusted.RowContrast -ne $level -or $adjusted.Stripe -ne ($level -gt 0)) {
                throw "Override lost for $id $accent $level"
            }
            Assert-ThemeRoundTrip $adjusted
            $rounds++
        }
    }
}
"PASS $($assembly.GetName().Version), $rounds round trips, $($schemes.Count) schemes, $checks row contrast checks, minimum text contrast $($minimum.ToString('F3'))"
