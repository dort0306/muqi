using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Muqi.Application;
using Muqi.Domain;
using Muqi.Infrastructure;

namespace Muqi.Desktop;

public sealed class EpisodePreview
{
    private readonly EpisodePreviews owner;
    private readonly MediaSource source;
    private readonly Asset asset;
    private readonly string? nativeLibrary;

    internal EpisodePreview(EpisodePreviews owner, MediaSource source, Asset asset, string? nativeLibrary) =>
        (this.owner, this.source, this.asset, this.nativeLibrary) = (owner, source, asset, nativeLibrary);

    internal Task<string?> GetAsync(CancellationToken ct) => owner.GetAsync(source, asset, nativeLibrary, ct);
}

internal sealed class EpisodePreviews(string dataDirectory, CancellationToken lifetime)
{
    private const int MaxFrameBytes = 512 * 1024;
    private const long MaxCacheBytes = 256L * 1024 * 1024;
    private readonly string root = Path.Combine(dataDirectory, "episode-thumbnails");
    private readonly SemaphoreSlim worker = new(1);
    private readonly Dictionary<string, DateTimeOffset> retryAfter = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private CancellationTokenSource pending = new();
    private long? storedBytes;
    private bool suspended;

    public void Suspend(bool value)
    {
        lock (gate)
        {
            if (suspended == value) return;
            suspended = value;
            if (!value) return;
            pending.Cancel();
            pending.Dispose();
            pending = new CancellationTokenSource();
        }
    }

    public async Task<string?> GetAsync(MediaSource source, Asset asset, string? nativeLibrary, CancellationToken ct)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"1\n{asset.Id}\n{asset.Version}")));
        string path = Path.Combine(root, key + ".jpg");
        if (IsCached(path)) return path;
        if (asset.Missing || asset.Placeholder || source.Health == "Offline" ||
            !File.Exists(nativeLibrary ?? Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll"))) return null;

        CancellationTokenSource work;
        lock (gate)
        {
            if (suspended) return null;
            work = CancellationTokenSource.CreateLinkedTokenSource(ct, pending.Token, lifetime);
        }
        using (work)
        {
            await worker.WaitAsync(work.Token).ConfigureAwait(false);
            try
            {
                if (IsCached(path)) return path;
                if (retryAfter.TryGetValue(key, out var after) && after > DateTimeOffset.UtcNow) return null;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    var bytes = await CaptureAsync(source, asset, nativeLibrary, deadline.Token).ConfigureAwait(false);
                    if (bytes == null) return RetryLater(key);
                    await CacheAsync(path, bytes, deadline.Token).ConfigureAwait(false);
                    retryAfter.Remove(key);
                    return path;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !work.IsCancellationRequested)
                {
                    return RetryLater(key);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    return RetryLater(key);
                }
            }
            finally { worker.Release(); }
        }
    }

    private static bool IsCached(string path) =>
        File.Exists(path) && new FileInfo(path).Length is > 0 and <= MaxFrameBytes;

    private string? RetryLater(string key)
    {
        if (retryAfter.Count >= 512) retryAfter.Clear();
        retryAfter[key] = DateTimeOffset.UtcNow.AddMinutes(2);
        return null;
    }

    private static async Task<byte[]?> CaptureAsync(MediaSource source, Asset asset, string? native, CancellationToken ct)
    {
        await using var files = await ChildHost.StartAsync("SourceHost", ct).ConfigureAwait(false);
        await files.Channel.SendAsync("source", new SourceRequest(source, "thumbnail", asset), ct).ConfigureAwait(false);
        var sourceReply = await files.Channel.ReadAsync(ct).ConfigureAwait(false);
        if (sourceReply.Type != "lease") return null;
        var lease = HostChannel.Payload<MediaLease>(sourceReply);
        if (asset.Version != lease.Version && (source.Kind == SourceKind.WebDav || asset.Version.StartsWith("sample:", StringComparison.Ordinal)))
            return null;

        await using var player = await ChildHost.StartAsync("PlayerHost", ct).ConfigureAwait(false);
        await player.Channel.SendAsync("thumbnail", new ThumbnailRequest(lease, native), ct).ConfigureAwait(false);
        var frame = await player.Channel.ReadAsync(ct).ConfigureAwait(false);
        if (frame.Type != "thumbnail") return null;
        var bytes = HostChannel.Payload<byte[]>(frame);
        return bytes.Length <= MaxFrameBytes && ArtworkCache.HasSafeJpegDimensions(bytes) ? bytes : null;
    }

    private async Task CacheAsync(string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(root);
        var directory = new DirectoryInfo(root);
        storedBytes ??= CachedFiles(directory).Sum(file => file.Length);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        storedBytes += bytes.Length;
        if (storedBytes <= MaxCacheBytes) return;
        foreach (var file in CachedFiles(directory).OrderBy(x => x.LastWriteTimeUtc))
        {
            if (string.Equals(file.FullName, path, StringComparison.OrdinalIgnoreCase)) continue;
            long length = file.Length;
            try { file.Delete(); storedBytes -= length; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (storedBytes <= MaxCacheBytes) break;
        }
    }

    private static IEnumerable<FileInfo> CachedFiles(DirectoryInfo directory) => directory.EnumerateFiles("*.jpg")
        .Where(file => Path.GetFileNameWithoutExtension(file.Name) is { Length: 64 } key &&
            key.All(char.IsAsciiHexDigit) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint));
}
