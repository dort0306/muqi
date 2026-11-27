using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Muqi.Domain;
using Muqi.Infrastructure;

namespace Muqi.SourceHost;

internal sealed class DavSource(MediaSource source, Secret? secret, HttpMessageHandler? handler = null) : IDisposable
{
    private readonly Uri root = SourcePaths.DavRoot(source.Root);
    private readonly HttpClient http = new(handler ?? HttpTransport.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly XNamespace Dav = "DAV:";

    public async Task<RemoteSubtitle[]> SubtitlesAsync(Asset asset, CancellationToken ct)
    {
        var directory = asset.Path.Contains('/') ? asset.Path[..asset.Path.LastIndexOf('/')] : "";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var matches = new List<RemoteSubtitle>();
        try
        {
            await foreach (var entry in ListAsync(directory, deadline.Token))
            {
                if (entry.Directory || entry.Size is <= 0 or > SubtitleNames.MaxBytes ||
                    SubtitleNames.Match(asset.Name, entry.Name) is not { } match) continue;
                matches.Add(new(entry, match));
                if (matches.Count == SubtitleNames.MaxTracks) break;
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is IOException or HttpRequestException or XmlException or OperationCanceledException) { }
        return matches.OrderBy(x => x.Entry.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async IAsyncEnumerable<MediaEntry> ListAsync(string relative,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var directory = Resolve(relative.Length == 0 ? "" : relative.TrimEnd('/') + "/");
        using var request = Create(new HttpMethod("PROPFIND"), directory);
        request.Headers.Add("Depth", "1");
        request.Content = new StringContent("""
            <propfind xmlns="DAV:"><prop><resourcetype/><getcontentlength/><getlastmodified/><getetag/></prop></propfind>
            """, Encoding.UTF8, "application/xml");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if ((int)response.StatusCode != 207) throw Status(response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var bounded = new LimitedReadStream(stream, timeout.Token, 64L * 1024 * 1024);
        using var reader = XmlReader.Create(bounded, new XmlReaderSettings { Async = true,
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64L * 1024 * 1024 });
        await reader.MoveToContentAsync();
        if (reader.LocalName != "multistatus" || reader.NamespaceURI != Dav.NamespaceName)
            throw new IOException("WebDAV 响应不是有效的多状态文档。");
        int seen = 0;
        bool partial = false;
        string prefix = Uri.UnescapeDataString(directory.AbsolutePath).TrimEnd('/') + "/";
        while (await reader.ReadAsync())
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 ||
                reader.LocalName != "response" || reader.NamespaceURI != Dav.NamespaceName) continue;
            if (++seen > 50_001) throw new IOException("不支持此 WebDAV 目录规模。");
            using var subtree = reader.ReadSubtree();
            var item = await XElement.LoadAsync(subtree, LoadOptions.None, timeout.Token);
            string href = item.Element(Dav + "href")?.Value ?? throw new IOException("WebDAV 条目缺少路径。");
            var uri = SourcePaths.DavChild(root, directory, href);
            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            var properties = item.Elements(Dav + "propstat").Where(x => Success(x.Element(Dav + "status")?.Value))
                .SelectMany(x => x.Elements(Dav + "prop").Elements()).ToList();
            var type = properties.FirstOrDefault(x => x.Name == Dav + "resourcetype");
            string? status = item.Element(Dav + "status")?.Value;
            if (type == null || (status != null && !Success(status))) { partial = true; continue; }
            if (path.TrimEnd('/') == prefix.TrimEnd('/')) continue;
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || path[prefix.Length..].TrimEnd('/').Contains('/'))
                throw new IOException("WebDAV Depth:1 响应包含非直接子项。");
            bool folder = type.Element(Dav + "collection") != null;
            var name = path[prefix.Length..].TrimEnd('/');
            string rootPath = Uri.UnescapeDataString(root.AbsolutePath);
            string relativePath = string.Join('/', path[rootPath.Length..].TrimEnd('/').Split('/').Select(Uri.EscapeDataString));
            var sizeText = properties.FirstOrDefault(x => x.Name == Dav + "getcontentlength")?.Value;
            long size = long.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out long parsedSize) ? parsedSize : -1;
            var modifiedText = properties.FirstOrDefault(x => x.Name == Dav + "getlastmodified")?.Value;
            long modified = DateTimeOffset.TryParse(modifiedText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var date) ? date.ToUnixTimeMilliseconds() : 0;
            string? etag = properties.FirstOrDefault(x => x.Name == Dav + "getetag")?.Value;
            yield return new(relativePath, name, size, modified, null, etag, folder);
        }
        if (partial) throw new IOException("WebDAV 返回了无法读取的条目，目录扫描不完整。");
    }

    public async Task<(bool Seek, long Size)> ProbeAsync(string path, Asset? asset, CancellationToken ct)
    {
        using var response = await OpenAsync(path, new ByteRange(0, 0), asset, ct);
        long size = response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength ?? -1;
        if (size < 0) throw new IOException("WebDAV 未提供媒体长度。");
        if (asset is { Size: >= 0 } && asset.Size != size) throw new IOException("媒体已发生变化，请重新扫描。");
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            ValidateRange(response, new ByteRange(0, 0), size);
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            byte[] sample = new byte[2];
            await input.ReadExactlyAsync(sample.AsMemory(0, 1), ct);
            if (await input.ReadAsync(sample, ct) != 0) throw new IOException("WebDAV 返回了无效探测字节。");
            return (true, size);
        }
        await using var sequential = await response.Content.ReadAsStreamAsync(ct);
        if (size > 0) await sequential.ReadExactlyAsync(new byte[1], ct);
        return (false, size);
    }

