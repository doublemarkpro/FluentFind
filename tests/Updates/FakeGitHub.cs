using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace FluentFind;

enum Reply
{
    Partial, IgnoreRange, IgnoreSecondRange, RejectRange, BadRange, BadLength, Truncated,
    CorruptPart, CorruptFull, UnsafeRedirect, NoRelease, Inaccessible
}

// Route all requests in memory. The simulated CDN serves bytes from the
// published ZIP, including its real deflate streams and local headers.
sealed class FakeGitHub(string version, byte[] manifest, byte[] zip) : HttpMessageHandler
{
    const string Releases = "/repos/doublemarkpro/FluentFind/releases";
    const string Cdn = "release-assets.githubusercontent.com";
    public byte[] Manifest = manifest;
    public Reply Mode;
    public readonly List<(long? Start, long? End)> Requests = [];
    public long Sent;
    public int DropConnections;
    string? _forwardRange;

    public void Reset(Reply mode)
    {
        Mode = mode;
        Requests.Clear();
        Sent = 0;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (DropConnections > 0)
        {
            DropConnections--;
            throw new HttpRequestException(HttpRequestError.ConnectionError, "Transient failure");
        }
        return Task.FromResult(Respond(request));
    }

    HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (request.Method != HttpMethod.Get || uri.Scheme != "https" ||
            request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
            throw new InvalidOperationException("Expected an anonymous HTTPS GET.");
        if (uri.Host == "api.github.com" && uri.AbsolutePath == Releases + "/latest")
        {
            if (Mode is Reply.NoRelease or Reply.Inaccessible) return new(HttpStatusCode.NotFound);
            object Asset(int id, string suffix, byte[] bytes) => new
            {
                id, name = "FluentFind-win-x64." + suffix, size = bytes.Length,
                digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes))
            };
            return new()
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    tag_name = "v" + version, draft = false, prerelease = false, body = "Test release",
                    assets = new[] { Asset(7, "json", Manifest), Asset(8, "zip", zip) }
                }))
            };
        }
        if (uri.Host == "api.github.com" && uri.AbsolutePath == Releases)
            return Mode == Reply.Inaccessible ? new(HttpStatusCode.NotFound) : new() { Content = new StringContent("[]") };

        var range = request.Headers.Range;
        if (uri.Host == "api.github.com" && uri.AbsolutePath.StartsWith(Releases + "/assets/"))
        {
            if (request.Headers.Accept.Single().MediaType != "application/octet-stream")
                throw new InvalidOperationException("Expected binary asset request.");
            _forwardRange = range?.ToString();
            var host = Mode == Reply.UnsafeRedirect ? Cdn + ".example.invalid" : Cdn;
            return new(HttpStatusCode.Found) { Headers = { Location = new Uri($"https://{host}/{uri.Segments[^1]}?test=1") } };
        }
        if (uri.Host != Cdn || uri.Query != "?test=1" || _forwardRange != range?.ToString())
            throw new InvalidOperationException("Unexpected redirect or lost Range header.");
        if (uri.AbsolutePath == "/7" && range == null) return new() { Content = new ByteArrayContent(Manifest) };
        if (uri.AbsolutePath != "/8") throw new InvalidOperationException("Unexpected asset.");

        var part = range?.Ranges.Single();
        Requests.Add((part?.From, part?.To));
        if (Mode == Reply.RejectRange && part != null) return new(HttpStatusCode.RequestedRangeNotSatisfiable);
        if (part == null || Mode is Reply.IgnoreRange or Reply.CorruptFull ||
            Mode == Reply.IgnoreSecondRange && Requests.Count == 2)
        {
            Sent += zip.Length;
            if (Mode != Reply.CorruptFull) return new() { Content = new ByteArrayContent(zip) };
            var damaged = zip.ToArray();
            damaged[0] ^= 1; // Change only the ZIP header so only a whole-file hash will detect it.
            return new() { Content = new ByteArrayContent(damaged) };
        }
        int start = checked((int)part.From!.Value), end = checked((int)part.To!.Value);
        var bytes = zip[start..(end + 1)];
        if (Mode == Reply.CorruptPart && Requests.Count == 2) bytes[0] ^= 1;
        int length = bytes.Length - (Mode == Reply.Truncated ? 1 : 0);
        Sent += length;
        var content = new ByteArrayContent(bytes, 0, length);
        content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, zip.Length + (Mode == Reply.BadRange ? 1 : 0));
        content.Headers.ContentLength = bytes.Length + (Mode == Reply.BadLength ? 1 : 0);
        return new(HttpStatusCode.PartialContent) { Content = content };
    }
}
