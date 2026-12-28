#requires -Version 7.7
# pwsh -NoProfile -STA -File scripts\verify_shortcut_link.ps1 [-AssemblyPath <FluentFind.dll>]
# Only a new temporary shortcut is opened. No existing shortcut or target is run.
[CmdletBinding()]
param([string]$AssemblyPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Run with pwsh -STA.' }
if ($AssemblyPath) {
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
} else {
    $source = Get-Content -LiteralPath "$PSScriptRoot\..\app\ShortcutLink.cs" -Raw -Encoding utf8
    $assembly = (Add-Type -TypeDefinition ("#nullable enable`n" + $source) -PassThru)[0].Assembly
}
$type = $assembly.GetType('FluentFind.ShortcutLink', $true)
$root = [IO.Directory]::CreateTempSubdirectory('FluentFind-shortcut-')
$file = [IO.Path]::Join($root.FullName, '测试 快捷方式.lnk')
$icon = [IO.Path]::Join($root.FullName, '图标 一.ico')
$target = [IO.Path]::Join($root.FullName, '目标文件.txt')
$raw = '%FF_SHORTCUT_TEST_ROOT%\目标文件.txt'
$previous = $env:FF_SHORTCUT_TEST_ROOT
$shell = $null

function Open-TestLink {
    [Activator]::CreateInstance($type, [object[]]@($file))
}

function Assert-TestIcon([string]$ExpectedPath, [int]$ExpectedIndex) {
    $read = Open-TestLink
    try {
        if ($read.Target -cne $raw -or $read.IconPath -cne $ExpectedPath -or $read.IconIndex -ne $ExpectedIndex) {
            throw "Unexpected stored target or icon: $($read.Target), $($read.IconPath), $($read.IconIndex)"
        }
    } finally { $read.Dispose() }
}

function Get-LinkMetadata {
    $entry = $shell.CreateShortcut($file)
    try {
        @($entry.TargetPath, $entry.Arguments, $entry.WorkingDirectory, $entry.Description,
            $entry.Hotkey, $entry.WindowStyle) -join '|'
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($entry) }
}

function Assert-WriteRefused($Link, [string]$Reason) {
    $before = (Get-FileHash -LiteralPath $file).Hash
    $refused = $false
    try { $Link.SetIcon($icon, 17) }
    catch {
        $errorType = $_.Exception.GetBaseException()
        if ($errorType -isnot [IO.IOException] -and $errorType -isnot [UnauthorizedAccessException]) { throw }
        $refused = $true
    }
    if (!$refused -or (Get-FileHash -LiteralPath $file).Hash -ne $before) { throw "Overwrote $Reason shortcut" }
    if ($root.GetFiles('*.lnk').Length -ne 1) { throw "Staging file left after $Reason test" }
}

try {
    $env:FF_SHORTCUT_TEST_ROOT = $root.FullName
    [IO.File]::WriteAllText($target, 'fixture')
    [IO.File]::Copy((Resolve-Path -LiteralPath "$PSScriptRoot\..\app\Assets\FluentFind.ico").Path, $icon)
    $shell = New-Object -ComObject WScript.Shell
    $entry = $shell.CreateShortcut($file)
    try {
        $entry.TargetPath = $raw
        $entry.Arguments = '--test "参数 带空格"'
        $entry.WorkingDirectory = $root.FullName
        $entry.Description = '快捷方式元数据验证'
        $entry.WindowStyle = 7
        $entry.Hotkey = 'Ctrl+Alt+F11'
        $entry.Save()
    } finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($entry) }

    $metadata = Get-LinkMetadata
    Assert-TestIcon '' 0
    $link = Open-TestLink
    try {
        $link.SetIcon($icon, -7)
        Assert-TestIcon $icon -7
        if ((Get-LinkMetadata) -cne $metadata) { throw 'Editing the icon changed unrelated fields' }
        $stale = Open-TestLink
        try {
            $link.SetIcon($icon, 4)
            Assert-TestIcon $icon 4
            Assert-WriteRefused $stale 'concurrently changed'
        } finally { $stale.Dispose() }
        $lock = [IO.File]::OpenRead($file)
        try { Assert-WriteRefused $link 'locked' }
        finally { $lock.Dispose() }
        $link.SetIcon('', 0)
        Assert-TestIcon '' 0
        if ((Get-LinkMetadata) -cne $metadata) { throw 'Clearing the icon changed unrelated fields' }
    } finally { $link.Dispose() }

    [IO.File]::Delete($target)
    $link = Open-TestLink
    try {
        $link.SetIcon($icon, 0)
        Assert-TestIcon $icon 0
    } finally { $link.Dispose() }
    if ($root.GetFiles('*.lnk').Length -ne 1) { throw 'Staging file left after successful edit' }
    'PASS  Raw and missing target, icon set/change/clear, metadata, stale writer, locked file and cleanup.'
} finally {
    if ($null -ne $shell) { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
    $env:FF_SHORTCUT_TEST_ROOT = $previous
    foreach ($fixture in $root.GetFiles()) { $fixture.Delete() }
    $root.Delete()
}