    public async Task<HttpResponseMessage> OpenAsync(string path, ByteRange? range, Asset? asset, CancellationToken ct)
    {
        using var request = Create(HttpMethod.Get, Resolve(path));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (range is { } r) request.Headers.Range = new RangeHeaderValue(r.Start, r.End);
        if (EntityTagHeaderValue.TryParse(asset?.ETag, out var tag) && !tag.IsWeak && tag.Tag != "*")
            request.Headers.IfMatch.Add(tag);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                throw Status(response.StatusCode);
            if (response.Content.Headers.ContentEncoding.Any(x => !x.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("WebDAV 返回了不受支持的内容编码。");
            if (asset is { } a)
            {
                if (EntityTagHeaderValue.TryParse(a.ETag, out var version) && !version.IsWeak &&
                    (response.Headers.ETag is { } actual && !version.Equals(actual)))
                    throw new IOException("媒体版本已改变，请重新扫描。");
                if (a.Modified > 0 && response.Content.Headers.LastModified is { } modified &&
                    Math.Abs(modified.ToUnixTimeMilliseconds() - a.Modified) >= 1000)
                    throw new IOException("媒体修改时间已改变，请重新扫描。");
            }
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    public static void ValidateRange(HttpResponseMessage response, ByteRange range, long length)
    {
        var actual = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || actual?.Unit != "bytes" ||
            actual.From != range.Start || actual.To != range.End || actual.Length != length ||
            (response.Content.Headers.ContentLength is long n && n != range.Length))
            throw new IOException("WebDAV 返回了错误的字节范围。");
    }

    private Uri Resolve(string path) => SourcePaths.DavChild(root, root, path);
    private HttpRequestMessage Create(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        if (secret != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(secret.User + ":" + secret.Password)));
        return request;
    }

    private static bool Success(string? status)
    {
        var parts = status?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts is { Length: >= 2 } && int.TryParse(parts[1], out var code) && code is >= 200 and < 300;
    }

    private static IOException Status(HttpStatusCode status) => new(status switch
    {
        HttpStatusCode.Unauthorized => "WebDAV 需要有效凭据（401）。",
        HttpStatusCode.Forbidden => "WebDAV 拒绝访问（403）。",
        HttpStatusCode.PreconditionFailed => "媒体版本已改变，请重新扫描。",
        HttpStatusCode.TooManyRequests => "WebDAV 请求受限，请稍后重试（429）。",
        >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "WebDAV 返回重定向，请配置最终 HTTPS 目录。",
        _ => $"WebDAV 请求失败（{(int)status}）。"
    });

    public void Dispose() => http.Dispose();

    private sealed class LimitedReadStream(Stream input, CancellationToken ct, long remaining) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            ct.ThrowIfCancellationRequested();
            int bytes = await input.ReadAsync(buffer[..(int)Math.Min(remaining + 1, buffer.Length)], ct);
            remaining -= bytes;
            if (remaining < 0) throw new IOException("WebDAV 目录 XML 超过 64 MiB。");
            return bytes;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal sealed record RemoteSubtitle(MediaEntry Entry, SubtitleMatch Match);

