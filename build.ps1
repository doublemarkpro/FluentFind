[CmdletBinding()]
param([switch]$Offline,[switch]$SkipTests)
$ErrorActionPreference='Stop'
$priorOffline=$env:CARGO_NET_OFFLINE
Push-Location -LiteralPath $PSScriptRoot
try {
    $cargo=if (Test-Path "$HOME\.cargo\bin\cargo.exe") { "$HOME\.cargo\bin\cargo.exe" } else { (Get-Command cargo.exe).Source }
    if ($Offline) { $env:CARGO_NET_OFFLINE="true" }
    if (-not $SkipTests) {
        & $cargo test --manifest-path engine\Cargo.toml --locked --release
        if ($LASTEXITCODE -ne 0) {throw 'Rust tests failed.'}
    }
    $restoreFlags = if ($Offline) { @('-p:NuGetAudit=false','-p:RestoreIgnoreFailedSources=true') } else { @() }
    dotnet publish .\app\FluentFind.csproj -c Release -r win-x64 --self-contained false -o .\artifacts\FluentFind @restoreFlags
    if ($LASTEXITCODE -ne 0) {throw 'WinUI publish failed. Close the published app before rebuilding.'}
    foreach ($relative in @('FluentFind.exe','FluentFind.pri','MainWindow.xbf','ResultRow.xbf','SettingsPanel.xbf','fluentfind-engine.exe','fluentfind-ntfs.exe','PINYIN-NOTICE.txt','Assets\FluentFind.ico')) {
        if (-not (Test-Path -LiteralPath ".\artifacts\FluentFind\$relative")) {throw "Package is missing $relative"}
    }
    Compress-Archive -LiteralPath .\artifacts\FluentFind -DestinationPath .\artifacts\FluentFind-win-x64.zip -Force
    Write-Host "Ready: $PSScriptRoot\artifacts\FluentFind\FluentFind.exe"
} finally {
    $env:CARGO_NET_OFFLINE=$priorOffline
    Pop-Location
}
