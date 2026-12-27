using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluentFind;

internal sealed record ReleaseFile(string Path, long Size, string Sha256, long Offset, int CompressedSize, int Method);
internal sealed record ReleaseManifest(int Schema, string Version, string Archive, long Size, string Sha256, ReleaseFile[] Files);
internal sealed record Transfer(long Start, long End, ReleaseFile[] Entries)
{
    public long Length => End - Start + 1;
}
internal sealed record UpdateOffer(ReleaseInfo Release, ReleaseManifest Manifest, ReleaseFile[] Changed, Transfer[] Ranges)
{
    public long DownloadSize => Ranges.Sum(r => r.Length);
}
internal readonly record struct UpdateProgress(long Received, long Total, bool Full);

// A single release ZIP doubles as a random-access collection of raw deflate
// streams. No previous-version patch chain or separate patch server is needed.
internal sealed class UpdateService(GitHubReleases github, string install)
{
    const int MiB = 1024 * 1024;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true
    };
    public static string Current => typeof(UpdateService).Assembly.GetName().Version!.ToString(3);

    public static bool IsNewer(string candidate, string installed) =>
        Version.TryParse(candidate, out var version) && version.Build >= 0 && version.Revision == -1 &&
        version.ToString(3) == candidate && version > Version.Parse(installed);

    public async Task<UpdateOffer> PlanAsync(ReleaseInfo release, string installed, CancellationToken ct)
    {
        if (!IsNewer(release.Version, installed)) throw new InvalidDataException("仅可安装比当前更新的正式版本。");
        var bytes = await github.ReadManifestAsync(release, ct).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<ReleaseManifest>(bytes, Json);
        if (manifest == null || manifest.Schema != 1 || manifest.Version != release.Version ||
            manifest.Archive != "FluentFind-win-x64.zip" || manifest.Size is <= 0 or > 512 * MiB ||
            manifest.Size != release.ArchiveSize || !ValidHash(manifest.Sha256) ||
            !manifest.Sha256.Equals(release.ArchiveSha256, StringComparison.OrdinalIgnoreCase) ||
            manifest.Files is not { Length: > 0 and <= 512 })
            throw new InvalidDataException("更新清单与 GitHub 发布信息不一致，请重新检查。");

        long end = 0, total = 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = new List<ReleaseFile>();
        foreach (var f in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (f == null || !UpdatePaths.IsAllowed(f.Path) || !paths.Add(f.Path) ||
                f.Size is < 0 or > 256 * MiB || (total += f.Size) > 512 * MiB || !ValidHash(f.Sha256) ||
                f.CompressedSize is < 0 or > 128 * MiB || f.Method is not (0 or 8) ||
                (f.Method == 0 && f.Size != f.CompressedSize) || (f.Size > 0 && f.CompressedSize == 0) ||
                f.Offset < end || f.Offset > manifest.Size - f.CompressedSize)
                throw new InvalidDataException("清单中的文件名、长度或下载区间无效。请使用完整安装包。");
            end = f.Offset + f.CompressedSize;
            var local = Path.Join(install, f.Path);
            RejectLink(Path.GetDirectoryName(local)!);
            RejectLink(local);
            if (!await Matches(local, f, ct).ConfigureAwait(false)) changed.Add(f);
        }
        if (!UpdatePaths.HasRequired(paths) ||
            !changed.Any(f => f.Path == "FluentFind.dll"))
            throw new InvalidDataException("新版本缺少必要的程序文件。");

        // Adjacent ZIP entries have short local headers between them. Fetch
        // those together, but never include an unchanged file in a range.
        var ranges = new List<Transfer>();
        var group = new List<ReleaseFile>();
        void Flush()
        {
            if (group.Count == 0) return;
            ranges.Add(new(group[0].Offset, group[^1].Offset + group[^1].CompressedSize - 1, group.ToArray()));
            group.Clear();
        }
        foreach (var f in manifest.Files)
        {
            if (!changed.Contains(f) || f.CompressedSize == 0) { Flush(); continue; }
            if (group.Count != 0 && f.Offset - group[^1].Offset - group[^1].CompressedSize > 1024) Flush();
            group.Add(f);
        }
        Flush();
        return new(release, manifest, changed.ToArray(), ranges.ToArray());
    }

    static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    internal static void RejectLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("程序文件夹包含链接，请改用完整安装包。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    static async Task<bool> Matches(string path, ReleaseFile f, CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length != f.Size) return false;
        await using var input = file.OpenRead();
        return await HashMatches(input, f.Sha256, ct).ConfigureAwait(false);
    }

    static async Task<bool> HashMatches(Stream stream, string digest, CancellationToken ct) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false))
            .Equals(digest, StringComparison.OrdinalIgnoreCase);

    public async Task<UpdateStage> StageAsync(UpdateOffer offer, IProgress<UpdateProgress> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stage = new UpdateStage(install);
        try
        {
            await Download(offer, stage, progress, ct).ConfigureAwait(false);
            foreach (var f in offer.Changed)
            {
                string path = stage.Payload(f.Path);
                if (f.CompressedSize == 0) File.Create(path).Dispose();
                if (!await Matches(path, f, ct).ConfigureAwait(false))
                    throw new InvalidDataException($"文件校验失败，已取消更新（{f.Path}）。");
            }
            var plan = new { offer.Manifest.Version, Files = offer.Manifest.Files.Select(f => new { f.Path, f.Size, f.Sha256 }) };
            await File.WriteAllBytesAsync(Path.Join(stage.DirectoryPath, "plan.json"),
                JsonSerializer.SerializeToUtf8Bytes(plan, Json), ct).ConfigureAwait(false);
            return stage;
        }
        catch { stage.Dispose(); throw; }
    }

    async Task Download(UpdateOffer offer, UpdateStage stage, IProgress<UpdateProgress> progress, CancellationToken ct)
    {
        long received = 0;
        var buffer = new byte[64 * 1024];
        string temp = Path.Join(stage.DirectoryPath, "download.tmp");
        foreach (var range in offer.Ranges)
        {
            using var response = await Request(offer.Release, range, ct).ConfigureAwait(false);
            bool full = response.StatusCode == HttpStatusCode.OK;
            var contentRange = response.Content.Headers.ContentRange;
            long expected = full ? offer.Manifest.Size : range.Length;
            if ((!full && (response.StatusCode != HttpStatusCode.PartialContent || contentRange?.Unit != "bytes" ||
                contentRange.From != range.Start || contentRange.To != range.End || contentRange.Length != offer.Manifest.Size)) ||
                (response.Content.Headers.ContentLength is long length && length != expected))
                throw new InvalidDataException("服务器返回了错误的下载区间或长度。");
            long done = 0, goal = full ? received + expected : offer.DownloadSize;
            progress.Report(new(received, goal, full));
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var archive = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                int read = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if ((done += read) > expected) throw new InvalidDataException("下载内容超过预期长度。");
                await archive.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                progress.Report(new(received + done, goal, full));
            }
            if (done != expected) throw new InvalidDataException("下载中断，文件不完整。");
            if (full)
            {
                archive.Position = 0;
                if (!await HashMatches(archive, offer.Manifest.Sha256, ct).ConfigureAwait(false))
                    throw new InvalidDataException("完整包 SHA-256 校验失败。");
            }
            foreach (var f in full ? offer.Changed : range.Entries)
            {
                if (f.CompressedSize == 0) continue;
                archive.Position = f.Offset - (full ? 0 : range.Start);
                await Extract(archive, f, stage.Payload(f.Path), buffer, ct).ConfigureAwait(false);
            }
            if (full) return;
            received += done;
        }
    }

    async Task<HttpResponseMessage> Request(ReleaseInfo release, Transfer range, CancellationToken ct)
    {
        try { return await github.DownloadAsync(release, range.Start, range.End, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return await github.DownloadAsync(release, null, null, ct).ConfigureAwait(false);
        }
    }

    static async Task Extract(Stream archive, ReleaseFile f, string path, byte[] buffer, CancellationToken ct)
    {
        // Read a single compressed entry. DeflateStream must not read into
        // the following file on a corrupt or truncated stream.
        var bytes = new byte[f.CompressedSize];
        await archive.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        using var compressed = new MemoryStream(bytes, writable: false);
        using Stream decoded = f.Method == 8 ? new DeflateStream(compressed, CompressionMode.Decompress) : compressed;
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
        long left = f.Size;
        while (left != 0)
        {
            int count = await decoded.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length)), ct).ConfigureAwait(false);
            if (count == 0) throw new InvalidDataException("更新文件内容不完整。");
            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            left -= count;
        }
        if (decoded.ReadByte() != -1) throw new InvalidDataException("更新文件解压长度不正确。");
    }
}
