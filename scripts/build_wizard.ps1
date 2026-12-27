#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Output,
    [switch]$TestBuild
)
$ErrorActionPreference = 'Stop'
$framework = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$src = (Resolve-Path "$PSScriptRoot\..\installer").Path
$flags = @('/nologo','/target:winexe','/platform:x64','/optimize+','/codepage:65001',"/out:$Output",
    "/lib:$framework\WPF",'/reference:WindowsBase.dll,PresentationFramework.dll,PresentationCore.dll,System.Xaml.dll',
    "/win32icon:$src\..\app\Assets\FluentFind.ico","/win32manifest:$src\Wizard.manifest",
    "/resource:$src\Wizard.xaml,Wizard.xaml","/resource:$src\Artwork.xaml,Artwork.xaml")
if ($TestBuild) { $flags += '/define:TEST_BUILD' }
& "$framework\csc.exe" @flags "$src\Wizard.cs" "$src\FolderPicker.cs" "$src\RuntimeDownload.cs"
if ($LASTEXITCODE -ne 0) { throw 'Setup wizard build failed' }
