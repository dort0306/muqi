using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Muqi.Infrastructure;

public sealed partial class ArtworkCache : IDisposable
{
    private const int MaxBytes = 10 * 1024 * 1024;
    private const long MaxCacheBytes = 2L * 1024 * 1024 * 1024;
    private readonly string root;
    private readonly HttpClient http;
    private readonly SemaphoreSlim writes = new(1);
    private long? storedBytes;

    public static string DefaultRoot => Path.Combine(LibraryStore.DataDirectory, "artwork");

    public ArtworkCache() : this(DefaultRoot) { }

    internal ArtworkCache(string root, HttpMessageHandler? handler = null)
    {
        this.root = root;
        http = new(handler ?? HttpTransport.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static string? LocalPath(string? key) => ValidKey(key) ? Path.Combine(DefaultRoot, key! + ".jpg") : null;
    internal static bool ValidProviderPath(string? path) => path != null && ImagePath().IsMatch(path);

    public async Task<string?> FetchAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || uri.IdnHost != "image.tmdb.org" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !CdnPath().IsMatch(uri.AbsolutePath)) return null;
        string key = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(uri.AbsoluteUri)));
        await writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string file = Path.Combine(root, key + ".jpg");
            if (File.Exists(file))
            {
                Touch(file);
                return key;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK ||
                    response.Content.Headers.ContentType?.MediaType != "image/jpeg" ||
                    response.Content.Headers.ContentLength is > MaxBytes) return null;
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                using var output = new MemoryStream();
                byte[] buffer = new byte[16 * 1024];
                int bytes;
                while ((bytes = await input.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) != 0)
                {
                    if (output.Length + bytes > MaxBytes) return null;
                    output.Write(buffer, 0, bytes);
                }
                if (!HasSafeJpegDimensions(output.GetBuffer().AsSpan(0, (int)output.Length))) return null;

                Directory.CreateDirectory(root);
                storedBytes ??= Files().Sum(x => x.Length);
                var temporary = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    await File.WriteAllBytesAsync(temporary, output.ToArray(), deadline.Token).ConfigureAwait(false);
                    File.Move(temporary, file, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                storedBytes += output.Length;
                Trim(file);
                return key;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException) { return null; }
        }
        finally { writes.Release(); }
    }

    private IEnumerable<FileInfo> Files() => new DirectoryInfo(root).EnumerateFiles("*.jpg")
        .Where(x => ValidKey(Path.GetFileNameWithoutExtension(x.Name)) && !x.Attributes.HasFlag(FileAttributes.ReparsePoint));

    private void Trim(string keep)
    {
        if (storedBytes <= MaxCacheBytes) return;
        foreach (var item in Files().OrderBy(x => x.LastWriteTimeUtc))
        {
            if (item.FullName.Equals(keep, StringComparison.OrdinalIgnoreCase)) continue;
            long bytes = item.Length;
            try { item.Delete(); storedBytes -= bytes; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (storedBytes <= MaxCacheBytes) break;
        }
    }

    public static void Touch(string file)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) >= TimeSpan.FromHours(12))
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static bool HasSafeJpegDimensions(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8 || data[^2] != 0xFF || data[^1] != 0xD9)
            return false;
        int index = 2;
        while (index < data.Length - 3 && data[index++] == 0xFF)
        {
            while (index < data.Length && data[index] == 0xFF) index++;
            if (index + 2 >= data.Length) return false;
            byte marker = data[index++];
            if (marker is 0xDA or 0xD9 or 0) return false;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[index..]);
            if (length < 2 || length > data.Length - index) return false;
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                if (length < 8 || data[index + 2] != 8) return false;
                int height = BinaryPrimitives.ReadUInt16BigEndian(data[(index + 3)..]);
                int width = BinaryPrimitives.ReadUInt16BigEndian(data[(index + 5)..]);
                return width > 0 && height > 0 && (long)width * height <= 40_000_000;
            }
            index += length;
        }
        return false;
    }

    private static bool ValidKey(string? key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigit);

    [GeneratedRegex(@"\A/[A-Za-z0-9_-]{1,100}\.jpg\z", RegexOptions.IgnoreCase)]
    private static partial Regex ImagePath();

    [GeneratedRegex(@"\A/t/p/w[1-9][0-9]{1,3}/[A-Za-z0-9_-]{1,100}\.jpg\z", RegexOptions.IgnoreCase)]
    private static partial Regex CdnPath();

    public void Dispose() { http.Dispose(); writes.Dispose(); }
}
