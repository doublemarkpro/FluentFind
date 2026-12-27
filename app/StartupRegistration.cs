using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace FluentFind;

// This setting belongs to the current Windows user and executable, not the
// shared preferences file. Never change Windows' separate StartupApproved state.
internal sealed class StartupRegistration
{
    internal const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "FluentFind";
    const string Occupied = "同名启动项已被其他程序或另一份 FluentFind 占用，请先移除原启动项。";
    readonly string _path;
    readonly string? _command;

    internal StartupRegistration() : this(Environment.ProcessPath, RunPath) { }

    internal StartupRegistration(string? executable, string path)
    {
        _path = path;
        if (executable != null && Path.IsPathFullyQualified(executable) &&
            executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !executable.Contains('"'))
            _command = $"\"{executable}\" --startup";
    }

    static bool RegistryError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException;

    // null means absent. Treat empty values, unrecognized types, extra
    // arguments and registrations from other installations as occupied.
    static string? Value(RegistryKey? key)
    {
        if (key == null || !Array.Exists(key.GetValueNames(), n => n.Equals(Name, StringComparison.OrdinalIgnoreCase)))
            return null;
        return key.GetValueKind(Name) == RegistryValueKind.String
            ? key.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "" : "";
    }

    string? Problem(string? current)
    {
        if (_command == null) return "无法确定程序路径，不能设置开机启动。";
        if (current != null && (!current.EndsWith("\" --startup", StringComparison.Ordinal) ||
            !current.Equals(_command, StringComparison.OrdinalIgnoreCase))) return Occupied;
        if (current == null && _command.Length > 260) return "程序路径过长，请移至较短的目录后再启用开机启动。";
        return null;
    }

    internal (bool Enabled, string? Error) Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_path);
            var current = Value(key);
            var problem = Problem(current);
            return (current != null && problem == null, problem);
        }
        catch (Exception ex) when (RegistryError(ex))
        {
            return (false, "无法读取当前用户的启动项，请检查系统权限。");
        }
    }

    // Validate ownership again at save time. Commit the hotkey last so a
    // registry error cannot displace the active key. Undo our own change if
    // the hotkey became unavailable after validation.
    internal string? Apply(bool enable, Func<string?> commitHotkey)
    {
        bool changed = false;
        try
        {
            using var key = enable ? Registry.CurrentUser.CreateSubKey(_path) : Registry.CurrentUser.OpenSubKey(_path, true);
            var previous = Value(key);
            if (Problem(previous) is string error) return error;
            if ((previous != null) == enable) return commitHotkey();

            void Set(string? value)
            {
                if (value == null) key!.DeleteValue(Name);
                else key!.SetValue(Name, value, RegistryValueKind.String);
            }
            var desired = enable ? _command : null;
            Set(desired);
            changed = true;
            bool committed = false;
            try
            {
                var failure = commitHotkey();
                committed = failure == null;
                return failure;
            }
            finally
            {
                if (!committed && Value(key) == desired) Set(previous);
            }
        }
        catch (Exception ex) when (RegistryError(ex))
        {
            return changed ? "无法还原启动项，请重新打开设置检查开机启动状态。" : "无法修改当前用户的启动项，请检查系统权限。";
        }
    }
}
