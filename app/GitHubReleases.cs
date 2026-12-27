using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FluentFind;

internal sealed record ReleaseInfo(string Version, string Notes, long ManifestId, long ArchiveId,
    long ArchiveSize, string? ManifestSha256, string? ArchiveSha256);

internal sealed class GitHubReleases : IDisposable
{
    const string Releases = "https://api.github.com/repos/doublemarkpro/FluentFind/releases";
    const int ManifestLimit = 8 * 1024 * 1024;
    readonly HttpClient _http;

    public GitHubReleases() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    internal GitHubReleases(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(18) };
    }

    public void Dispose() => _http.Dispose();

    public async Task<ReleaseInfo?> LatestAsync(CancellationToken ct)
    {
        using var latest = await GetAsync("/latest", ct, allowMissing: true).ConfigureAwait(false);
        // Only treat a 404 as "no official release" when the public
        // releases list is accessible as well.
        bool missing = latest.StatusCode == HttpStatusCode.NotFound;
        if (missing) latest.Dispose();
        using var list = missing ? await GetAsync("?per_page=1", ct).ConfigureAwait(false) : null;
        var bytes = await ReadAsync(list ?? latest, 2 * 1024 * 1024, ct).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (missing)
            {
                if (root.ValueKind != JsonValueKind.Array) throw new InvalidDataException("无法读取 GitHub 发布列表。");
                return null;
            }
            if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean() ||
                root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) return null;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (tag.StartsWith('v') || tag.StartsWith('V')) tag = tag[1..];
            if (!Version.TryParse(tag, out var version) || version.Build < 0 || version.Revision != -1 ||
                version.ToString(3) != tag)
                throw new InvalidDataException("GitHub 正式版的版本号无效。");

            var assets = root.GetProperty("assets");
            JsonElement Asset(string name) => assets.EnumerateArray().SingleOrDefault(a => a.GetProperty("name").GetString() == name);
            var manifest = Asset("FluentFind-win-x64.json");
            var archive = Asset("FluentFind-win-x64.zip");
            if (manifest.ValueKind != JsonValueKind.Object || archive.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("此正式版缺少更新清单或 Windows x64 压缩包。");
            long manifestId = manifest.GetProperty("id").GetInt64(), archiveId = archive.GetProperty("id").GetInt64();
            long size = archive.GetProperty("size").GetInt64();
            if (manifestId <= 0 || archiveId <= 0 || manifestId == archiveId || size <= 0)
                throw new InvalidDataException("GitHub 发布文件信息无效。");
            return new(tag, root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                manifestId, archiveId, size, Digest(manifest), Digest(archive));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new InvalidDataException("无法解析 GitHub 版本信息。");
        }
    }

    static string Digest(JsonElement asset)
    {
        if (asset.TryGetProperty("digest", out var value) && value.GetString() is { Length: 71 } digest &&
            digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) &&
            !digest.AsSpan(7).ContainsAnyExcept("0123456789abcdefABCDEF")) return digest[7..];
        throw new InvalidDataException("GitHub 发布文件缺少有效的 SHA-256 校验值。");
    }

    public async Task<byte[]> ReadManifestAsync(ReleaseInfo release, CancellationToken ct)
    {
        if (release.ManifestSha256 is not { Length: 64 } expected)
            throw new InvalidDataException("更新清单缺少 SHA-256 校验值。");
        using var response = await GetAsync($"/assets/{release.ManifestId}", ct, binary: true).ConfigureAwait(false);
        var bytes = await ReadAsync(response, ManifestLimit, ct).ConfigureAwait(false);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新清单校验失败，请稍后重试。");
        return bytes;
    }

    public Task<HttpResponseMessage> DownloadAsync(ReleaseInfo release, long? start, long? end, CancellationToken ct)
    {
        if (start.HasValue != end.HasValue || start < 0 || start > end || end >= release.ArchiveSize)
            throw new ArgumentOutOfRangeException(nameof(start), "更新包下载范围无效。");
        var range = start == null ? null : new RangeHeaderValue(start, end);
        return GetAsync($"/assets/{release.ArchiveId}", ct, binary: true, range: range);
    }

    static async Task<byte[]> ReadAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            await response.Content.LoadIntoBufferAsync(limit, timeout.Token).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            throw new InvalidDataException("GitHub 返回的更新信息过大。");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("读取更新信息失败，请检查网络后重试。");
        }
    }

    static bool TrustedAsset(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "" }
        && uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    async Task<HttpResponseMessage> GetAsync(string suffix, CancellationToken ct, bool binary = false,
        RangeHeaderValue? range = null, bool allowMissing = false)
    {
        // Only retry transient failures before any content has been passed
        // to the caller. Never retry an integrity failure or a rejected URL.
        for (int attempt = 0; ; attempt++)
        {
            try { return await GetOnceAsync(suffix, ct, binary, range, allowMissing).ConfigureAwait(false); }
            catch (HttpRequestException ex) when (attempt < 2 &&
                (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or
                 HttpRequestError.SecureConnectionError or HttpRequestError.ResponseEnded ||
                 ex.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or
                 HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
            {
                await Task.Delay(500 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }

    async Task<HttpResponseMessage> GetOnceAsync(string suffix, CancellationToken ct, bool binary,
        RangeHeaderValue? range, bool allowMissing)
    {
        ct.ThrowIfCancellationRequested();
        var uri = new Uri(Releases + suffix);
        for (int hop = 0; ; hop++)
        {
            // Preserve the exact inclusive byte range on each CDN hop.
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("FluentFind");
            request.Headers.Accept.Add(new(binary ? "application/octet-stream" : "application/vnd.github+json"));
            if (binary) request.Headers.AcceptEncoding.Add(new("identity"));
            request.Headers.Range = range;
            HttpResponseMessage response;
            try
            {
                if (hop == 0) request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or FormatException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                // Transport errors can contain signed URLs or request headers.
                var reason = ex is HttpRequestException err ? err.HttpRequestError : HttpRequestError.ConnectionError;
                throw new HttpRequestException(reason, "无法连接 GitHub，请检查网络后重试。");
            }
            response.RequestMessage = null;
            if (response.StatusCode == HttpStatusCode.OK ||
                range != null && response.StatusCode == HttpStatusCode.PartialContent ||
                allowMissing && response.StatusCode == HttpStatusCode.NotFound) return response;

            using (response)
            {
                if (binary && (int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    var next = response.Headers.Location;
                    if (hop >= 4 || !TrustedAsset(next))
                        throw new HttpRequestException("已拒绝不安全的 GitHub 下载跳转。");
                    uri = next!;
                    continue;
                }
                string message = response.StatusCode switch
                {
                    HttpStatusCode.RequestedRangeNotSatisfiable => "服务器无法提供指定的下载区间。",
                    HttpStatusCode.TooManyRequests => "GitHub 请求过于频繁，请稍后再试。",
                    HttpStatusCode.Forbidden when response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
                        && remaining.Contains("0") => "GitHub 请求额度已用完，请稍后再试。",
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized =>
                        binary ? "无法访问发布文件，请重新检查更新。" : "无法访问 GitHub 的公开更新仓库。",
                    _ => $"GitHub 更新请求失败（HTTP {(int)response.StatusCode}）。"
                };
                throw new HttpRequestException(message, null, response.StatusCode);
            }
        }
    }
}
