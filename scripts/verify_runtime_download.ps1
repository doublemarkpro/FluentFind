#requires -Version 7.0
# Tests the actual downloader, never starts any of the downloaded installers.
[CmdletBinding(DefaultParameterSetName='Cached')]
param(
    [Parameter(ParameterSetName='Cached')]
    [string]$SourceDir = "$PSScriptRoot\..\artifacts\setup-deps",
    [Parameter(Mandatory,ParameterSetName='Live')]
    [switch]$Live
)
$ErrorActionPreference = 'Stop'
$work = [IO.Directory]::CreateTempSubdirectory('FluentFind-download-test-')
try {
    $source = if ($Live) { 'live' } else { (Resolve-Path -LiteralPath $SourceDir).Path }
    $test = Join-Path $work.FullName 'Check.cs'
    $exe = Join-Path $work.FullName 'Check.exe'
    @'
using System;
using System.IO;
using System.Threading;

class Check
{
    static void Assert(bool ok, string what)
    {
        if (!ok) throw new Exception(what);
    }

    static void Test(string source, string kind, string filename)
    {
        string target = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filename);
        Assert(RuntimeDownload.Download(kind, new CancellationToken(true)) == 2 &&
            !File.Exists(target), kind + " cancellation");

        if (source == "live")
            Assert(RuntimeDownload.Download(kind, CancellationToken.None) == 0, kind + " download");
        else
            File.Copy(Path.Combine(source, filename), target);

        Assert(RuntimeDownload.Verify(kind, target), kind + " verification");
        Assert(!RuntimeDownload.Verify(kind == "vc" ? "dotnet" : "vc", target), "incorrect package");
        Console.WriteLine("PASS {0} {1:N0} bytes, SHA-256 and Microsoft signature", kind, new FileInfo(target).Length);
        using (var stream = File.Open(target, FileMode.Open, FileAccess.ReadWrite))
        {
            int value = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(value ^ 1));
        }
        Assert(!RuntimeDownload.Verify(kind, target), kind + " same-length corruption");
        using (var stream = File.OpenWrite(target)) stream.SetLength(1);
        Assert(!RuntimeDownload.Verify(kind, target), kind + " truncated file");
        File.Delete(target);
        Console.WriteLine("PASS {0} cancellation, wrong file, corruption, truncation", kind);
    }

    static int Main(string[] args)
    {
        try
        {
            Assert(RuntimeDownload.Download("unknown", CancellationToken.None) == 1, "unknown package");
            Test(args[0], "vc", "vc_redist.x64.exe");
            Test(args[0], "dotnet", "dotnet-11.exe");
            Test(args[0], "winapp", "WindowsAppRuntimeInstall-x64.exe");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
'@ | Set-Content -LiteralPath $test -Encoding utf8
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 /optimize+ /codepage:65001 /main:Check "/out:$exe" "$PSScriptRoot\..\installer\RuntimeDownload.cs" $test
    if ($LASTEXITCODE) { throw 'Compiler failed' }
    & $exe $source
    if ($LASTEXITCODE) { throw 'Runtime verification failed' }
} finally {
    foreach ($name in 'Check.cs','Check.exe','vc_redist.x64.exe','dotnet-11.exe','WindowsAppRuntimeInstall-x64.exe') {
        [IO.File]::Delete((Join-Path $work.FullName $name))
    }
    [IO.Directory]::Delete($work.FullName)
}
