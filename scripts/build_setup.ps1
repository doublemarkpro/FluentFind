#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$OutputDir = "$PSScriptRoot\..\artifacts",
    [string]$Dependencies = "$PSScriptRoot\..\artifacts\setup-deps",
    [string]$Compiler = $env:MAKENSIS,
    [switch]$Offline,
    [switch]$TestBuild
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $OutputDir).Path
$manifest = Get-Content -Raw -LiteralPath "$root\FluentFind-win-x64.json" | ConvertFrom-Json
$version = ([xml](Get-Content -Raw -LiteralPath "$PSScriptRoot\..\app\FluentFind.csproj")).Project.PropertyGroup.Version
if ($manifest.schema -ne 1 -or $version -notmatch '^\d+\.\d+\.\d+$' -or $manifest.version -ne $version -or
    (Get-FileHash -LiteralPath "$root\FluentFind-win-x64.zip").Hash -ne $manifest.sha256) { throw 'Build the matching portable package first.' }

if (!$Compiler) {
    $installed = Get-Command makensis.exe -ErrorAction SilentlyContinue
    $Compiler = @($installed.Source, "${env:ProgramFiles(x86)}\NSIS\makensis.exe",
        "$env:ProgramFiles\NSIS\makensis.exe", "$env:LOCALAPPDATA\tauri\NSIS\makensis.exe") |
        Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (!$Compiler) { throw 'Install NSIS 3 with Chinese language files, or set MAKENSIS to makensis.exe.' }
$Compiler = (Resolve-Path -LiteralPath $Compiler).Path
$Dependencies = [IO.Path]::GetFullPath($Dependencies)
function Get-Redistributable([string]$name, [string]$url, [string]$hash) {
    $file = Join-Path $Dependencies $name
    if (!(Test-Path -LiteralPath $file)) {
        if ($Offline) { throw "Offline setup build needs $file" }
        $tmp = "$file.$([guid]::NewGuid().ToString('N')).tmp.exe"
        Invoke-WebRequest -Uri $url -OutFile $tmp -TimeoutSec 600
        if ((Get-FileHash -LiteralPath $tmp).Hash -ne $hash) { throw "Unexpected $name digest. Review the new Microsoft release before updating the pin." }
        [IO.File]::Move($tmp, $file)
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $file
    if ((Get-FileHash -LiteralPath $file).Hash -ne $hash -or $signature.Status -ne 'Valid' -or
        $signature.SignerCertificate.Subject -notmatch '(?:^|, )O=Microsoft Corporation(?:,|$)') { throw "Unverified runtime: $name" }
}
if (!$TestBuild) {
    $null = [IO.Directory]::CreateDirectory($Dependencies)
    Get-Redistributable 'dotnet-11.exe' 'https://builds.dotnet.microsoft.com/dotnet/Runtime/11.0.1/dotnet-runtime-11.0.1-win-x64.exe' '5F007D8943C9D330FB229468A91E89AAE7E56842772056FD01D306E8D52E60E6'
    Get-Redistributable 'WindowsAppRuntimeInstall-x64.exe' 'https://aka.ms/windowsappsdk/2.7/2.7.2/windowsappruntimeinstall-x64.exe' '868F590FB7C3D714F00DE4131B2C2B7108147FE3F52E4C6CB00A343918305F4F'
    Get-Redistributable 'vc_redist.x64.exe' 'https://aka.ms/vc14/vc_redist.x64.exe' '7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835'
}

# Generate explicit File/Delete instructions only for the checked release.
# Never recurse over a developer's output or a user's installation directory.
$work = [IO.Directory]::CreateTempSubdirectory('FluentFind-package-')
try {
    $install = [Collections.Generic.List[string]]::new()
    $remove = [Collections.Generic.List[string]]::new()
    $size = 0
    $source = "$root\FluentFind"
    foreach ($entry in $manifest.files) {
        if ($entry.path -cnotmatch '\A(?:(?:updater|Assets)/)?[a-zA-Z0-9_-][a-zA-Z0-9._-]*\z') { throw 'Unexpected package path' }
        $relative = $entry.path.Replace('/','\')
        if ((Get-FileHash -LiteralPath "$source\$relative").Hash -ne $entry.sha256) { throw "Content changed: $relative" }
        $folder = [IO.Path]::GetDirectoryName($relative)
        $install.Add(('SetOutPath "$INSTDIR\{0}"' -f $folder))
        $install.Add(('File "{0}\{1}"' -f $source.Replace('$','$$'), $relative))
        $remove.Add(('Delete "$INSTDIR\{0}"' -f $relative))
        $size += $entry.size
    }
    $payload = "$($work.FullName)\files.nsh"
    $removal = "$($work.FullName)\remove.nsh"
    $install | Set-Content -LiteralPath $payload -Encoding utf8BOM
    $remove | Set-Content -LiteralPath $removal -Encoding utf8BOM
    $filename = if ($TestBuild) { 'FluentFind-Setup-test.exe' } else { 'FluentFind-Setup-x64.exe' }
    $flags = @('/V2','/INPUTCHARSET','UTF8',"/DVERSION=$version","/DKIB=$([math]::Ceiling($size/1024))",
        "/DOUTPUT=$root\$filename","/DDEPS=$Dependencies","/DPAYLOAD=$payload","/DREMOVAL=$removal")
    if ($TestBuild) { $flags += '/DTEST_BUILD' }
    & $Compiler @flags "$PSScriptRoot\..\installer\FluentFind.nsi"
    if ($LASTEXITCODE -ne 0) { throw 'NSIS build failed' }
    Write-Host "Built $root\$filename"
} finally {
    foreach ($file in @('files.nsh','remove.nsh')) { [IO.File]::Delete((Join-Path $work.FullName $file)) }
    [IO.Directory]::Delete($work.FullName)
}
