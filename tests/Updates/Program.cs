// dotnet run --project tests/Updates -- artifacts/publish-060 [--live]
// Only --live can access the network. Never launch a helper or replace files.
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluentFind;

static class Program
{
    const string OldVersion = "0.0.0";
    static readonly string[] Changed = ["FluentFind.deps.json", "FluentFind.dll", "Assets/Logo.png"];

    static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    static async Task<T> Reject<T>(Func<Task> run, string detail) where T : Exception
    {
        try { await run(); }
        catch (T ex) { return ex; }
        throw new InvalidOperationException("Unexpected success: " + detail);
    }

    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static void MakeOldCopy(string source, string install, ReleaseManifest manifest)
    {
        foreach (var f in manifest.Files)
        {
            Check(UpdatePaths.IsAllowed(f.Path), $"Unexpected package path: {f.Path}");
            string local = Path.Join(install, f.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            File.Copy(Path.Join(source, f.Path), local);
        }
        // Preserve file length on both adjacent entries, remove a separate
        // stored PNG, leave all other files (including the updater) intact.
        foreach (var path in Changed[..2])
        {
            using var stream = File.Open(Path.Join(install, path), FileMode.Open, FileAccess.ReadWrite);
            int value = stream.ReadByte();
            Check(value >= 0, "Expected nonempty file");
            stream.Position = 0;
            stream.WriteByte((byte)(value ^ 1));
        }
        File.Delete(Path.Join(install, Changed[2]));
    }

    static void CheckOffer(UpdateOffer offer)
    {
        Check(offer.Changed.Select(f => f.Path).SequenceEqual(Changed), "Unexpected changed files");
        Check(offer.Ranges.Length == 2 && offer.Ranges[0].Entries.Length == 2 &&
            offer.Ranges[1].Entries.Single().Method == 0, "Expected coalesced deflate entries and a stored PNG");
        foreach (var range in offer.Ranges)
            Check(range.Start == range.Entries[0].Offset &&
                range.End == range.Entries[^1].Offset + range.Entries[^1].CompressedSize - 1, "Wrong ZIP range");
        Check(offer.DownloadSize < offer.Manifest.Size, "Expected a partial download");
    }

    sealed class Progress(CancellationTokenSource? cancel = null) : IProgress<UpdateProgress>
    {
        public UpdateProgress Last;
        public void Report(UpdateProgress value)
        {
            Check(value.Received >= Last.Received && value.Received <= value.Total, "Invalid progress");
            Last = value;
            if (value.Received > 0) cancel?.Cancel();
        }
    }

    static async Task<UpdateProgress> Stage(UpdateService service, UpdateOffer offer, CancellationToken ct)
    {
        var progress = new Progress();
        using var stage = await service.StageAsync(offer, progress, ct);
        using var plan = JsonDocument.Parse(File.ReadAllBytes(Path.Join(stage.DirectoryPath, "plan.json")));
        Check(plan.RootElement.GetProperty("version").GetString() == offer.Release.Version &&
            plan.RootElement.GetProperty("files").GetArrayLength() == offer.Manifest.Files.Length, "Incomplete install plan");
        Check(Directory.EnumerateFiles(stage.DirectoryPath, "*", SearchOption.AllDirectories).Count() == Changed.Length + 1,
            "Unexpected staged files");
        foreach (var entry in offer.Changed)
        {
            var bytes = File.ReadAllBytes(stage.Payload(entry.Path));
            Check(bytes.Length == entry.Size && Hash(bytes).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase),
                $"Staged bytes differ: {entry.Path}");
        }
        Check(progress.Last.Received > 0 && progress.Last.Received == progress.Last.Total, "Incomplete progress");
        return progress.Last;
    }

    static void CheckCleanup(string install)
    {
        Check(!Directory.EnumerateFileSystemEntries(install, ".ff-update*").Any(), "Update left staging files");
        Check(!File.Exists(Path.Join(install, Changed[2])), "Staging modified the install");
    }

    static async Task VerifyTransfers(FakeGitHub fake, UpdateService service, UpdateOffer offer, string install)
    {
        var ranges = offer.Ranges.Select(r => (Start: (long?)r.Start, End: (long?)r.End)).ToArray();
        foreach (var mode in new[] { Reply.Partial, Reply.IgnoreRange, Reply.IgnoreSecondRange, Reply.RejectRange })
        {
            fake.Reset(mode);
            var result = await Stage(service, offer, default);
            CheckCleanup(install);
            (long? Start, long? End)[] expected = mode switch
            {
                Reply.IgnoreRange => [ranges[0]],
                Reply.RejectRange => [ranges[0], (null, null)],
                _ => ranges
            };
            long size = mode switch
            {
                Reply.Partial => offer.DownloadSize,
                Reply.IgnoreSecondRange => offer.Ranges[0].Length + offer.Manifest.Size,
                _ => offer.Manifest.Size
            };
            Check(fake.Requests.SequenceEqual(expected) && fake.Sent == size &&
                result.Received == size && result.Full == (mode != Reply.Partial), $"Wrong requests or bytes for {mode}");
            Console.WriteLine($"PASS  {mode}: {fake.Requests.Count} archive requests, {size:N0} bytes");
        }
        foreach (var mode in new[] { Reply.BadRange, Reply.BadLength, Reply.Truncated, Reply.CorruptPart, Reply.CorruptFull })
        {
            fake.Reset(mode);
            await Reject<InvalidDataException>(() => Stage(service, offer, default), mode.ToString());
            CheckCleanup(install);
        }
        fake.Reset(Reply.Partial);
        using var cts = new CancellationTokenSource();
        await Reject<OperationCanceledException>(async () =>
        {
            using var stage = await service.StageAsync(offer, new Progress(cts), cts.Token);
        }, "cancellation");
        Check(cts.IsCancellationRequested && fake.Requests.Count == 1, "Download did not stop on cancellation");
        CheckCleanup(install);
        Console.WriteLine("PASS  Wrong range, length, truncation, corrupted part/ZIP, cancellation and cleanup");
    }

