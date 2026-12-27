#requires -Version 7.7
# Run in a fresh pwsh process after publishing. Use in-memory JSON fixtures
# only. No Preferences.Load/Save, WinUI startup or global registrations.
using namespace System.Text.Json

[CmdletBinding()]
param([string]$AssemblyPath = "$PSScriptRoot\..\artifacts\FluentFind\FluentFind.dll")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$preferences = $assembly.GetType('FluentFind.Preferences', $true)
$mapType = $assembly.GetType('FluentFind.ShortcutMap', $true)
$action = $assembly.GetType('FluentFind.ShortcutAction', $true)
$chordType = $assembly.GetType('FluentFind.KeyChord', $true)
$constructor = $chordType.GetConstructor([type[]]@([uint32], [uint32]))
$options = [JsonSerializerOptions]::new()

function New-ShortcutChord([uint32]$Modifiers, [uint32]$Key) {
    # PowerShell hides ::new() for internal value types.
    $constructor.Invoke([object[]]@($Modifiers, $Key))
}

function ConvertFrom-ShortcutFixture([string]$Json) {
    [JsonSerializer]::Deserialize($Json, $preferences, $options)
}

function Assert-ShortcutMap($Map, $Expected, [bool]$Enabled) {
    if ($Map.Enabled -ne $Enabled -or ($Enabled -and !$Expected.Wake.Equals($Map.Global)) -or
        (!$Enabled -and $null -ne $Map.Global)) { throw 'Unexpected global shortcut' }
    foreach ($command in $mapType::Commands) {
        $id = $command.Action
        $key = $Expected[$id.ToString()]
        if (!$Map.get_Item($id).Equals($key)) { throw "Unexpected binding for $id" }
        if ($id -eq $action::Wake -and !$Enabled) { continue }
        if ($Map.Conflict($id, $key)) { throw "Self-conflict for $id" }
        if ($id -eq $action::Wake) {
            if ($null -ne $Map.Match($key)) { throw 'Global shortcut dispatched locally' }
        } elseif ($Map.Match($key) -ne $id) { throw "Local binding failed for $id" }
    }
}

