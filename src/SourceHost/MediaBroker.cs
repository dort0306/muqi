using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Muqi.Application;
using Muqi.Domain;

namespace Muqi.SourceHost;

internal sealed class MediaBroker : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly SemaphoreSlim reads = new(2);
    private readonly SemaphoreSlim subtitleReads = new(1);
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly DavSource source;
    private readonly Asset asset;
    private readonly bool seekable;
    private readonly long length;
    private readonly Dictionary<string, RemoteSubtitle> subtitleRoutes;
    private Uri? origin;
    public string Address => new Uri(origin!, "media/" + token).AbsoluteUri;
    public SubtitleFile[] Subtitles => subtitleRoutes.Select(entry =>
        new SubtitleFile(new Uri(origin!, entry.Key).AbsoluteUri, entry.Value.Entry.Name, entry.Value.Match)).ToArray();

    public MediaBroker(DavSource source, Asset asset, bool seekable, long length, RemoteSubtitle[]? subtitles = null)
    {
        this.source = source;
        this.asset = asset;
        this.seekable = seekable;
        this.length = length;
        subtitleRoutes = (subtitles ?? []).Select((subtitle, index) => (
                Path: $"/media/{token}/sub/{index}{Path.GetExtension(subtitle.Entry.Name).ToLowerInvariant()}", Subtitle: subtitle))
            .ToDictionary(x => x.Path, x => x.Subtitle, StringComparer.Ordinal);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 8;
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        app = builder.Build();
        app.Run(RespondAsync);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await app.StartAsync(ct);
        origin = new Uri(app.Urls.Single());
    }

    private async Task RespondAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        string path = request.Path.Value ?? "";
        string mediaPath = "/media/" + token;
        if (origin is null || request.Host.Value != origin.Authority || request.QueryString.HasValue ||
            path.Length < mediaPath.Length || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(path[..mediaPath.Length]), Encoding.ASCII.GetBytes(mediaPath)))
        {
            response.StatusCode = 404;
            return;
        }
        if (!HttpMethods.IsHead(request.Method) && !HttpMethods.IsGet(request.Method))
        {
            response.StatusCode = 405;
            return;
        }

        response.Headers.CacheControl = "no-store";
        response.ContentType = "application/octet-stream";
        if (path.Length != mediaPath.Length)
        {
            if (subtitleRoutes.TryGetValue(path, out var subtitle)) await RespondSubtitleAsync(context, subtitle.Entry);
            else response.StatusCode = 404;
            return;
        }
        response.Headers.AcceptRanges = seekable ? "bytes" : "none";
        if (HttpMethods.IsHead(request.Method))
        {
            response.ContentLength = length;
            return;
        }

        ByteRange? range = null;
        string header = request.Headers.Range.ToString();
        if (seekable && header.Length > 0 && !header.Contains(',') && header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            if (!ByteRange.TryParse(header, length, out var parsed))
            {
                response.StatusCode = 416;
                response.Headers.ContentRange = $"bytes */{length}";
                return;
            }
            range = parsed;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await reads.WaitAsync(timeout.Token);
            try
            {
                using var upstream = await source.OpenAsync(asset.Path, range, asset, timeout.Token);
                if (range is { } bytes)
                {
                    DavSource.ValidateRange(upstream, bytes, length);
                    response.StatusCode = 206;
                    response.Headers.ContentRange = $"bytes {bytes.Start}-{bytes.End}/{length}";
                }
                else if (upstream.StatusCode != HttpStatusCode.OK ||
                    (upstream.Content.Headers.ContentLength is { } upstreamLength && upstreamLength != length))
                    throw new IOException("WebDAV 返回了不完整媒体。");

                long remaining = range?.Length ?? length;
                response.ContentLength = remaining;
                await using var input = await upstream.Content.ReadAsStreamAsync(timeout.Token);
                byte[] buffer = new byte[64 * 1024];
                while (remaining > 0)
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), timeout.Token);
                    if (count == 0) throw new EndOfStreamException();
                    remaining -= count;
                    if (remaining == 0 && await input.ReadAsync(new byte[1], timeout.Token) != 0)
                        throw new IOException("WebDAV 返回了过多字节。");
                    await response.Body.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
            }
            finally { reads.Release(); }
        }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException)
        {
            if (response.HasStarted) context.Abort();
            else
            {
                response.Clear();
                response.StatusCode = 502;
            }
        }
    }

    private async Task RespondSubtitleAsync(HttpContext context, MediaEntry entry)
    {
        var response = context.Response;
        response.Headers.AcceptRanges = "none";
        response.ContentLength = entry.Size;
        if (HttpMethods.IsHead(context.Request.Method)) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await subtitleReads.WaitAsync(timeout.Token);
            try
            {
                using var upstream = await source.OpenAsync(entry.Path, null, null, timeout.Token);
                if (upstream.StatusCode != HttpStatusCode.OK ||
                    upstream.Content.Headers.ContentLength is long actual && actual != entry.Size)
                    throw new IOException("WebDAV 字幕长度已变化。");
                await using var stream = await upstream.Content.ReadAsStreamAsync(timeout.Token);
                byte[] bytes = new byte[(int)entry.Size];
                await stream.ReadExactlyAsync(bytes, timeout.Token);
                if (await stream.ReadAsync(new byte[1], timeout.Token) != 0)
                    throw new IOException("WebDAV 字幕超过已知大小。");
                await response.Body.WriteAsync(bytes, timeout.Token);
            }
            finally { subtitleReads.Release(); }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
        {
            if (response.HasStarted) context.Abort();
            else { response.Clear(); response.StatusCode = 502; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await app.StopAsync(timeout.Token); }
        finally { await app.DisposeAsync(); reads.Dispose(); subtitleReads.Dispose(); }
    }
}

