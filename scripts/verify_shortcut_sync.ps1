#requires -Version 7.7
# pwsh -NoProfile -STA -File scripts\verify_shortcut_sync.ps1
# Use genuine Shell links under one private directory. Never resolve the user's
# Desktop, Programs or pinned folders, or launch the application or a shortcut.
using namespace System.IO
using namespace System.Runtime.InteropServices

[CmdletBinding()]
param([string]$AssemblyPath = "$PSScriptRoot\..\artifacts\FluentFind\FluentFind.dll")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or [Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') {
    throw 'Run this test on Windows with pwsh -NoProfile -STA.'
}
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$syncType = $assembly.GetType('FluentFind.ShortcutIconSync', $true)
$encoder = $assembly.GetType('FluentFind.ShortcutIconFile', $true)
$ctor = $syncType.GetConstructor([type[]]@([string], [string], [string], [string], [string]))
$apply = $syncType.GetMethod('Apply', [type[]]@([Nullable[uint32]]))
if (!$ctor -or !$apply -or $apply.ReturnType -ne [int]) { throw 'Unexpected ShortcutIconSync API' }

function New-TestLink([string]$Path, [string]$Target, [string]$Icon = '', [int]$Index = 0) {
    [void][Directory]::CreateDirectory([Path]::GetDirectoryName($Path))
    $link = $shell.CreateShortcut($Path)
    try {
        $link.TargetPath = $Target
        $link.Arguments = '--example "含 空格"'
        $link.WorkingDirectory = [Path]::GetDirectoryName($Target)
        $link.Description = [Path]::GetFileNameWithoutExtension($Path)
        $link.WindowStyle = 7
        if ($Icon) { $link.IconLocation = "$Icon,$Index" }
        $link.Save()
    } finally { [void][Marshal]::FinalReleaseComObject($link) }
}

function Get-LinkStamp([string]$Path) {
    "$([File]::GetLastWriteTimeUtc($Path).Ticks):$((Get-FileHash -LiteralPath $Path).Hash)"
}

function Assert-LinkSync([Nullable[uint32]]$Seed, [int]$Expected) {
    $before = @{}
    if (!$Expected) {
        foreach ($path in $managed) { $before[$path] = Get-LinkStamp $path }
    }
    $count = $apply.Invoke($sync, [object[]]@($Seed))
    if ($sync.Failures) { throw "Seed '$Seed' reported $($sync.Failures) shortcut errors" }
    if ($null -ne $Seed) {
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($encoder::Encode($Seed)))
    }
    foreach ($path in $managed) {
        if (!$Expected -and $before[$path] -cne (Get-LinkStamp $path)) { throw "Unnecessary rewrite of $path" }
        $link = $shell.CreateShortcut($path)
        try {
            if ($link.TargetPath -ne $exe -or $link.Arguments -cne '--example "含 空格"' -or
                $link.WorkingDirectory -ne $install -or $link.WindowStyle -ne 7 -or
                $link.Description -cne [Path]::GetFileNameWithoutExtension($path)) {
                throw "Shortcut metadata changed in $path"
            }
            $icon = ($link.IconLocation -replace ',\s*0$', '').Trim('"')
            if ($null -eq $Seed) {
                if ($icon -ne $original[$path]) { throw "Original icon not restored in $path" }
            } elseif (![Path]::IsPathFullyQualified($icon) -or
                ![Path]::GetFullPath($icon).StartsWith("$cache\", [StringComparison]::OrdinalIgnoreCase) -or
                [Path]::GetExtension($icon) -ne '.ico' -or (Get-FileHash -LiteralPath $icon).Hash -cne $digest) {
                throw "Missing or incorrect cached icon in $path for seed $Seed"
            }
        } finally { [void][Marshal]::FinalReleaseComObject($link) }
    }
    foreach ($path in $untouched.Keys) {
        if ($untouched[$path] -cne (Get-LinkStamp $path)) { throw "Unexpected change to $path" }
    }
    if (@(Get-ChildItem -LiteralPath $root -Recurse -Force -Filter *.lnk -File).Count -ne $linkCount) {
        throw 'Sync created or removed a shortcut'
    }
    if ($count -ne $Expected) { throw "Seed '$Seed' wrote $count links, expected $Expected" }
}

