[CmdletBinding()]
param([switch]$Offline,[switch]$SkipTests,[switch]$Setup,[string]$OutputDir = "$PSScriptRoot\artifacts")
$ErrorActionPreference='Stop'
$priorOffline=$env:CARGO_NET_OFFLINE
$priorRustFlags=$env:CARGO_ENCODED_RUSTFLAGS
Push-Location -LiteralPath $PSScriptRoot
try {
    $cargo=if (Test-Path "$HOME\.cargo\bin\cargo.exe") { "$HOME\.cargo\bin\cargo.exe" } else { (Get-Command cargo.exe).Source }
    if ($Offline) { $env:CARGO_NET_OFFLINE="true" }
    # Rust panic locations retain dependency source paths even with stripped
    # symbols. Encoded arguments preserve spaces in Windows profile names.
    $rustFlags = @()
    if ($priorRustFlags) { $rustFlags += $priorRustFlags }
    elseif ($env:RUSTFLAGS) { $rustFlags += $env:RUSTFLAGS.Trim() -split '\s+' }
    $cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { "$HOME\.cargo" }
    $rustFlags += "--remap-path-prefix=$HOME=/_/home"
    $rustFlags += "--remap-path-prefix=$cargoHome=/_/cargo"
    $rustFlags += "--remap-path-prefix=$PSScriptRoot=/_/src"
    $env:CARGO_ENCODED_RUSTFLAGS = $rustFlags -join [char]31
    if (-not $SkipTests) {
        & $cargo test --manifest-path engine\Cargo.toml --locked --release
        if ($LASTEXITCODE -ne 0) {throw 'Rust tests failed.'}
    }
    $restoreFlags = if ($Offline) { @('-p:NuGetAudit=false','-p:RestoreIgnoreFailedSources=true') } else { @() }
    $publishFlags = @('-p:DebugType=None', '-p:DebugSymbols=false',
        '-p:CopyOutputSymbolsToPublishDirectory=false', "-p:PathMap=$PSScriptRoot=/_/src")
    $publish = Join-Path $OutputDir 'FluentFind'
    $version = ([xml](Get-Content -Raw app\FluentFind.csproj)).Project.PropertyGroup.Version
    dotnet publish .\app\FluentFind.csproj -c Release -r win-x64 --self-contained false -o $publish @restoreFlags @publishFlags
    if ($LASTEXITCODE -ne 0) {throw 'WinUI publish failed. Close the published app before rebuilding.'}
    dotnet publish .\updater\FluentFind.Update.csproj -c Release -r win-x64 --self-contained false -o "$publish\updater" @restoreFlags @publishFlags
    if ($LASTEXITCODE -ne 0) {throw 'Update helper publish failed.'}
    foreach ($relative in @('FluentFind.exe','FluentFind.pri','MainWindow.xbf','ResultRow.xbf','SettingsPanel.xbf','fluentfind-engine.exe','fluentfind-ntfs.exe','PINYIN-NOTICE.txt','Assets\FluentFind.ico')) {
        if (-not (Test-Path -LiteralPath "$publish\$relative")) {throw "Package is missing $relative"}
    }
    if (-not (Test-Path -LiteralPath "$publish\updater\FluentFind.Update.exe")) {throw 'Package is missing the update helper'}
    & .\scripts\package_update.ps1 -SourceDir $publish -OutputDir $OutputDir -Version $version
    if ($Setup) {
        & .\scripts\build_setup.ps1 -OutputDir $OutputDir -Offline:$Offline
    }
    Write-Host "Ready: $publish\FluentFind.exe"
} finally {
    $env:CARGO_NET_OFFLINE=$priorOffline
    $env:CARGO_ENCODED_RUSTFLAGS=$priorRustFlags
    Pop-Location
}
