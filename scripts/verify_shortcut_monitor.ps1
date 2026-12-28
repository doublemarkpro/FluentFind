#requires -Version 7.7
# Read the small and large icons returned by Windows Shell for local fixtures.
# Do not access real desktop, menu, pin or preference locations.
using namespace System.IO
using namespace System.Runtime.InteropServices
[CmdletBinding()]
param([string]$AssemblyPath = "$PSScriptRoot\..\artifacts\FluentFind\FluentFind.dll")

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne 'STA') { throw 'Use pwsh -STA' }
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AssemblyPath).Path)
$syncType = $assembly.GetType('FluentFind.ShortcutIconSync', $true)
$monitorType = $assembly.GetType('FluentFind.ShortcutIconMonitor', $true)
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class TestShellIcon
{
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    struct Info
    {
        public IntPtr Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=80)] public string Type;
    }
    [DllImport("shell32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern IntPtr SHGetFileInfoW(string path, uint attr, out Info data, uint size, uint flags);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr handle);
    public static IntPtr Read(string path, bool small)
    {
        var result = SHGetFileInfoW(path, 0, out var data, (uint)Marshal.SizeOf<Info>(), small ? 0x101u : 0x100u);
        if (result == IntPtr.Zero || data.Icon == IntPtr.Zero) throw new Exception("Shell did not return an icon.");
        return data.Icon;
    }
    public static int Errors;
    public static readonly Action Error = () => System.Threading.Interlocked.Increment(ref Errors);
}
"@

function Test-LinkColor([string]$Path, [string]$Suffix, [string]$Dominant) {
    for ($i=0; $i -lt 100; $i++) {
        $link = $shell.CreateShortcut($Path)
        try {
            $value = $link.IconLocation
            if ($value -like "*$Suffix,0" -and ($Suffix -or $value -eq ',0')) { break }
        } finally { [void][Marshal]::FinalReleaseComObject($link) }
        Start-Sleep -Milliseconds 70
    }
    if ($i -eq 100) { throw "Unexpected icon for $Path, expected $Suffix, got $value" }
    foreach ($small in $true,$false) {
        $handle = [TestShellIcon]::Read($Path, $small)
        try {
            $bmp = [Drawing.Icon]::FromHandle($handle).ToBitmap()
            try {
                # Sample away from the shortcut overlay and the white lens.
                $c = $bmp.GetPixel([int]($bmp.Width*.83), [int]($bmp.Height*.47))
                if ($c.$Dominant -lt 100 -or $c.$Dominant -lt 0.55*($c.R+$c.G+$c.B)) {
                    throw "$Dominant expected at $($bmp.Width) px, got $c for $Path"
                }
            } finally { $bmp.Dispose() }
        } finally { [void][TestShellIcon]::DestroyIcon($handle) }
    }
}

function New-DemoLink([string]$Path) {
    $link = $shell.CreateShortcut($Path)
    try { $link.TargetPath=$exe; $link.Save() } finally { [void][Marshal]::FinalReleaseComObject($link) }
}

$root = [Directory]::CreateTempSubdirectory('FluentFind-link-monitor-')
$monitor = $null
$shell = $null
try {
    $base = $root.FullName
    $desktop = "$base\Desktop"
    $pinned = "$base\Pinned"
    $programs = "$base\Programs"
    $exe = "$base\FluentFind.exe"
    foreach ($dir in $desktop, "$pinned\TaskBar", $programs) { [void][Directory]::CreateDirectory($dir) }
    [File]::Copy([Path]::Join([Path]::GetDirectoryName($assembly.Location),'FluentFind.exe'), $exe)
    $shell = New-Object -ComObject WScript.Shell
    $desk = "$desktop\demo.lnk"
    $pin = "$pinned\TaskBar\demo.lnk"
    New-DemoLink $desk
    $sync = [Activator]::CreateInstance($syncType, [object[]]@($exe,$desktop,$programs,$pinned,"$base\Icons"))
    $monitor = [Activator]::CreateInstance($monitorType, [object[]]@($sync,[TestShellIcon]::Error))
    $monitor.Request([uint32]0xC82323)
    Test-LinkColor $desk 'C82323.ico' 'R'
    # Simulate a new pin after a color is already in force.
    New-DemoLink $pin
    Test-LinkColor $pin 'C82323.ico' 'R'
    foreach ($value in 0x123456,0x187553,0x6B62AD,0x148516) { $monitor.Request([uint32]$value) }
    foreach ($path in $desk, $pin) { Test-LinkColor $path '148516.ico' 'G' }
    $stamp = [File]::GetLastWriteTimeUtc($pin)
    Start-Sleep -Milliseconds 1500
    if ($stamp -ne [File]::GetLastWriteTimeUtc($pin)) { throw 'Repeated self notifications' }
    $monitor.Request($null)
    foreach ($path in $desk,$pin) { Test-LinkColor $path '' 'B' }
    if ([TestShellIcon]::Errors) { throw 'A background sync failed.' }
    # Only a locked target remains. A failed replacement creates a temporary
    # link but that must not be interpreted as another user request.
    [File]::Move($pin, "$base\outside.lnk")
    $locked = [File]::Open($desk, [FileMode]::Open, [FileAccess]::Read, [FileShare]::Read)
    try {
        $monitor.Request([uint32]0xC82323)
        for ($i=0; $i -lt 80 -and ![TestShellIcon]::Errors; $i++) { Start-Sleep -Milliseconds 50 }
        Start-Sleep -Milliseconds 1800
        if ([TestShellIcon]::Errors -ne 1) { throw "Locked file failures: $([TestShellIcon]::Errors)" }
        Test-LinkColor $desk '' 'B'
    } finally { $locked.Dispose() }
    $monitor.Request([uint32]0xC82323)
    Test-LinkColor $desk 'C82323.ico' 'R'
    'PASS Shell small/large icons, new pin, rapid requests, idle, restore, locked target and retry'
} finally {
    if ($monitor) { $monitor.Dispose() }
    if ($shell) { [void][Marshal]::FinalReleaseComObject($shell) }
    $verified = Get-Item -LiteralPath $root.FullName
    if ($verified.Parent.FullName -ne [Path]::TrimEndingDirectorySeparator([Path]::GetTempPath()) -or
        $verified.Name -notlike 'FluentFind-link-monitor-*' -or $verified.Attributes -band [FileAttributes]::ReparsePoint) {
        throw 'Unsafe cleanup path'
    }
    Remove-Item -LiteralPath $verified.FullName -Force -Recurse
}