function Assert-ShortcutRoundTrip($Map, $Expected, [bool]$Enabled) {
    Assert-ShortcutMap $Map $Expected $Enabled
    $target = ConvertFrom-ShortcutFixture '{"Scheme":"Lilac","Theme":"Dark","RowContrast":3,"Pinyin":false,"Ntfs":true,"Ratio":0.51,"Roots":["C:\\","E:\\"]}'
    $Map.Store($target)
    $read = ConvertFrom-ShortcutFixture ([JsonSerializer]::Serialize($target, $preferences, $options))
    if ($read.Shortcut -ne $Enabled -or $read.Scheme -cne 'Lilac' -or $read.Theme -cne 'Dark' -or
        $read.RowContrast -ne 3 -or $read.Pinyin -or !$read.Ntfs -or $read.Ratio -ne 0.51 -or
        ($read.Roots -join '|') -cne 'C:\|E:\') { throw 'Storing shortcuts changed preferences' }
    if (@($read.Shortcuts.EnumerateObject()).Count -ne $Expected.Count) { throw 'Unexpected persisted shortcut' }
    foreach ($id in $Expected.Keys) {
        $saved = $read.Shortcuts.GetProperty($id)
        if ($saved.GetProperty('Modifiers').GetUInt32() -ne $Expected[$id].Modifiers -or
            $saved.GetProperty('Key').GetUInt32() -ne $Expected[$id].Key) { throw "Invalid JSON for $id" }
    }
    Assert-ShortcutMap ($mapType::Load($read)) $Expected $Enabled
}

$defaults = @{
    Wake = New-ShortcutChord 3 32
    Focus = New-ShortcutChord 2 70
    Locate = New-ShortcutChord 2 13
    CopyPath = New-ShortcutChord 6 67
    Refresh = New-ShortcutChord 0 116
    Help = New-ShortcutChord 0 112
    Settings = New-ShortcutChord 2 188
}
if ($mapType::Commands.Count -ne $defaults.Count -or
    ($mapType::Commands.Action | Sort-Object -Unique).Count -ne $defaults.Count) { throw 'Unexpected command list' }
Assert-ShortcutRoundTrip ($mapType::Load((ConvertFrom-ShortcutFixture '{}'))) $defaults $false
$map = $mapType::Load((ConvertFrom-ShortcutFixture '{"Shortcut":true}'))
Assert-ShortcutRoundTrip $map $defaults $true

# Esc stays local and fixed, independent of the saved command list and wake key.
$escape = New-ShortcutChord 0 27
if (!$chordType::Escape.Equals($escape) -or $escape.ToString() -cne 'Esc' -or
    $chordType::Keys.ContainsKey([uint32]27)) { throw 'Esc must be reserved outside the key picker' }
foreach ($mods in 0..15) {
    $candidate = New-ShortcutChord $mods 27
    if (!$candidate.InvalidReason() -or $null -ne $map.Match($candidate) -or
        !$map.Conflict($action::Wake, $candidate) -or !$map.Conflict($action::Focus, $candidate)) {
        throw "Esc with modifier mask $mods interfered with an editable command"
    }
}

# Existing hotkey preferences opt in by default. An explicit tray choice
# survives shortcut edits, and --root windows never create a tray icon.
foreach ($enabled in $false, $true) {
    $p = ConvertFrom-ShortcutFixture (@{ Shortcut = $enabled } | ConvertTo-Json)
    if ($p.TrayEnabled -ne $enabled) { throw "Unexpected tray default for Shortcut=$enabled" }
    foreach ($keep in $false, $true) {
        $p.CloseToTray = $keep
        ($mapType::Load($p)).Store($p)
        $saved = [JsonSerializer]::Serialize($p, $preferences, $options)
        $loaded = ConvertFrom-ShortcutFixture $saved
        if ($loaded.TrayEnabled -ne $keep -or $loaded.Shortcut -ne $enabled) { throw "Tray choice lost" }
        $loaded.Temporary = $true
        if ($loaded.TrayEnabled) { throw "Temporary window enabled tray" }
    }
}

# Unsupported, reserved, modifier-only, editing and navigation chords.
$invalid = @(
    New-ShortcutChord 0 65
    New-ShortcutChord 4 13
    New-ShortcutChord 8 70
    New-ShortcutChord 2 17
    New-ShortcutChord 1 32
    New-ShortcutChord 1 115
    New-ShortcutChord 0 123
    New-ShortcutChord 7 123
    foreach ($key in 65, 67, 76, 86, 88, 89, 90) { New-ShortcutChord 2 $key }
)
foreach ($key in $invalid) {
    if (!$key.InvalidReason() -or !$map.Conflict($action::Help, $key)) { throw "Accepted $key" }
}
foreach ($key in (New-ShortcutChord 0 135), (New-ShortcutChord 1 96), (New-ShortcutChord 2 48), (New-ShortcutChord 7 191)) {
    if ($key.InvalidReason()) { throw "Rejected $key" }
}
if (!$map.Conflict($action::Help, $defaults.Refresh) -or !$map.Conflict($action::Focus, $defaults.Wake)) {
    throw 'Duplicate shortcut accepted'
}
foreach ($mods in 0..15) {
    $hit = $map.Match((New-ShortcutChord $mods 67))
    if (($mods -eq 6 -and $hit -ne $action::CopyPath) -or ($mods -ne 6 -and $null -ne $hit)) {
        throw "Incorrect C binding with modifier mask $mods"
    }
}

# Read a partial override, then exchange two defaults as a single group.
$custom = $defaults.Clone()
$custom.Wake = New-ShortcutChord 7 135
$map = $mapType::Load((ConvertFrom-ShortcutFixture '{"Shortcut":true,"Shortcuts":{"Wake":{"Modifiers":7,"Key":135}}}'))
$custom.Refresh = $defaults.Help
$custom.Help = $defaults.Refresh
$map.set_Item($action::Refresh, $custom.Refresh)
$map.set_Item($action::Help, $custom.Help)
Assert-ShortcutRoundTrip $map $custom $true
$map.Enabled = $false
$custom.Focus = $custom.Wake
$map.set_Item($action::Focus, $custom.Focus)
Assert-ShortcutRoundTrip $map $custom $false
if ($null -ne $map.Match($defaults.Focus)) { throw 'Previous binding still active after reassignment' }
$map.Enabled = $true
if (!$map.Conflict($action::Wake, $custom.Wake)) { throw 'Re-enabling a duplicate global binding succeeded' }

# A malformed group must disable global registration without losing other settings.
$badGroups = @(
    '{"Focus":{"Modifiers":0,"Key":116},"Settings":{"Modifiers":1,"Key":190}}',
    '{"Wake":{"Modifiers":2,"Key":70}}', '{"Focus":{"Modifiers":2,"Key":65}}',
    '{"Focus":{"Modifiers":65538,"Key":70}}', '{"Wake":{"Modifiers":3,"Key":65568}}',
    '{"Focus":{"Modifiers":4294967295,"Key":70}}', '{"Help":{"Modifiers":1,"Key":4294967295}}',
    '{"Focus":{"Modifiers":-1,"Key":70}}', '{"Wake":{"Modifiers":2,"Key":4294967296}}',
    '{"Refresh":{"Key":112.5}}', '{"Settings":{"Key":"188"}}', '{"Focus":null}', '[]', '42'
)
foreach ($group in $badGroups) {
    $prefs = ConvertFrom-ShortcutFixture ('{"Scheme":"Lilac","Ntfs":true,"Shortcut":true,"Shortcuts":' + $group + '}')
    Assert-ShortcutMap ($mapType::Load($prefs)) $defaults $false
    if ($prefs.Scheme -cne 'Lilac' -or !$prefs.Ntfs) { throw "Lost unrelated settings for $group" }
}
"PASS $($assembly.GetName().Version), $($defaults.Count) commands, 4 round trips, $($invalid.Count) invalid chords, $($badGroups.Count) malformed or conflicting groups"
