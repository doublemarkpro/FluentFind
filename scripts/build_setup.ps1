#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$OutputDir = "$PSScriptRoot\..\artifacts",
    [string]$Compiler = $env:MAKENSIS,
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

# Generate explicit File/Delete instructions only for the checked release.
# Never recurse over a developer's output or a user's installation directory.
$work = [IO.Directory]::CreateTempSubdirectory('FluentFind-package-')
try {
    # Use the inbox .NET Framework so the downloader runs before .NET 11 is installed.
    $downloader = Join-Path $work.FullName 'RuntimeDownload.exe'
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$downloader" "$PSScriptRoot\..\installer\RuntimeDownload.cs"
    if ($LASTEXITCODE -ne 0) { throw 'Runtime downloader build failed' }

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
        "/DOUTPUT=$root\$filename","/DDOWNLOADER=$downloader","/DPAYLOAD=$payload","/DREMOVAL=$removal")
    if ($TestBuild) { $flags += '/DTEST_BUILD' }
    & $Compiler @flags "$PSScriptRoot\..\installer\FluentFind.nsi"
    if ($LASTEXITCODE -ne 0) { throw 'NSIS build failed' }
    if ((Get-Item -LiteralPath "$root\$filename").Length -gt (Get-Item -LiteralPath "$root\FluentFind-win-x64.zip").Length + 1MB) {
        throw 'Setup unexpectedly exceeds the portable package size. Check for bundled installers.'
    }
    Write-Host "Built $root\$filename"
} finally {
    foreach ($file in @('files.nsh','remove.nsh','RuntimeDownload.exe')) { [IO.File]::Delete((Join-Path $work.FullName $file)) }
    [IO.Directory]::Delete($work.FullName)
}
