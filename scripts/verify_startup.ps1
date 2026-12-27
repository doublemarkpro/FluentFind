#requires -Version 7.4
# pwsh -NoProfile -File scripts\verify_startup.ps1
# Compile just the registration logic. Use a unique, non-startup HKCU key.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath "$PSScriptRoot\..\app\StartupRegistration.cs" -Raw -Encoding utf8
$test = @'
public static class StartupVerification
{
    static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    public static void Run()
    {
        const string name = "FluentFind";
        const string exe = @"C:\测试 目录\FluentFind.exe";
        const string expected = "\"C:\\测试 目录\\FluentFind.exe\" --startup";
        string path = @"Software\FluentFind.StartupTest." + Guid.NewGuid().ToString("N");
        var startup = new StartupRegistration(exe, path);
        var other = new StartupRegistration(@"D:\Portable\FluentFind.exe", path);
        string? Success() => null;
        string? Busy() => "hotkey busy";
        string? Never() => throw new InvalidOperationException("Hotkey changed despite an occupied value");

        Check(startup.Read() == (false, null), "New installs must default to off");
        using (var missing = Registry.CurrentUser.OpenSubKey(path))
            Check(missing == null, "Reading a setting created a key");
        try
        {
            Check(startup.Apply(true, Busy) == "hotkey busy" && startup.Read() == (false, null),
                "Hotkey failure leaked a startup value");
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("Unrelated", 123);
            Check(startup.Apply(true, Success) == null && startup.Read() == (true, null), "Enable");
            Check(key.GetValueKind(name) == RegistryValueKind.String && (string?)key.GetValue(name) == expected,
                "Wrong path quoting, arguments or value type");
            Check(startup.Apply(true, Success) == null, "Idempotent enable");
            Check(new StartupRegistration(exe.ToLowerInvariant(), path).Read() == (true, null),
                "Windows path casing changed after restart");
            Check(other.Read() is (false, not null) && other.Apply(true, Never) != null &&
                other.Apply(false, Never) != null && (string?)key.GetValue(name) == expected, "Other copy changed startup");
            Check(startup.Apply(false, Busy) == "hotkey busy" && (string?)key.GetValue(name) == expected,
                "Failed to restore startup after hotkey failure");
            Check(startup.Apply(false, Success) == null && startup.Apply(false, Success) == null &&
                key.GetValue(name) == null, "Disable");

            // The value can change after the settings panel opened, or
            // even during rollback. Never remove the new owner's entry.
            string? ExternalChange() { key.SetValue(name, "another command"); return "hotkey busy"; }
            Check(startup.Apply(true, ExternalChange) != null && (string?)key.GetValue(name) == "another command",
                "Rollback overwrote an external change");
            foreach (var (value, kind) in new (object, RegistryValueKind)[]
            {
                (expected + " --other", RegistryValueKind.String), ("", RegistryValueKind.String),
                (expected, RegistryValueKind.ExpandString), (42, RegistryValueKind.DWord)
            })
            {
                key.SetValue(name, value, kind);
                Check(startup.Read() is (false, not null) && startup.Apply(true, Never) != null &&
                    startup.Apply(false, Never) != null && key.GetValueKind(name) == kind &&
                    value.Equals(key.GetValue(name)), "Unexpected registry value modified");
            }
            key.DeleteValue(name);
            foreach (var invalid in new string?[] { null, "FluentFind.exe", "C:\\bad\"name.exe",
                "C:\\" + new string('x', 245) + "\\FluentFind.exe" })
            {
                var bad = new StartupRegistration(invalid, path);
                Check(bad.Read() is (false, not null) && bad.Apply(true, Never) != null, "Invalid executable accepted");
            }
            Check(key.GetValue(name) == null && (int?)key.GetValue("Unrelated") == 123, "Affected unrelated values");
        }
        finally { Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false); }
        Console.WriteLine("PASS  Startup defaults, quoted path, enable/disable, hotkey rollback, foreign values and cleanup.");
    }
}
'@
Add-Type -TypeDefinition ("#nullable enable`n" + $source + "`n" + $test)
[FluentFind.StartupVerification]::Run()