    static async Task VerifyMetadata(FakeGitHub fake, GitHubReleases github, UpdateService service, UpdateOffer offer)
    {
        fake.Reset(Reply.NoRelease);
        fake.DropConnections = 1;
        Check(await github.LatestAsync(default) == null, "Expected no release");
        Check(fake.DropConnections == 0, "Transient failure was not exercised");
        fake.Reset(Reply.Inaccessible);
        var denied = await Reject<HttpRequestException>(() => github.LatestAsync(default), "inaccessible repository");
        Check(denied.StatusCode == HttpStatusCode.NotFound, "Incorrect HTTP status");
        var release = offer.Release;
        fake.Reset(Reply.UnsafeRedirect);
        await Reject<HttpRequestException>(() => github.ReadManifestAsync(release, default), "unsafe redirect");
        fake.Reset(Reply.Partial);
        await Reject<InvalidDataException>(() => service.PlanAsync(release, release.Version, default), "same version");
        await Reject<InvalidDataException>(() => github.ReadManifestAsync(release with { ManifestSha256 = new string('0', 64) },
            default), "bad manifest hash");
        fake.Manifest = new byte[8 * 1024 * 1024 + 1];
        var oversized = release with { ManifestSha256 = Hash(fake.Manifest) };
        await Reject<InvalidDataException>(() => github.ReadManifestAsync(oversized, default), "oversized manifest");

        // Recompute the digest for each fixture so validation reaches the
        // path and range checks after the integrity check.
        var files = offer.Manifest.Files;
        foreach (var invalid in new[]
        {
            files[0] with { Path = "../other.exe" }, files[0] with { Path = files[1].Path },
            files[0] with { Offset = -1 }, files[0] with { Offset = offer.Manifest.Size },
            files[0] with { CompressedSize = -1 }, files[0] with { Method = 99 }
        })
        {
            fake.Manifest = JsonSerializer.SerializeToUtf8Bytes(offer.Manifest with { Files = [invalid, .. files[1..]] },
                JsonSerializerOptions.Web);
            var altered = release with { ManifestSha256 = Hash(fake.Manifest) };
            await Reject<InvalidDataException>(() => service.PlanAsync(altered, OldVersion, default), "invalid manifest");
        }
        Check(fake.Requests.Count == 0, "Rejected metadata caused an archive request");
        Console.WriteLine("PASS  Release detection, redirect, version, manifest hash and size, paths and offsets");
    }

    static async Task Live(ReleaseInfo expected, string install)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var github = new GitHubReleases();
        var release = await github.LatestAsync(timeout.Token) ?? throw new InvalidOperationException("No public release");
        Check(release.Version == expected.Version && release.ArchiveSize == expected.ArchiveSize &&
            string.Equals(release.ArchiveSha256, expected.ArchiveSha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(release.ManifestSha256, expected.ManifestSha256, StringComparison.OrdinalIgnoreCase),
            $"Local package must match public v{release.Version}");
        var service = new UpdateService(github, install);
        var offer = await service.PlanAsync(release, OldVersion, timeout.Token);
        CheckOffer(offer);
        var result = await Stage(service, offer, timeout.Token);
        CheckCleanup(install);
        Console.WriteLine($"LIVE  v{release.Version}, {offer.Changed.Length} files, {offer.Ranges.Length} planned ranges, " +
            $"{result.Received:N0} received / {release.ArchiveSize:N0} ZIP bytes, full fallback: {result.Full}");
        Check(!result.Full && result.Received == offer.DownloadSize, "Public CDN did not deliver the expected partial download");
    }

    public static async Task Main(string[] args)
    {
        if (args is not ([_] or [_, "--live"]))
            throw new ArgumentException("Usage: dotnet run --project tests/Updates -- <publish-root> [--live]");
        var root = Path.GetFullPath(args[0]);
        var bytes = File.ReadAllBytes(Path.Join(root, "FluentFind-win-x64.json"));
        var manifest = JsonSerializer.Deserialize<ReleaseManifest>(bytes, JsonSerializerOptions.Web)!;
        var zip = File.ReadAllBytes(Path.Join(root, "FluentFind-win-x64.zip"));
        var temp = Directory.CreateTempSubdirectory("FluentFind-verify-");
        try
        {
            string install = temp.FullName;
            MakeOldCopy(Path.Join(root, "FluentFind"), install, manifest);
            var fake = new FakeGitHub(manifest.Version, bytes, zip);
            using var github = new GitHubReleases(fake);
            var release = await github.LatestAsync(default) ?? throw new InvalidOperationException("Missing test release");
            var service = new UpdateService(github, install);
            var offer = await service.PlanAsync(release, OldVersion, default);
            CheckOffer(offer);
            await VerifyTransfers(fake, service, offer, install);
            // A fresh plan must still see the same simulated old installation.
            CheckOffer(await service.PlanAsync(release, OldVersion, default));
            await VerifyMetadata(fake, github, service, offer);
            if (args.Length == 2) await Live(release, install);
        }
        finally { temp.Delete(recursive: true); }
    }
}
