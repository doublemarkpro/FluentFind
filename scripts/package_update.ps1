#requires -Version 7.0
# pwsh -NoProfile -File scripts/package_update.ps1 -Version 0.6.0
# The full download and the update ranges share the same ZIP bytes.
using namespace System.IO
using namespace System.IO.Compression
using namespace System.IO.MemoryMappedFiles
using namespace System.Collections.Generic

[CmdletBinding()]
param(
    [string]$SourceDir = "$PSScriptRoot/../artifacts/FluentFind",
    [string]$OutputDir = "$PSScriptRoot/../artifacts",
    [Parameter(Mandatory)][ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\z')][string]$Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$zipName = 'FluentFind-win-x64.zip'
$jsonName = 'FluentFind-win-x64.json'
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$source = Get-Item -LiteralPath $SourceDir -Force
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
if ($source -isnot [DirectoryInfo] -or ($source.Attributes -band [FileAttributes]::ReparsePoint)) {
    throw 'SourceDir must be a published directory, not a link.'
}
$inside = [Path]::GetRelativePath($source.FullName, $destination)
if (![Path]::IsPathRooted($inside) -and $inside -notmatch '^\.\.([\\/]|$)') {
    throw 'OutputDir must be outside SourceDir.'
}
if ([version]::Parse($Version).ToString(3) -cne $Version) { throw 'Expected a canonical x.y.z version.' }

# Read only the literal alternatives of the installer's shared path policy.
# A policy change outside that grammar must stop packaging for review.
$policy = Get-Content -Raw -LiteralPath "$PSScriptRoot/../updater/ValidPath.cs"
$rule = [regex]::Match($policy, 'IsAllowed\(string relativePath\)\s*=>\s*relativePath\s+is\s+(?<paths>[^;]+);')
$literal = '"[A-Za-z0-9_-][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*"'
$paths = $rule.Groups['paths'].Value
if (!$rule.Success -or $paths -cnotmatch "\A$literal(?:\s+or\s+$literal)*\s*\z") {
    throw 'Cannot verify the updater path policy.'
}
$allowed = [HashSet[string]]::new([StringComparer]::Ordinal)
$folders = [HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($entry in [regex]::Matches($paths, $literal)) {
    $relative = $entry.Value.Trim('"')
    if ($relative -like '*.pdb') { continue }
    $null = $allowed.Add($relative)
    while ($relative.Contains('/')) {
        $relative = $relative.Substring(0, $relative.LastIndexOf('/'))
        $null = $folders.Add($relative)
    }
}

function Get-PackageFiles([DirectoryInfo]$Root) {
    $pending = [Stack[DirectoryInfo]]::new()
    $pending.Push($Root)
    $seen = [HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $total = 0L
    while ($pending.Count) {
        foreach ($item in $pending.Pop().EnumerateFileSystemInfos()) {
            $path = [Path]::GetRelativePath($Root.FullName, $item.FullName).Replace('\', '/')
            if (!$allowed.Contains($path) -and !$folders.Contains($path)) { continue }
            if ($item.Attributes -band [FileAttributes]::ReparsePoint) {
                throw "Unexpected link in published files: $path"
            }
            if ($item -is [DirectoryInfo]) {
                if (!$folders.Contains($path)) { throw "Expected a file: $path" }
                $pending.Push($item)
                continue
            }
            if (!$allowed.Contains($path)) { throw "Expected a directory: $path" }
            if (!$seen.Add($path)) { throw "Duplicate package path: $path" }
            $total += $item.Length
            if ($item.Length -gt 256MB -or $total -gt 512MB) { throw 'Update payload too large' }
            # Keep commonly changed binaries together for adjacent HTTP ranges.
            $group = switch -Regex ($path) {
                '^FluentFind\.|^[^/]+\.xbf$' { 0; break }
                '^Assets/'                   { 1; break }
                '^updater/'                  { 2; break }
                '^fluentfind-(engine|ntfs)\.exe$|^PINYIN-NOTICE\.txt$' { 3; break }
                default                      { 4 }
            }
            [pscustomobject]@{ Group = $group; Path = $path; File = $item }
        }
    }
}

function Get-PayloadHash([Stream]$Stream) {
    try { (Get-FileHash -InputStream $Stream -Algorithm SHA256).Hash.ToLowerInvariant() }
    finally { $Stream.Dispose() }
}

function Test-PackageRanges([string]$ZipPath, [object[]]$Files) {
    # The public ZipArchive API exposes central-directory lengths, but not
    # payload offsets. Walk the local headers in the seekable archive we wrote.
    $zip = $reader = $mapping = $null
    try {
        $zip = [ZipFile]::OpenRead($ZipPath)
        $reader = [BinaryReader]::new([File]::OpenRead($ZipPath))
        $mapping = [MemoryMappedFile]::CreateFromFile($ZipPath, [FileMode]::Open,
            [NullString]::Value, 0, [MemoryMappedFileAccess]::Read)
        if ($zip.Entries.Count -ne $Files.Count) { throw 'ZIP entry count mismatch' }
        for ($i = 0; $i -lt $Files.Count; $i++) {
            $file = $Files[$i]
            $entry = $zip.Entries[$i]
            $header = $reader.ReadBytes(30)
            if ($header.Length -ne 30 -or [BitConverter]::ToUInt32($header, 0) -ne 0x04034b50) {
                throw "Invalid ZIP local header for $($file.path)"
            }
            $flags = [BitConverter]::ToUInt16($header, 6)
            $file.method = [BitConverter]::ToUInt16($header, 8)
            $file.compressedSize = [BitConverter]::ToUInt32($header, 18)
            $size = [BitConverter]::ToUInt32($header, 22)
            $name = $utf8.GetString($reader.ReadBytes([BitConverter]::ToUInt16($header, 26)))
            $file.offset = $reader.BaseStream.Position + [BitConverter]::ToUInt16($header, 28)
            $end = $file.offset + $file.compressedSize
            # Only UTF-8 and compression-level flags are allowed. In particular,
            # reject encryption and data descriptors with deferred sizes.
            if (($flags -band 0xf7f9) -or $file.method -notin 0,8 -or
                $name -cne "FluentFind/$($file.path)" -or $entry.FullName -cne $name -or
                $size -ne $file.size -or $entry.Length -ne $size -or
                $file.compressedSize -ne $entry.CompressedLength -or $file.compressedSize -gt 128MB -or
                $end -gt $reader.BaseStream.Length -or
                ($file.method -eq 0 -and $size -ne $file.compressedSize)) {
                throw "Unexpected ZIP metadata for $($file.path)"
            }
            if ((Get-PayloadHash $entry.Open()) -cne $file.sha256) {
                throw "ZIP content mismatch for $name"
            }
            # Verify each HTTP range in isolation, without allowing a deflater
            # to read past its advertised compressed bytes into the next entry.
            $payload = if ($file.compressedSize -eq 0) { [MemoryStream]::new() }
            else { $mapping.CreateViewStream($file.offset, $file.compressedSize, [MemoryMappedFileAccess]::Read) }
            if ($file.method -eq 8) { $payload = [DeflateStream]::new($payload, [CompressionMode]::Decompress) }
            if ((Get-PayloadHash $payload) -cne $file.sha256) { throw "Range content mismatch for $name" }
            $reader.BaseStream.Position = $end
        }
        if ($reader.ReadUInt32() -ne 0x02014b50) { throw 'Missing ZIP central directory' }
    } finally {
        if ($mapping) { $mapping.Dispose() }
        if ($reader) { $reader.Dispose() }
        if ($zip) { $zip.Dispose() }
    }
}

$items = @(Get-PackageFiles $source | Sort-Object Group,Path -CaseSensitive -Culture en-US)
if (!$items.Count -or $items.Count -gt 512) { throw 'Empty or oversized package' }
$null = [Directory]::CreateDirectory($destination)
$stage = [Path]::Combine($destination, ".ff-package-$([guid]::NewGuid().ToString('N'))")
$zipTemp = "$stage.zip"
$jsonTemp = "$stage.json"
try {
    $zip = [ZipFile]::Open($zipTemp, [ZipArchiveMode]::Create, $utf8)
    try {
        $files = @(foreach ($item in $items) {
            $level = if ($item.File.Extension -in '.png','.jpg','.jpeg','.webp') { [CompressionLevel]::NoCompression }
                     else { [CompressionLevel]::Optimal }
            $null = [ZipFileExtensions]::CreateEntryFromFile($zip, $item.File.FullName, "FluentFind/$($item.Path)", $level)
            [ordered]@{
                path = $item.Path
                size = $item.File.Length
                sha256 = Get-PayloadHash ([File]::OpenRead($item.File.FullName))
                offset = 0
                compressedSize = 0
                method = 0
            }
        })
    } finally { $zip.Dispose() }
    $length = [FileInfo]::new($zipTemp).Length
    if ($length -gt 512MB) { throw 'Update archive too large' }
    Test-PackageRanges $zipTemp $files
    $manifest = [ordered]@{
        schema = 1
        version = $Version
        archive = $zipName
        size = $length
        sha256 = Get-PayloadHash ([File]::OpenRead($zipTemp))
        files = $files
    }
    [File]::WriteAllText($jsonTemp, (ConvertTo-Json -InputObject $manifest -Depth 5 -Compress), $utf8)
    [File]::Move($zipTemp, [Path]::Combine($destination, $zipName), $true)
    [File]::Move($jsonTemp, [Path]::Combine($destination, $jsonName), $true)
    Write-Host "Verified $($files.Count) files, $length ZIP bytes, version $Version"
} finally {
    [File]::Delete($zipTemp)
    [File]::Delete($jsonTemp)
}
