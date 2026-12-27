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
$rounds = 0

function ConvertFrom-ThemeFixture([string]$Json) {
    [System.Text.Json.JsonSerializer]::Deserialize($Json, $preferences, $options)
}

function Assert-ThemeRoundTrip($Style) {
    $target = ConvertFrom-ThemeFixture '{"SearchHeight":59,"CategoryHeight":39,"HeaderHeight":49,"RowHeight":37,"Pinyin":false,"MatchCase":true,"MatchPath":true,"Ntfs":true,"Shortcut":true,"Ratio":0.51,"Roots":["C:\\","E:\\"]}'
    $target.SyncAppIcon = !$Style.SyncAppIcon
    $Style.Store($target)
    $read = ConvertFrom-ThemeFixture ([System.Text.Json.JsonSerializer]::Serialize($target, $preferences, $options))
    if (!$Style.Equals($appearance::Load($read)) -or $read.Compact -ne ($Style.Density -eq 'Compact') -or
        $read.Scheme -cne $Style.Scheme -or $read.Accent -cne $Style.Accent -or
        $read.CustomColor -cne $Style.CustomColor -or $read.SyncAppIcon -ne $Style.SyncAppIcon -or
        $read.SearchHeight -ne $Style.SearchHeight -or $read.CategoryHeight -ne $Style.CategoryHeight -or
        $read.HeaderHeight -ne $Style.HeaderHeight -or $read.RowHeight -ne $Style.RowHeight -or
        $read.Density -cne $Style.Density -or
        $read.Stripe -ne ($Style.RowContrast -gt 0) -or $read.RowContrast -ne $Style.RowContrast) {
        throw "Settings round trip failed for $Style"
    }
    if ($read.Pinyin -or !$read.MatchCase -or !$read.MatchPath -or !$read.Ntfs -or !$read.Shortcut -or
        $read.Ratio -ne 0.51 -or ($read.Roots -join '|') -cne 'C:\|E:\') {
        throw "Storing $Style changed unrelated preferences"
    }
    $script:rounds++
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

$legacy = ConvertFrom-ThemeFixture '{"Compact":true,"Stripe":true,"Theme":"Dark","Accent":"Violet","Highlight":false,"CategoryIcons":false,"SearchHeight":61}'
$style = $appearance::Load($legacy)
if ($style.Scheme -cne 'Lilac' -or $style.Density -cne 'Compact' -or $style.IconStyle -cne 'System' -or
    $style.Theme -cne 'Dark' -or $style.Accent -cne 'Violet' -or $style.Highlight -or $style.CategoryIcons -or
    $style.SearchHeight -ne 61 -or $style.CategoryHeight -ne 47 -or
    $style.HeaderHeight -ne 33 -or $style.RowHeight -ne 26 -or $style.IconSize -ne 16 -or
    !$style.Stripe -or $style.RowContrast -ne 1 -or $style.SyncAppIcon) { throw 'Legacy appearance migration failed' }
Assert-ThemeRoundTrip $style
$system = $appearance::Load((ConvertFrom-ThemeFixture '{"Scheme":"Classic","Accent":"System"}'))
if ($system.Scheme -cne 'System' -or $system.Accent -cne 'System' -or $system.RowContrast -ne 2) {
    throw 'Legacy system accent did not select the system scheme'
}
Assert-ThemeRoundTrip $system

$defaults = $appearance::Load((ConvertFrom-ThemeFixture '{}'))
$invalid = ConvertFrom-ThemeFixture '{"Scheme":"?","Theme":"?","IconStyle":"?","Density":"?","Accent":"?","RowContrast":-1}'
if (!$defaults.Equals($appearance::Load($invalid)) -or $defaults.Stripe -or $defaults.Scheme -cne 'Classic' -or
    $defaults.CustomColor -cne '#0067B9' -or $defaults.SearchHeight -ne 45 -or $defaults.CategoryHeight -ne 47 -or
    $defaults.HeaderHeight -ne 33 -or $defaults.RowHeight -ne 32 -or $defaults.IconSize -ne 18) {
    throw 'Invalid appearance did not fall back to defaults'
}

if ($appearance::MinSearchHeight -ne 32 -or $appearance::DefaultSearchHeight -ne 45 -or
    $appearance::MaxSearchHeight -ne 72) { throw 'Unexpected search height limits' }
if ($appearance::MinCategoryHeight -ne 28 -or $appearance::DefaultCategoryHeight -ne 47 -or
    $appearance::MaxCategoryHeight -ne 60) { throw 'Unexpected category height limits' }
if ($appearance::MinHeaderHeight -ne 24 -or $appearance::DefaultHeaderHeight -ne 33 -or
    $appearance::MaxHeaderHeight -ne 56) { throw 'Unexpected header height limits' }
if ($appearance::MinRowHeight -ne 22 -or $appearance::DefaultRowHeight -ne 32 -or
    $appearance::MaxRowHeight -ne 60) { throw 'Unexpected row height limits' }

# Reset uses new Appearance(). Save its constructor defaults over non-default heights.
$ctor = $appearance.GetConstructors()[0]
$reset = $ctor.Invoke([object[]]$ctor.GetParameters().DefaultValue)
if ($reset.SyncAppIcon -or !$reset.Equals($defaults)) { throw 'Reset differs from a fresh appearance' }
Assert-ThemeRoundTrip $reset

# Omit missing properties from the fixture. Each invalid height must fall back independently.
foreach ($search in $null, [int]::MinValue, 0, 31, 32, 33, 45, 71, 72, 73, [int]::MaxValue) {
    foreach ($category in $null, [int]::MinValue, 0, 27, 28, 29, 47, 59, 60, 61, [int]::MaxValue) {
        $fixture = @{}
        if ($null -ne $search) { $fixture.SearchHeight = $search }
        if ($null -ne $category) { $fixture.CategoryHeight = $category }
        $style = $appearance::Load((ConvertFrom-ThemeFixture (ConvertTo-Json $fixture -Compress)))
        $expectedSearch = $search -in 32..72 ? $search : 45
        $expectedCategory = $category -in 28..60 ? $category : 47
        if ($style.SearchHeight -ne $expectedSearch -or $style.CategoryHeight -ne $expectedCategory) {
            throw "Incorrect independent heights for search='$search' category='$category'"
        }
        Assert-ThemeRoundTrip $style
    }
}

# Legacy Density beats Compact, but an explicit pixel height overrides both.
$oldSizes = @{ Compact = 26; Standard = 32; Roomy = 40 }
$oldIcons = @{ Compact = 16; Standard = 18; Roomy = 22 }
foreach ($density in $oldSizes.Keys) {
    $old = ConvertFrom-ThemeFixture '{"Compact":true}'
    $old.Density = $density
    $style = $appearance::Load($old)
    if ($style.RowHeight -ne $oldSizes[$density] -or $style.IconSize -ne $oldIcons[$density] -or
        $style.Density -cne $density) { throw "Legacy $density layout changed" }
    Assert-ThemeRoundTrip $style
}
$sizes = ConvertFrom-ThemeFixture '{"Density":"Roomy","Compact":true,"SearchHeight":67,"CategoryHeight":29}'
foreach ($header in @([int]::MinValue) + (23..57) + [int]::MaxValue) {
    $sizes.HeaderHeight = $header
    $lastIcon = 0
    foreach ($row in @([int]::MinValue) + (21..61) + [int]::MaxValue) {
        $sizes.RowHeight = $row
        $style = $appearance::Load($sizes)
        $expectedHeader = $header -in 24..56 ? $header : 33
        $expectedRow = $row -in 22..60 ? $row : 32
        if ($style.HeaderHeight -ne $expectedHeader -or $style.RowHeight -ne $expectedRow -or
            $style.SearchHeight -ne 67 -or $style.CategoryHeight -ne 29 -or !$defaults.SameExceptHeights($style)) {
            throw "Incorrect independent heights for header=$header row=$row"
        }
        if ($row -in 22..60) {
            if ($style.IconSize -lt $lastIcon -or $style.IconSize -notin 16..32 -or $style.IconSize -ge $row) {
                throw "Invalid icon size at row height $row"
            }
            $lastIcon = $style.IconSize
        }
        Assert-ThemeRoundTrip $style
    }
}

$colors = @{
    '  #0aB9F0  ' = '#0AB9F0'
    'a1b2c3' = '#A1B2C3'
    '000000' = '#000000'
    '#ffffff' = '#FFFFFF'
}
foreach ($case in $colors.GetEnumerator()) {
    $style = $defaults.WithColor($case.Key)
    if ($appearance::NormalizeColor($case.Key) -cne $case.Value -or $style.Scheme -cne 'Custom' -or
        $style.CustomColor -cne $case.Value -or $style.Accent -cne $case.Value -or $style.RowContrast -ne 2) {
        throw "Custom color normalization failed for '$($case.Key)'"
    }
    Assert-ThemeRoundTrip $style
}
$badColor = ConvertFrom-ThemeFixture '{"Scheme":"Custom","Accent":"Violet"}'
foreach ($bad in $null, '', ' ', '#FFF', '##123456', '#12 456', '12345G', '0x123456', '#FF123456') {
    $badColor.CustomColor = $bad
    if ($null -ne $appearance::NormalizeColor($bad) -or !$defaults.Equals($appearance::Load($badColor))) {
        throw "Invalid saved custom color '$bad' did not fall back to Classic"
    }
    try { [void]$defaults.WithColor($bad); throw "Accepted invalid custom color '$bad'" }
    catch [ArgumentException] { }
}

$schemes = $schemeType::All
if ($schemes.Count -ne 8 -or ($schemes.Id | Sort-Object -Unique).Count -ne 8 -or $schemes.Id -cnotcontains 'Classic') {
    throw 'Expected eight distinct theme schemes including Classic'
}
# Icon sync is independent of the palette. Toggling it must reach the preview.
$synced = $appearance::Load((ConvertFrom-ThemeFixture '{"SyncAppIcon":true}'))
if (!$synced.SyncAppIcon -or $defaults.SameExceptHeights($synced)) { throw 'Icon sync preference ignored' }
foreach ($source in $defaults, $synced) {
    foreach ($id in $schemes.Id + 'System') {
        $selected = $source.WithScheme($id)
        $recolored = $selected.WithColor('#654ABC')
        if ($selected.SyncAppIcon -ne $source.SyncAppIcon -or $recolored.SyncAppIcon -ne $source.SyncAppIcon) {
            throw "Switching to $id or editing its color changed icon sync"
        }
        Assert-ThemeRoundTrip $selected
        Assert-ThemeRoundTrip $recolored
    }
}

$custom = $appearance::Load((ConvertFrom-ThemeFixture '{"Scheme":"Custom","CustomColor":"  aBcDeF ","Accent":"Violet","RowContrast":3,"SearchHeight":56,"CategoryHeight":34,"HeaderHeight":29,"RowHeight":43}'))
$edited = $custom.WithColor('0254bc')
if ($custom.Accent -cne '#ABCDEF' -or $edited.Accent -cne '#0254BC' -or $edited.RowContrast -ne 3 -or
    $edited.SearchHeight -ne 56 -or $edited.CategoryHeight -ne 34 -or
    $edited.HeaderHeight -ne 29 -or $edited.RowHeight -ne 43 -or $custom.SameExceptHeights($edited)) {
    throw 'Editing a custom color changed the original draft, row contrast or bar heights'
}
Assert-ThemeRoundTrip $edited
foreach ($id in $schemes.Id + 'System') {
    $preset = $edited.WithScheme($id)
    $back = $preset.WithScheme('Custom')
    if ($preset.Scheme -cne $id -or $preset.CustomColor -cne '#0254BC' -or $back.Accent -cne '#0254BC' -or
        $back.Scheme -cne 'Custom' -or $back.RowContrast -ne 2 -or
        $preset.SearchHeight -ne 56 -or $preset.CategoryHeight -ne 34 -or
        $back.SearchHeight -ne 56 -or $back.CategoryHeight -ne 34 -or
        $preset.HeaderHeight -ne 29 -or $preset.RowHeight -ne 43 -or
        $back.HeaderHeight -ne 29 -or $back.RowHeight -ne 43) {
        throw "Switching through $id lost the last custom color or changed a bar height"
    }
    Assert-ThemeRoundTrip $preset
    Assert-ThemeRoundTrip $back
}

# Older settings allowed an independent accent on any base scheme.
$byAccent = @{System = 'System'}
foreach ($scheme in $schemes) { $byAccent[$scheme.Accent] = $scheme.Id }
$minimum = 21.0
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
                    $next.SearchHeight -ne 61 -or $next.CategoryHeight -ne 47 -or
                    $next.IconStyle -cne $icon -or $next.Highlight -or $next.CategoryIcons -or $before.Scheme -cne 'Lilac') {
                    throw "Unexpected switch to $id for $theme $density $icon"
                }
                Assert-ThemeRoundTrip $next
            }
        }
    }
    $old = ConvertFrom-ThemeFixture '{}'
    $old.Scheme = $id
    foreach ($accent in $palette::Choices.Item1) {
        foreach ($level in 0..3) {
            $old.Accent = $accent
            $old.RowContrast = $level
            $old.Stripe = $level -eq 0  # Explicit RowContrast overrides the legacy flag.
            $adjusted = $appearance::Load($old)
            if ($adjusted.Scheme -cne $byAccent[$accent] -or $adjusted.Accent -cne $accent -or
                $adjusted.RowContrast -ne $level -or $adjusted.Stripe -ne ($level -gt 0)) {
                throw "Legacy accent or row contrast lost for $id $accent $level"
            }
            Assert-ThemeRoundTrip $adjusted
        }
    }
}
"PASS $($assembly.GetName().Version), $rounds round trips, $($schemes.Count) schemes, $checks row contrast checks, minimum text contrast $($minimum.ToString('F3'))"