$artifacts = Get-Item -LiteralPath "$PSScriptRoot\..\artifacts"
if ($artifacts.Attributes -band [FileAttributes]::ReparsePoint) { throw 'Unsafe artifacts directory' }
$id = "verify-sync-$([Guid]::NewGuid().ToString('N'))"
$root = (New-Item -Path (Join-Path $artifacts.FullName $id) -ItemType Directory).FullName
$shell = $null
try {
    $shell = New-Object -ComObject WScript.Shell
    $install = "$root\App A"
    $exe = "$install\FluentFind.exe"
    $asset = "$install\Assets\FluentFind.ico"
    $other = "$root\App B\FluentFind.exe"
    $custom = "$root\App B\Assets\FluentFind.ico"
    foreach ($target in $exe, $other) {
        [void][Directory]::CreateDirectory("$([Path]::GetDirectoryName($target))\Assets")
        [File]::WriteAllBytes($target, [byte[]]@())
    }
    [File]::WriteAllBytes($asset, $encoder::Encode(0x005ECC))
    [File]::WriteAllBytes($custom, $encoder::Encode(0xFCA117))
    $desktop = "$root\Desktop"
    $programs = "$root\Programs"
    $pinned = "$root\User Pinned"
    $cache = "$root\Cache"
    $parameters = [object[]]@($exe, $desktop, $programs, $pinned, $cache)
    $managed = @(
        "$desktop\自定义名称.lnk"
        "$programs\FluentFind.lnk"
        "$pinned\TaskBar\FluentFind (2).lnk"
        "$pinned\ImplicitAppShortcuts\1234abcd\搜索.lnk"
    )
    $original = @{ $managed[0] = ''; $managed[1] = $exe; $managed[2] = $asset; $managed[3] = '' }
    foreach ($path in $managed) { New-TestLink $path $exe $original[$path] }
    New-TestLink "$desktop\FluentFind.lnk" $other
    New-TestLink "$pinned\TaskBar\Custom.lnk" $exe $custom
    New-TestLink "$desktop\Another icon.lnk" $exe $exe 1
    New-TestLink "$desktop\Nested\FluentFind.lnk" $exe
    New-TestLink "$programs\Other.lnk" $exe
    New-TestLink "$pinned\Other\FluentFind.lnk" $exe
    New-TestLink "$root\Outside.lnk" $exe
    $links = @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter *.lnk)
    $linkCount = $links.Count
    $untouched = @{}
    foreach ($file in $links) {
        if ($file.FullName -notin $managed) { $untouched[$file.FullName] = Get-LinkStamp $file.FullName }
    }
    foreach ($file in $exe, $other, $asset, $custom) { $untouched[$file] = Get-LinkStamp $file }

    $sync = $ctor.Invoke($parameters)
    Assert-LinkSync $null 0
    Assert-LinkSync 0x5619A5 $managed.Count
    Assert-LinkSync 0x5619A5 0
    # A repaired installation can recreate the Programs link before restarting.
    New-TestLink $managed[1] $exe $exe
    $sync = $ctor.Invoke($parameters)
    Assert-LinkSync 0x5619A5 1
    Assert-LinkSync 0xCF5912 $managed.Count
    $sync = $ctor.Invoke($parameters)
    Assert-LinkSync $null $managed.Count
    Assert-LinkSync $null 0
    "PASS $linkCount shortcuts, desktop, menu, taskbar, implicit pins, repair, recolor, restart, reset and ownership"
} finally {
    if ($shell) { [void][Marshal]::FinalReleaseComObject($shell) }
    $folder = Get-Item -LiteralPath $root
    if ($folder.Parent.FullName -ne $artifacts.FullName -or $folder.Name -cne $id -or
        $folder.Attributes -band [FileAttributes]::ReparsePoint) { throw 'Unsafe sandbox cleanup' }
    Remove-Item -LiteralPath $folder.FullName -Recurse -Force
}
