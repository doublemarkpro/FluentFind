using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FluentFind;

// The only argument identifies the exiting app. Neither the install directory
// nor the process to launch can be supplied by the manifest or command line.
internal sealed class Installer(string install, string work)
{
    const string Prefix = ".ff-update-";
    const string App = "FluentFind.exe";
    const string Helper = "FluentFind.Update.exe";
    const string Started = "started.ok";
    const string Finished = "finished.ok";
    const long MiB = 1024 * 1024;
    sealed class UnsafePath() : IOException("发现链接或不符合预期的文件类型。");
    sealed record Plan(string Version, Entry[] Files);
    sealed record Entry(string Path, long Size, string Sha256);
    sealed record Replacement(string Source, string Target, string? Backup);

    static int Main(string[] args)
    {
        if (args.Length != 1 || !int.TryParse(args[0], out int pid) || pid <= 0 || pid == Environment.ProcessId)
            return 2;
        Installer? installer = null;
        try
        {
            installer = Locate();
            return installer.Run(pid);
        }
        catch (Exception error)
        {
            installer?.Report($"更新未完成。{error.Message}");
            return 1;
        }
    }

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    // Check components in order, including links above the installation.
    // File.Exists alone would hide an inaccessible or dangling reparse point.
    static bool Present(string path, bool directory = false)
    {
        if (Path.GetDirectoryName(path) is { } parent && !Present(parent, true)) return false;
        FileAttributes flags;
        try { flags = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if (flags.HasFlag(FileAttributes.ReparsePoint) || flags.HasFlag(FileAttributes.Directory) != directory)
            throw new UnsafePath();
        return true;
    }

    static Installer Locate()
    {
        var helper = new DirectoryInfo(AppContext.BaseDirectory);
        var work = helper.Parent;
        var root = work?.Parent;
        if (helper.Name != "helper" || work == null || root?.Parent == null ||
            !work.Name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(work.Name[Prefix.Length..], "N", out _) ||
            work.Name.Length != Prefix.Length + 32 || root.Root.FullName.Length != 3 ||
            !string.Equals(Environment.ProcessPath, Path.Join(helper.FullName, Helper), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新助手启动位置无效。");

        Require(Present(helper.FullName, true), "缺少更新助手目录。");
        foreach (var file in UpdatePaths.Required.Where(p => p.StartsWith("updater/", StringComparison.Ordinal)))
        {
            string original = Path.Join(root.FullName, file);
            string copy = Path.Join(helper.FullName, Path.GetFileName(file));
            Require(Present(original) && Present(copy) && Hash(original) == Hash(copy), "更新助手副本不匹配。");
        }
        return new Installer(root.FullName, work.FullName);
    }

    // After the UI quits the engine or a scanner can briefly hold an image open.
    static void Retry(Action action)
    {
        var time = Stopwatch.StartNew();
        while (true)
        {
            try { action(); return; }
            catch (Exception ex) when (time.ElapsedMilliseconds < 6000 &&
                (ex.HResult & 0xffff) is 5 or 32 or 33 or 1224) { Thread.Sleep(120); }
        }
    }

    static string Hash(string path)
    {
        string result = "";
        Retry(() =>
        {
            using var stream = File.OpenRead(path);
            result = Convert.ToHexString(SHA256.HashData(stream));
        });
        return result;
    }

    static void Verify(string path, Entry entry) =>
        Require(Present(path) && new FileInfo(path).Length == entry.Size &&
            Hash(path).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase), $"校验失败：{entry.Path}。");

    void CheckApp()
    {
        string exe = Path.Join(install, App), dll = Path.Join(install, "FluentFind.dll");
        Require(Present(exe) && Present(dll) && Present(Path.Join(install, "FluentFind.deps.json")) &&
            Present(Path.Join(install, "FluentFind.runtimeconfig.json")) &&
            FileVersionInfo.GetVersionInfo(exe).OriginalFilename == "FluentFind.dll" &&
            AssemblyName.GetAssemblyName(dll).Name == "FluentFind", "安装目录中的应用标识无效。");
    }

    void WaitForParent(int pid)
    {
        Process parent;
        try { parent = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; } // Already exited.
        using (parent)
        {
            try
            {
                if (parent.HasExited) return;
                Require(string.Equals(parent.MainModule?.FileName, Path.Join(install, App), StringComparison.OrdinalIgnoreCase),
                    "原进程与安装目录不匹配。");
            }
            catch (Exception) when (parent.HasExited) { return; }
            if (!parent.WaitForExit(60_000)) throw new TimeoutException("等待原程序退出超时。");
        }
    }

    Entry[] ReadPlan()
    {
        string path = Path.Join(work, "plan.json");
        Require(Present(path) && new FileInfo(path).Length is > 0 and <= 256 * 1024, "更新清单缺失或过大。");
        var plan = JsonSerializer.Deserialize<Plan>(File.ReadAllBytes(path), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
            AllowDuplicateProperties = false
        });
        if (plan == null || !Version.TryParse(plan.Version, out var version) || version.Build < 0 ||
            version.ToString(3) != plan.Version)
            throw new InvalidDataException("更新版本无效。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long size = 0;
        foreach (var entry in plan.Files)
            Require(entry != null && UpdatePaths.IsAllowed(entry.Path) && paths.Add(entry.Path) &&
                entry.Size is >= 0 and <= 256 * MiB && (size += entry.Size) <= 512 * MiB &&
                entry.Sha256.Length == 64 && entry.Sha256.All(Uri.IsHexDigit),
                "更新清单含非法路径、重复项或无效的校验信息。");
        Require(UpdatePaths.HasRequired(paths), "更新清单缺少必要的程序文件。");
        // Reject linked dependencies before entering any branch that can
        // restart the existing application after a failed update.
        foreach (var entry in plan.Files) Present(Path.Join(install, entry.Path));
        return plan.Files;
    }

    List<Replacement> Prepare(Entry[] files)
    {
        var changes = new List<Replacement>();
        foreach (var entry in files)
        {
            string source = Path.Join(work, "payload", entry.Path);
            string target = Path.Join(install, entry.Path);
            if (!Present(source)) { Verify(target, entry); continue; }
            Verify(source, entry);
            string? backup = Present(target) ? Path.Join(work, "backup", entry.Path) : null;
            changes.Add(new(source, target, backup));
        }
        Require(changes.Count != 0, "没有需要替换的文件。");
        foreach (var change in changes)
        {
            if (change.Backup == null) continue;
            string folder = Path.GetDirectoryName(change.Backup)!;
            if (!Present(folder, true)) Directory.CreateDirectory(folder);
            Retry(() => File.Copy(change.Target, change.Backup));
        }
        return changes;
    }

    static void Replace(Replacement item)
    {
        Retry(() =>
        {
            Require(Present(item.Source) && Present(item.Target) == (item.Backup != null),
                "安装期间目标文件发生变化。");
            string directory = Path.GetDirectoryName(item.Target)!;
            if (!Present(directory, true)) Directory.CreateDirectory(directory);
            File.Move(item.Source, item.Target, item.Backup != null);
        });
    }

    static void Restore(Replacement item)
    {
        // Keep backups for diagnosis. New files return to the payload without
        // deleting anything else or enumerating the installation directory.
        Require(Present(item.Target) && !Present(item.Source), "回滚路径发生变化。");
        if (item.Backup == null) Retry(() => File.Move(item.Target, item.Source));
        else
        {
            Require(Present(item.Backup), "无法找到更新备份。");
            Retry(() => File.Copy(item.Backup, item.Source));
            Replace(item);
        }
    }

    Process StartApp()
    {
        CheckApp();
        var info = new ProcessStartInfo(Path.Join(install, App))
        {
            WorkingDirectory = install, UseShellExecute = false, CreateNoWindow = true
        };
        info.Environment["FLUENTFIND_UPDATE_WORK"] = work;
        return Process.Start(info) ?? throw new InvalidOperationException("无法重新启动 FluentFind。");
    }

    void WaitForStartup(Process app, string message)
    {
        var time = Stopwatch.StartNew();
        while (time.ElapsedMilliseconds < 30_000)
        {
            bool exited = app.WaitForExit(100);
            if (Present(Path.Join(work, Started)))
            {
                if (!app.WaitForExit(1500) || app.ExitCode == 0) return;
                break;
            }
            if (exited) break;
        }
        throw new InvalidOperationException(message);
    }

    int Run(int pid)
    {
        string gate = Path.Join(install, ".ff-update.lock");
        Require(!Present(gate), "此安装目录已有更新在进行。");
        using var lease = new FileStream(gate, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        Retry(CheckApp);
        WaitForParent(pid);
        Require(!Present(Path.Join(work, Started)) && !Present(Path.Join(work, Finished)) &&
            !Present(Path.Join(work, "backup"), true), "更新工作目录已使用。");
        List<Replacement> done = [];
        Process? app = null;
        try
        {
            var files = ReadPlan();
            var changes = Prepare(files);
            foreach (var item in changes)
            {
                Replace(item);
                done.Add(item);
            }
            foreach (var entry in files) Verify(Path.Join(install, entry.Path), entry);
            app = StartApp();
            WaitForStartup(app, "新版本未正常启动。");
        }
        catch (Exception failure) when (failure is not UnsafePath || done.Count > 0)
        {
            // Never terminate a healthy process just because its UI loaded slowly.
            if (app is { HasExited: false })
                throw new InvalidOperationException("新进程仍在运行，未收到启动确认，已保留备份。");
            var errors = new List<Exception>();
            foreach (var item in done.AsEnumerable().Reverse())
            {
                try { Restore(item); }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count > 0)
                throw new AggregateException($"回滚未完成，已保留备份。{failure.Message}", errors);
            Report($"更新失败，已保留原版本。{failure.Message}");
            // A missing plan cannot establish the UI's startup handshake.
            // Release the gate first and retain the workspace for diagnosis.
            if (!Present(Path.Join(work, "plan.json")))
            {
                lease.Dispose();
                using var restarted = StartApp();
                return 1;
            }
            string marker = Path.Join(work, Started);
            if (Present(marker)) File.Move(marker, Path.Join(work, "failed-start.ok"));
            using var previous = StartApp();
            WaitForStartup(previous, "已恢复原版本，未能确认启动。");
            MarkFinished();
            return 1;
        }
        finally { app?.Dispose(); }
        MarkFinished();
        return 0;
    }

    void MarkFinished()
    {
        using var marker = File.Open(Path.Join(work, Finished), FileMode.CreateNew);
    }

    void Report(string message)
    {
        try
        {
            string target = Path.Join(install, ".ff-update-error.txt");
            string temp = Path.Join(work, $"error-{Guid.NewGuid():N}.tmp");
            if (!Present(work, true)) return;
            using (var file = new StreamWriter(File.Open(temp, FileMode.CreateNew))) file.WriteLine(message);
            File.Move(temp, target, Present(target));
        }
        catch { /* An inaccessible installation must never prompt from this helper. */ }
    }
}
