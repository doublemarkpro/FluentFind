#requires -Version 7.4
# pwsh -NoProfile -File scripts\verify_setup.ps1
# Only the TEST_BUILD installer writes to this private key and TestMenu.
[CmdletBinding()]
param(
    [string]$SourceDir = "$PSScriptRoot\..\artifacts",
    [switch]$UseInstalledRuntimes,
    [switch]$CheckShortcutIcons
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Assert-Setup([bool]$ok, [string]$message) {
    if (!$ok) { throw $message }
}

$artifacts = Get-Item -LiteralPath "$PSScriptRoot\..\artifacts"
$source = Get-Item -LiteralPath $SourceDir
Assert-Setup ($source.FullName -eq $artifacts.FullName -or $source.Parent.FullName -eq $artifacts.FullName) 'Expected artifacts or a direct build subdirectory'
$setup = Get-Item -LiteralPath "$($source.FullName)\FluentFind-Setup-test.exe"
$json = Get-Item -LiteralPath "$($source.FullName)\FluentFind-win-x64.json"
foreach ($item in $artifacts, $source, $setup, $json) {
    Assert-Setup (!($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Refusing a linked build path'
}
Assert-Setup ($setup.VersionInfo.FileDescription -ceq 'FluentFind Setup TEST_BUILD') 'Expected the isolated TEST_BUILD installer'
$manifest = Get-Content -Raw -LiteralPath $json.FullName | ConvertFrom-Json
Assert-Setup ($manifest.schema -eq 1 -and $manifest.files.Count -gt 0) 'Unexpected package manifest'
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($file in $manifest.files) {
    Assert-Setup ($file.path -cmatch '\A[A-Za-z0-9_-][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*\z' -and
        $paths.Add($file.path)) 'Invalid or duplicate package path'
}
foreach ($name in 'FluentFind.exe','App.xbf','PINYIN-NOTICE.txt','updater/FluentFind.Update.exe') {
    Assert-Setup ($paths.Contains($name)) "Missing package entry $name"
}

$id = [guid]::NewGuid().ToString('N')
$sandbox = Join-Path $artifacts.FullName "verify-setup-$id"
$key = 'Software\FluentFindSetupTests'
$run = "HKEY_CURRENT_USER\$key\Run"
$hkcu = [Microsoft.Win32.Registry]::CurrentUser
$other = '"' + $sandbox + '\Portable Copy\FluentFind.exe" --startup'
$personal = 'personal.txt', 'Assets\notes.txt', 'updater\private.txt', 'TestMenu\other.txt'

function Invoke-Setup([switch]$Uninstall, [ValidateRange(0,7)][int]$Missing = 0,
                      [int]$ProbeCode = 0, [string]$Target = $install) {
    $exe = if ($Uninstall) { "$install\Uninstall.exe" } else { $setup.FullName }
    # NSIS takes the rest of the raw command line as an unquoted absolute path.
    $arguments = if ($Uninstall) { "/S _?=$install" }
                 elseif ($ProbeCode) { "/S /PROBE /TESTMISSING=$Missing /D=$Target" }
                 elseif ($UseInstalledRuntimes -and !$Missing) { "/S /D=$install" }
                 else { "/S /TESTMISSING=$Missing /D=$install" }
    $expected = if ($ProbeCode) { $ProbeCode } elseif ($Missing) { 2 } else { 0 }
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -WorkingDirectory $sandbox -WindowStyle Hidden -PassThru -Wait
    Assert-Setup ($process.ExitCode -eq $expected) "$exe $arguments returned $($process.ExitCode), expected $expected"
}

function Assert-EmptyRegistration {
    $entry = $hkcu.OpenSubKey($key)
    try {
        Assert-Setup ($entry.SubKeyCount -eq 0 -and $entry.ValueCount -eq 1 -and $entry.GetValue('Owner') -ceq $id) 'Unexpected setup registry change'
    } finally { $entry.Dispose() }
}

function Assert-Installed {
    $dir = Get-Item -LiteralPath $install
    Assert-Setup ($dir.Parent.FullName -eq $sandbox -and !($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        !(Get-ChildItem -LiteralPath $install -Attributes ReparsePoint -Recurse -Force)) 'Unexpected installation link'
    Assert-Setup ([IO.File]::Exists("$install\Uninstall.exe")) 'Missing uninstaller'
    foreach ($file in $manifest.files) {
        $item = Get-Item -LiteralPath "$install\$($file.path)" -Force
        Assert-Setup ($item.Length -eq $file.size -and (Get-FileHash -LiteralPath $item.FullName).Hash -eq $file.sha256) "Invalid payload $($file.path)"
    }
    $entry = $hkcu.OpenSubKey("$key\Uninstall")
    Assert-Setup ($null -ne $entry) 'Missing test uninstall registration'
    try {
        Assert-Setup ($entry.GetValue('DisplayVersion') -eq $manifest.version) 'Incorrect registered version'
        Assert-Setup ($entry.GetValue('InstallLocation') -eq $install) 'Incorrect install directory'
        Assert-Setup ($entry.GetValue('UninstallString') -eq ('"' + $install + '\Uninstall.exe"')) 'Incorrect uninstall command'
    } finally { $entry.Dispose() }
    $link = "$install\TestMenu\FluentFind.lnk"
    Assert-Setup ([IO.File]::Exists($link)) 'Missing test menu shortcut'
    if ($CheckShortcutIcons) {
        # Load the build copy so no file in the installation is held open.
        $dll = [Reflection.Assembly]::LoadFrom("$($source.FullName)\FluentFind\FluentFind.dll")
        $sync = [Activator]::CreateInstance($dll.GetType('FluentFind.ShortcutIconSync', $true),
            [object[]]@("$install\FluentFind.exe","$sandbox\Desktop","$install\TestMenu","$sandbox\Pinned","$sandbox\Icons"))
        [void]$sync.Apply([uint32]0x7140BB)
        Assert-Setup ($sync.Failures -eq 0) 'Failed to theme the installed shortcut'
    }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($link)
    try {
        Assert-Setup ($shortcut.TargetPath -eq "$install\FluentFind.exe") 'Wrong shortcut target'
        if ($CheckShortcutIcons) {
            $path = $shortcut.IconLocation -replace ',\s*0$', ''
            Assert-Setup ($path.StartsWith("$sandbox\Icons\") -and $path.EndsWith('7140BB.ico') -and
                [IO.File]::Exists($path)) 'Installer shortcut did not obtain the expected icon'
            Write-Host "PASS themed installer shortcut ($case)"
        }
    }
    finally {
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shortcut)
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    }
}

function Assert-PersonalFiles {
    foreach ($name in $personal) {
        Assert-Setup ([IO.File]::ReadAllText("$install\$name") -ceq $id) "User file changed: $name"
    }
}

$created = $false
$mutex = [Threading.Mutex]::new($true, 'Local\FluentFindSetupTests', [ref]$created)
if (!$created) { $mutex.Dispose(); throw 'Another setup test is running' }
try {
    Assert-Setup (!(Test-Path -LiteralPath "HKCU:\$key")) 'Existing test registry key, refusing to overwrite'
    [Microsoft.Win32.Registry]::SetValue("HKEY_CURRENT_USER\$key", 'Owner', $id)
    [void](New-Item -ItemType Directory -Path $sandbox)
    foreach ($missing in 0..7) {
        $install = "$sandbox\缺少运行库 $missing"
        Invoke-Setup -Missing $missing -ProbeCode (10 + $missing)
        Assert-Setup (!(Get-ChildItem -LiteralPath $sandbox -Force)) "Probe $missing created installation files"
        Assert-EmptyRegistration
        if (!$missing) { continue }
        Invoke-Setup -Missing $missing
        Assert-Setup (!(Get-ChildItem -LiteralPath $sandbox -Force)) "Missing runtime $missing left installation files"
        Assert-EmptyRegistration
    }
    Write-Host "PASS all probe masks (10-17) and seven missing-runtime combinations (2) without installing"
    $install = (New-Item -ItemType Directory -Path "$sandbox\非空目录").FullName
    [IO.File]::WriteAllText("$install\personal.txt", $id)
    Invoke-Setup -ProbeCode 25
    Assert-EmptyRegistration
    Assert-Setup (@(Get-ChildItem -LiteralPath $install -Force).Count -eq 1) 'Probe changed nonempty directory'
    [IO.File]::WriteAllText("$install\.ff-update.lock", $id)
    Invoke-Setup -ProbeCode 21
    Assert-EmptyRegistration
    Assert-Setup (@(Get-ChildItem -LiteralPath $install -Force).Count -eq 2 -and
        [IO.File]::ReadAllText("$install\.ff-update.lock") -ceq $id -and
        [IO.File]::ReadAllText("$install\personal.txt") -ceq $id) 'Probe changed locked directory'
    Write-Host 'PASS nonempty directory (25) and update lock (21)'
    foreach ($case in 'foreign','own') {
        $install = "$sandbox\测试 目录 $case"
        $own = '"' + $install + '\FluentFind.exe" --startup'
        Invoke-Setup
        if ($case -eq 'foreign') {
            $different = "$sandbox\其他安装位置"
            Invoke-Setup -ProbeCode 23 -Target $different
            Assert-Setup (!(Test-Path -LiteralPath $different)) 'Probe created a second installation directory'
            Write-Host 'PASS conflicting install location (23)'
        }
        Assert-Installed
        $startup = [Microsoft.Win32.Registry]::GetValue($run, 'FluentFind', $null)
        if ($case -eq 'foreign') {
            Assert-Setup ($null -eq $startup) 'Fresh install enabled startup'
        } else {
            Assert-Setup ($startup -ceq $other) 'Fresh install changed foreign startup'
        }
        foreach ($name in $personal) {
            [IO.File]::WriteAllText("$install\$name", $id)
        }
        [Microsoft.Win32.Registry]::SetValue($run, 'Unrelated', $id)
        [Microsoft.Win32.Registry]::SetValue($run, 'FluentFind', $own)
        if ($case -eq 'foreign') {
            [IO.File]::WriteAllText("$install\App.xbf", 'previous build')
            [IO.File]::Delete("$install\PINYIN-NOTICE.txt")
            Invoke-Setup
            Assert-Installed
            Assert-PersonalFiles
            Assert-Setup ([Microsoft.Win32.Registry]::GetValue($run, 'FluentFind', $null) -ceq $own) 'Upgrade changed startup'
            Write-Host "PASS install and in-place repair, $($manifest.files.Count) file hashes, menu and startup"
            [Microsoft.Win32.Registry]::SetValue($run, 'FluentFind', $other)
        }
        Invoke-Setup -Uninstall
        Assert-PersonalFiles
        Assert-Setup (!(Test-Path -LiteralPath "HKCU:\$key\Uninstall")) 'Uninstall registration remains'
        Assert-Setup ([Microsoft.Win32.Registry]::GetValue($run, 'Unrelated', $null) -ceq $id) 'Unrelated value removed'
        $startup = [Microsoft.Win32.Registry]::GetValue($run, 'FluentFind', $null)
        if ($case -eq 'foreign') { Assert-Setup ($startup -ceq $other) 'Removed foreign startup' }
        else { Assert-Setup ($null -eq $startup) 'Own startup remains' }
        # _?= runs the uninstaller in place, so its own image can remain locked.
        foreach ($item in Get-ChildItem -LiteralPath $install -File -Recurse -Force) {
            $relative = [IO.Path]::GetRelativePath($install, $item.FullName)
            Assert-Setup ($relative -in $personal -or $relative -eq 'Uninstall.exe') "Leftover file $relative"
        }
        Write-Host "PASS uninstall, $case startup ownership and personal files"
    }
} finally {
    try {
        if ([Microsoft.Win32.Registry]::GetValue("HKEY_CURRENT_USER\$key", 'Owner', $null) -ceq $id) {
            foreach ($name in "$key\Run", "$key\Uninstall", $key) { $hkcu.DeleteSubKey($name, $false) }
        }
        if ([IO.Directory]::Exists($sandbox)) {
            $root = Get-Item -LiteralPath $sandbox
            Assert-Setup ($root.Parent.FullName -eq $artifacts.FullName -and $root.Name -ceq "verify-setup-$id" -and
                !($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Unsafe sandbox cleanup'
            Remove-Item -LiteralPath $root.FullName -Force -Recurse
        }
    } finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
}
