using System.Diagnostics;

namespace FluentFind;

// The installed helper, never an executable from the download, performs the
// handover. Only a successful startup or a completed rollback permits cleanup.
internal sealed class UpdateStage : IDisposable
{
    const string Prefix = ".ff-update-";
    const string Handoff = "FLUENTFIND_UPDATE_WORK";
    readonly string _install;
    bool _launched;
    public string DirectoryPath { get; }

    public UpdateStage(string install)
    {
        var dir = new DirectoryInfo(install);
        if (dir.Parent == null || dir.Root.FullName.Length != 3)
            throw new InvalidDataException("请将程序解压到本地磁盘上的独立文件夹。");
        for (var item = dir; item != null; item = item.Parent) UpdateService.RejectLink(item.FullName);
        _install = dir.FullName;
        DirectoryPath = Path.Join(_install, Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
    }

    public string Payload(string file)
    {
        if (!UpdatePaths.IsAllowed(file)) throw new InvalidDataException("更新文件路径无效。");
        string path = Path.Join(DirectoryPath, "payload", file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    public void Launch()
    {
        string helper = Directory.CreateDirectory(Path.Join(DirectoryPath, "helper")).FullName;
        UpdateService.RejectLink(Path.Join(_install, "updater"));
        foreach (string suffix in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            string name = "FluentFind.Update" + suffix;
            string original = Path.Join(_install, "updater", name);
            UpdateService.RejectLink(original);
            File.Copy(original, Path.Join(helper, name));
        }
        var info = new ProcessStartInfo(Path.Join(helper, "FluentFind.Update.exe"))
        {
            UseShellExecute = false, WorkingDirectory = helper, CreateNoWindow = true
        };
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        using var process = Process.Start(info) ?? throw new IOException("无法启动更新助手。");
        _launched = true;
    }

    public void Dispose()
    {
        if (!_launched) Clean(DirectoryPath);
    }

    static bool IsWork(DirectoryInfo dir) => dir.Name.StartsWith(Prefix, StringComparison.Ordinal) &&
        dir.Name.Length == Prefix.Length + 32 && Guid.TryParseExact(dir.Name[Prefix.Length..], "N", out _);

    static void Clean(string work)
    {
        try
        {
            UpdateService.RejectLink(work);
            Directory.Delete(work, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    static string? _work;

    public static bool CanStart()
    {
        string? path = Environment.GetEnvironmentVariable(Handoff);
        Environment.SetEnvironmentVariable(Handoff, null);
        string install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path))
        {
            var dir = new DirectoryInfo(path);
            if (IsWork(dir) && string.Equals(dir.Parent?.FullName, install, StringComparison.OrdinalIgnoreCase) &&
                dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint) && File.Exists(Path.Join(path, "plan.json")))
                _work = dir.FullName;
        }
        return _work != null || !File.Exists(Path.Join(install, ".ff-update.lock"));
    }

    public static string? OnLoaded()
    {
        string root = AppContext.BaseDirectory;
        try
        {
            if (_work != null)
            {
                using var marker = File.Open(Path.Join(_work, "started.ok"), FileMode.CreateNew);
            }
            _ = Task.Run(async () =>
            {
                await Task.Delay(3500);
                try
                {
                    foreach (var dir in new DirectoryInfo(root).EnumerateDirectories(Prefix + "*"))
                        if (IsWork(dir) && File.Exists(Path.Join(dir.FullName, "finished.ok"))) Clean(dir.FullName);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            });
            string report = Path.Join(root, ".ff-update-error.txt");
            if (File.Exists(report) && new FileInfo(report).Length <= 8192)
            {
                UpdateService.RejectLink(report);
                string message = File.ReadAllText(report).Trim();
                File.Delete(report);
                return message;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return "无法确认更新结果，请检查程序目录的写入权限。";
        }
        return null;
    }
}
