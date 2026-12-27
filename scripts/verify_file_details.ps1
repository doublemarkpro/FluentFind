#requires -Version 7.7
# pwsh -NoProfile -File scripts\verify_file_details.ps1 [-AssemblyPath <FluentFind.dll>]
[CmdletBinding()]
param([string]$AssemblyPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($AssemblyPath) {
    $assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
} else {
    $source = Get-Content -Raw -LiteralPath "$PSScriptRoot\..\app\FileDetails.cs" -Encoding utf8
    $assembly = (Add-Type -TypeDefinition $source -PassThru)[0].Assembly
}
$loader = $assembly.GetType('FluentFind.FileDetailLoader', $true)

function Read-Details([string]$Path) {
    $task = $loader::ReadAsync($Path, [Threading.CancellationToken]::None)
    $task.WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
}

$root = [IO.Directory]::CreateTempSubdirectory('FluentFind-details-')
$folder = [IO.Path]::Combine($root.FullName, '子目录' + ('x' * 160))
$file = [IO.Path]::Combine($folder, ('测试' * 45) + '.txt')
try {
    [void][IO.Directory]::CreateDirectory($folder)
    [IO.File]::WriteAllText($file, 'fixture')
    [IO.File]::SetCreationTimeUtc($file, [datetime]'2023-02-03T04:05:00Z')
    [IO.File]::SetLastAccessTimeUtc($file, [datetime]'2025-11-12T13:14:00Z')
    [IO.File]::SetAttributes($file, [IO.FileAttributes]'ReadOnly,Hidden,Archive')
    $created = [IO.File]::GetCreationTime($file).ToString('yyyy/MM/dd  HH:mm')
    $accessed = [IO.File]::GetLastAccessTime($file).ToString('yyyy/MM/dd  HH:mm')
    # The loader must not require a readable file handle.
    $lock = [IO.File]::Open($file, 'Open', 'Read', 'None')
    try {
        foreach ($name in $file, ('\\?\' + $file)) {
            $details = Read-Details $name
            if ($details.Created -ne $created -or $details.Accessed -ne $accessed -or $details.Attributes -notlike '*RHA*') {
                throw "Unexpected details for long Unicode path: $details"
            }
        }
    } finally { $lock.Dispose() }
    $directory = Read-Details $folder
    if (!$directory.Attributes.Contains('D') -or $directory.Created -ne [IO.Directory]::GetCreationTime($folder).ToString('yyyy/MM/dd  HH:mm')) {
        throw "Directory metadata mismatch: $directory"
    }
    $canceled = [Threading.CancellationToken]::new($true)
    if (!$loader::ReadAsync($file, $canceled).IsCanceled) { throw 'Pre-cancellation ignored' }
    $tasks = [Collections.Generic.List[Threading.Tasks.Task]]::new()
    foreach ($batch in 1..32) {
        $source = [Threading.CancellationTokenSource]::new()
        try {
            foreach ($row in 1..64) { $tasks.Add($loader::ReadAsync($file, $source.Token)) }
            $source.Cancel()
        } finally { $source.Dispose() }
    }
    if ((Read-Details $file).Created -ne $created -or $tasks.Where({ !$_.IsCompletedSuccessfully -and !$_.IsCanceled }).Count) {
        throw 'An obsolete request remained pending or blocked the current row'
    }
    [IO.File]::SetAttributes($file, [IO.FileAttributes]::Normal)
    [IO.File]::Delete($file)
    foreach ($name in $file, 'relative.txt', '') {
        $missing = Read-Details $name
        if ($missing.Created -ne '—' -or $missing.Accessed -ne '—' -or $missing.Attributes -ne '—') {
            throw 'Unavailable path returned stale metadata'
        }
    }
    "PASS  Local dates, attributes, exclusive lock, directory, long Unicode paths, $($tasks.Count) recycled requests and missing files."
} finally {
    if ([IO.File]::Exists($file)) {
        [IO.File]::SetAttributes($file, [IO.FileAttributes]::Normal)
        [IO.File]::Delete($file)
    }
    if ([IO.Directory]::Exists($folder)) { [IO.Directory]::Delete($folder) }
    $root.Delete()
}
