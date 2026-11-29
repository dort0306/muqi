using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Muqi.Domain;

namespace Muqi.Infrastructure;

public sealed record RottenRatings(int? Critics, int? Audience);

public sealed class RottenRatingsClient : IDisposable
{
    private const string ApplicationId = "79FRDP12PN";
    // This is the public search-only key used by the Rotten Tomatoes website.
    private const string SearchKey = "175588f6e5f8319b27702e4cc4013561";
    private const int MaxEntries = 512;
    private const int MaxResponse = 512 * 1024;
    private static readonly Uri Search = new($"https://{ApplicationId}-dsn.algolia.net/1/indexes/content/query");
    private readonly SemaphoreSlim requests = new(1);
    private readonly HttpClient http;
    private readonly string cachePath;
    private readonly Dictionary<string, Entry> cache;
    private DateTimeOffset nextRequest;

    public RottenRatingsClient(string directory) : this(directory, HttpTransport.CreateHandler()) { }

    internal RottenRatingsClient(string directory, HttpMessageHandler handler)
    {
        cachePath = Path.Combine(directory, "rotten-ratings.json");
        cache = ReadCache(cachePath);
        http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = MaxResponse };
    }

    public RottenRatings? Cached(string title, int year, LibraryKind kind)
    {
        lock (cache) return cache.GetValueOrDefault(Key(title, year, kind))?.Ratings;
    }

    public async Task<RottenRatings?> FetchAsync(string title, int year, LibraryKind kind, CancellationToken ct)
    {
        if (title.Length is 0 or > 256 || year is < 1888 or > 2200 || kind is not (LibraryKind.Movie or LibraryKind.Tv)) return null;
        string key = Key(title, year, kind);
        string type = kind == LibraryKind.Tv ? "tv" : "movie";
        await requests.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Entry? previous;
            lock (cache) previous = cache.GetValueOrDefault(key);
            var now = DateTimeOffset.UtcNow;
            if (previous != null && previous.Updated + TimeSpan.FromDays(previous.Ratings == null ? 1 : 7) > now)
                return previous.Ratings;
            if (nextRequest - now > TimeSpan.FromSeconds(1)) return previous?.Ratings;
            if (nextRequest > now) await Task.Delay(nextRequest - now, ct).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Post, Search)
            {
                Content = JsonContent.Create(new { query = title, filters = $"type:{type}", hitsPerPage = 30,
                    attributesToRetrieve = new[] { "title", "titles", "aka", "type", "releaseYear", "rottenTomatoes" },
                    attributesToHighlight = Array.Empty<string>() })
            };
            request.Headers.Add("X-Algolia-Application-Id", ApplicationId);
            request.Headers.Add("X-Algolia-API-Key", SearchKey);
            nextRequest = DateTimeOffset.UtcNow.AddSeconds(1);
            try
            {
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    nextRequest = response.Headers.RetryAfter?.Date ?? DateTimeOffset.UtcNow +
                        (response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
                else if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                    nextRequest = DateTimeOffset.UtcNow.AddMinutes(5);
                if (!response.IsSuccessStatusCode) return previous?.Ratings;
                string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var data = JsonDocument.Parse(json);
                var ratings = Parse(data.RootElement, title, year, type);
                await SaveAsync(key, ratings, ct).ConfigureAwait(false);
                return ratings;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or ObjectDisposedException ||
                error is OperationCanceledException && !ct.IsCancellationRequested)
            { return previous?.Ratings; }
        }
        finally { requests.Release(); }
    }

    private static RottenRatings? Parse(JsonElement data, string title, int year, string type)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array)
            throw new JsonException("烂番茄搜索响应缺少结果列表。");
        string titleKey = Names.Key(title);
        if (titleKey.Length == 0) return null;
        var matches = hits.EnumerateArray().Where(hit => Text(hit, "type") == type && Number(hit, "releaseYear") == year &&
            (Text(hit, "title") is { } candidate && Names.Key(candidate) == titleKey ||
             HasAlias(hit, "titles", titleKey) || HasAlias(hit, "aka", titleKey))).Take(2).ToArray();
        if (matches.Length != 1 || !matches[0].TryGetProperty("rottenTomatoes", out var scores)) return null;
        int? critics = Percent(scores, "criticsScore");
        int? audience = Percent(scores, "audienceScore");
        return critics == null && audience == null ? null : new RottenRatings(critics, audience);
    }

    private static int? Percent(JsonElement element, string name) => Number(element, name) is >= 0 and <= 100 and var value ? value : null;

    private static int? Number(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;

    private static string? Text(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HasAlias(JsonElement hit, string name, string titleKey) =>
        hit.TryGetProperty(name, out var aliases) && aliases.ValueKind == JsonValueKind.Array && aliases.EnumerateArray()
            .Any(alias => alias.ValueKind == JsonValueKind.String && Names.Key(alias.GetString()!) == titleKey);

    private static string Key(string title, int year, LibraryKind kind) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{kind}|{year}|{Names.Key(title)}"))));

    private static Dictionary<string, Entry> ReadCache(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length <= MaxResponse && JsonSerializer.Deserialize<Dictionary<string, Entry>>(input) is { } entries &&
                entries.Count <= MaxEntries && entries.Values.All(entry => entry != null)) return entries;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return [];
    }

    private async Task SaveAsync(string key, RottenRatings? ratings, CancellationToken ct)
    {
        Dictionary<string, Entry> snapshot;
        lock (cache)
        {
            cache[key] = new Entry(ratings, DateTimeOffset.UtcNow);
            if (cache.Count > MaxEntries) cache.Remove(cache.MinBy(pair => pair.Value.Updated).Key);
            snapshot = new Dictionary<string, Entry>(cache);
        }
        string temporary = cachePath + ".tmp";
        try
        {
            await using (var output = File.Create(temporary))
                await JsonSerializer.SerializeAsync(output, snapshot, cancellationToken: ct).ConfigureAwait(false);
            File.Move(temporary, cachePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose() => http.Dispose();

    private sealed record Entry(RottenRatings? Ratings, DateTimeOffset Updated);
}
