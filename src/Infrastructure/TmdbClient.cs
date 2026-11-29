using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Collections.Concurrent;
using Muqi.Application;
using Muqi.Domain;

namespace Muqi.Infrastructure;

public sealed class TmdbClient : IDisposable
{
    public const string Credential = "tmdb-read-token";
    private readonly HttpClient http;
    private readonly Func<string?> token;
    private readonly SemaphoreSlim gate = new(1);
    private readonly ConcurrentDictionary<string, (JsonElement Value, DateTimeOffset Expires)> cache = new();
    private DateTimeOffset nextRequest;

    public TmdbClient() : this(() => WindowsCredentials.Read(Credential)?.Password) { }

    internal TmdbClient(Func<string?> token) : this(HttpTransport.CreateHandler(), token) { }

    internal TmdbClient(HttpMessageHandler handler, Func<string?> token)
    {
        this.token = token;
        http = new(handler) { BaseAddress = new Uri("https://api.themoviedb.org/3/"), Timeout = TimeSpan.FromSeconds(12) };
    }

    public async Task<List<MetadataCandidate>> SearchAsync(MediaName parsed, string query, CancellationToken ct)
    {
        bool tv = parsed.Kind == LibraryKind.Tv;
        string path = $"search/{(tv ? "tv" : "movie")}?include_adult=false&query={Uri.EscapeDataString(query[..Math.Min(query.Length, 256)])}";
        var result = new List<MetadataCandidate>();
        if (parsed.Year is int year)
            result.AddRange(Candidates(await GetAsync(path + $"&{(tv ? "first_air_date_year" : "primary_release_year")}={year}", "zh-CN", ct), "results", tv));
        result.AddRange(Candidates(await GetAsync(path, "zh-CN", ct), "results", tv));
        return result.DistinctBy(candidate => candidate.Id).Take(40).ToList();
    }

    public async Task<MetadataCandidate?> SelectAutomaticAsync(Asset asset, CancellationToken ct)
    {
        var parsed = asset.Parsed;
        if (parsed.NeedsReview) return null;
        int? id = parsed.Tmdb;
        if (parsed.Imdb is { } imdb)
        {
            var found = await GetAsync("find/" + Uri.EscapeDataString(imdb) + "?external_source=imdb_id", "zh-CN", ct);
            var candidates = Candidates(found, parsed.Kind == LibraryKind.Tv ? "tv_results" : "movie_results", parsed.Kind == LibraryKind.Tv).ToArray();
            id = candidates.Length == 1 ? candidates[0].Id : null;
            if (id is null) return null;
        }
        if (id is int explicitId) return await DetailAsync(parsed, explicitId, ct);

        string path = asset.Path.Contains('/') ? Uri.UnescapeDataString(asset.Path) : asset.Path;
        string? folder = Path.GetFileName(Path.GetDirectoryName(path));
        if (folder != null)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(folder, @"^season[ ._-]*\d+$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                folder = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)));
            if (!string.IsNullOrWhiteSpace(folder)) folder = Names.Parse(folder + ".mkv", LibraryKind.Movie).Title;
            if (folder != null && Names.Key(folder) is "MOVIES" or "FILMS" or "TV" or "SHOWS" or "MEDIA" or "电影" or "剧集" or "视频")
                folder = null;
        }
        var scored = (await SearchAsync(parsed, parsed.Title, ct))
            .Select(x => (Candidate: x, Match: Matching.Score(parsed, x.Title, x.Original, x.Year, folder)))
            .OrderByDescending(x => x.Match.Score).ToArray();
        if (scored.Length == 0) return null;
        var top = scored[0];
        if (top.Match.YearConflict || top.Match.Title < .92 || top.Match.Score < .90 ||
            (scored.Length > 1 && top.Match.Score - scored[1].Match.Score < .10) ||
            (parsed.Year == null && (top.Match.Title != 1 || top.Match.Context < .90 || scored.Length != 1))) return null;
        return await DetailAsync(parsed, top.Candidate.Id, ct);
    }

    public async Task<MetadataCandidate?> DetailAsync(MediaName parsed, int id, CancellationToken ct)
    {
        if (id <= 0) return null;
        bool tv = parsed.Kind == LibraryKind.Tv;
        string path = $"{(tv ? "tv" : "movie")}/{id}?append_to_response=credits";
        var detail = Extract(await GetAsync(path, "zh-CN", ct), tv);
        if (detail?.Details is not { } fields || detail.Id != id) return null;
        if (tv)
        {
            if (parsed.Season is not int season || parsed.Episodes.Length == 0) return null;
            var data = await GetAsync($"tv/{id}/season/{season}", "zh-CN", ct);
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("episodes", out var episodes) ||
                episodes.ValueKind != JsonValueKind.Array) return null;
            var available = episodes.EnumerateArray().Where(e => Integer(e, "episode_number") != null)
                .DistinctBy(e => Integer(e, "episode_number")).ToDictionary(e => Integer(e, "episode_number")!.Value);
            if (!parsed.Episodes.All(available.ContainsKey)) return null;
            if (parsed.Episodes.Length == 1)
                fields = fields with { EpisodeTitle = Get(available[parsed.Episodes[0]], "name") };
        }
        if (string.IsNullOrWhiteSpace(detail.Overview) || fields.PosterPath == null || fields.BackdropPath == null)
        {
            MetadataCandidate? fallback = null;
            try { fallback = Extract(await GetAsync(path, "en-US", ct), tv); }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException ||
                error is OperationCanceledException && !ct.IsCancellationRequested) { }
            if (fallback?.Details is { } english && fallback.Id == id)
            {
                if (string.IsNullOrWhiteSpace(detail.Overview)) detail = detail with { Overview = fallback.Overview };
                fields = fields with { PosterPath = fields.PosterPath ?? english.PosterPath,
                    BackdropPath = fields.BackdropPath ?? english.BackdropPath };
            }
        }
        return detail with { Details = fields };
    }

    public async Task<SeasonDetails?> SeasonDetailAsync(int id, int season, CancellationToken ct, bool force = false)
    {
        if (id <= 0 || season < 0) return null;
        string path = $"tv/{id}/season/{season}";
        var data = await GetAsync(path, "zh-CN", ct, force);
        if (data.ValueKind == JsonValueKind.Undefined) return null;
        if (Integer(data, "season_number") != season) throw new IOException("TMDB 返回的季信息不匹配。");
        var result = ReadSeason(data);
        if (result.Overview != null && result.PosterPath != null) return result;
        try
        {
            var english = await GetAsync(path, "en-US", ct, force);
            if (Integer(english, "season_number") == season)
            {
                var fallback = ReadSeason(english);
                result = new(result.Overview ?? fallback.Overview, result.PosterPath ?? fallback.PosterPath);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException ||
            error is OperationCanceledException && !ct.IsCancellationRequested) { }
        return result;

        static SeasonDetails ReadSeason(JsonElement item)
        {
            string? overview = Get(item, "overview");
            string? poster = Get(item, "poster_path");
            return new(string.IsNullOrWhiteSpace(overview) ? null : overview,
                ArtworkCache.ValidProviderPath(poster) ? poster : null);
        }
    }

    public async Task<MediaDetails> FetchArtworkAsync(MediaDetails details, ArtworkCache artwork, CancellationToken ct)
    {
        var (poster, backdrop) = await FetchImagesAsync(details.PosterPath, details.BackdropPath, artwork, ct);
        return details with { PosterKey = poster ?? details.PosterKey, BackdropKey = backdrop ?? details.BackdropKey };
    }

    public async Task<string?> FetchSeasonPosterAsync(string path, ArtworkCache artwork, CancellationToken ct)
    {
        var (poster, _) = await FetchImagesAsync(path, null, artwork, ct);
        return poster;
    }

    private async Task<(string? Poster, string? Backdrop)> FetchImagesAsync(string? posterPath, string? backdropPath,
        ArtworkCache artwork, CancellationToken ct)
    {
        if (posterPath == null && backdropPath == null) return (null, null);
        var configuration = await GetAsync("configuration", "zh-CN", ct);
        var images = Child(configuration, "images");
        if (Get(images, "secure_base_url") is not { } origin ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var root) ||
            root.AbsoluteUri != "https://image.tmdb.org/t/p/") return (null, null);
        string? posterSize = ImageSize(images, "poster_sizes", 500);
        string? backdropSize = ImageSize(images, "backdrop_sizes", 780);
        return (await Fetch(posterPath, posterSize), await Fetch(backdropPath, backdropSize));

        Task<string?> Fetch(string? path, string? size) => size != null && ArtworkCache.ValidProviderPath(path)
            ? artwork.FetchAsync(new Uri(root, size + path), ct)
            : Task.FromResult<string?>(null);
    }

    private static string? ImageSize(JsonElement images, string key, int target) =>
        Items(images, key).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            .Where(x => x.Length is >= 2 and <= 5 && x[0] == 'w' && x[1] != '0' && x.AsSpan(1).ToString().All(char.IsAsciiDigit))
            .OrderBy(x => Math.Abs(int.Parse(x[1..], System.Globalization.CultureInfo.InvariantCulture) - target)).FirstOrDefault();

    private async Task<JsonElement> GetAsync(string path, string locale, CancellationToken ct, bool force = false)
    {
        string relative = path + (path.Contains('?') ? "&" : "?") + "language=" + locale;
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!force && cache.TryGetValue(relative, out var stored) && stored.Expires > now) return stored.Value;
            var credential = token();
            if (string.IsNullOrWhiteSpace(credential)) throw new IOException("请先在设置中保存 TMDB Read Access Token。");
            if (nextRequest > now) await Task.Delay(nextRequest - now, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, relative);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            nextRequest = DateTimeOffset.UtcNow.AddMilliseconds(250);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                nextRequest = response.Headers.RetryAfter?.Date ??
                    DateTimeOffset.UtcNow + (response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2));
                throw new IOException("TMDB 请求受限，请稍后重试。");
            }
            JsonElement value = default;
            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                if (response.StatusCode != HttpStatusCode.OK) throw new IOException($"无法获取 TMDB 资料（{(int)response.StatusCode}）。");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(12));
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var output = new MemoryStream();
                byte[] part = new byte[8192];
                int count;
                while ((count = await input.ReadAsync(part, deadline.Token)) != 0)
                {
                    if (output.Length + count > 4 * 1024 * 1024) throw new IOException("TMDB 响应过大。");
                    output.Write(part, 0, count);
                }
                using var document = JsonDocument.Parse(output.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
                value = document.RootElement.Clone();
            }
            if (cache.Count >= 200) cache.Clear();
            cache[relative] = (value, DateTimeOffset.UtcNow.AddDays(value.ValueKind == JsonValueKind.Undefined ? 1 :
                path.StartsWith("search/", StringComparison.Ordinal) ? 7 : 30));
            return value;
        }
        catch (HttpRequestException error)
        {
            throw new IOException(HttpTransport.Explain(error, " TMDB"), error);
        }
        finally { gate.Release(); }
    }

    private static IEnumerable<MetadataCandidate> Candidates(JsonElement data, string key, bool tv) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var items) && items.ValueKind == JsonValueKind.Array
        ? items.EnumerateArray().Take(20).Select(x => Extract(x, tv)).OfType<MetadataCandidate>() : [];

    private static MetadataCandidate? Extract(JsonElement item, bool tv)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var node) || !node.TryGetInt32(out int id) || id <= 0)
            return null;
        string? original = Get(item, tv ? "original_name" : "original_title");
        string? title = Get(item, tv ? "name" : "title") ?? original;
        if (string.IsNullOrWhiteSpace(title)) return null;
        string? date = Get(item, tv ? "first_air_date" : "release_date");
        int? year = date is { Length: >= 4 } && int.TryParse(date[..4], out int value) ? value : null;
        var credits = Child(item, "credits");
        string? director = Items(credits, "crew").Where(x => Get(x, "job") == "Director")
            .Select(x => Get(x, "name")).OfType<string>().FirstOrDefault()
            ?? Items(item, "created_by").Select(x => Get(x, "name")).OfType<string>().FirstOrDefault();
        var poster = Get(item, "poster_path");
        var backdrop = Get(item, "backdrop_path");
        double? rating = Child(item, "vote_average") is { ValueKind: JsonValueKind.Number } vote &&
            vote.TryGetDouble(out double stars) && stars is >= 0 and <= 10 ? stars : null;
        int? runtime = Integer(item, "runtime") ?? Items(item, "episode_run_time")
            .Where(x => x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out _)).Select(x => (int?)x.GetInt32()).FirstOrDefault();
        var fields = new MediaDetails(original ?? title, year, date, runtime, rating, Integer(item, "vote_count"),
            NamesOf(item, "genres", 12), NamesOf(credits, "cast", 20), director, null,
            ArtworkCache.ValidProviderPath(poster) ? poster : null, ArtworkCache.ValidProviderPath(backdrop) ? backdrop : null);
        return new(id, title, original ?? title, year, Get(item, "overview"), fields);
    }

    private static string? Get(JsonElement item, string key)
    {
        if (Child(item, key) is not { ValueKind: JsonValueKind.String } value ||
            value.GetString() is not { } text) return null;
        int max = key == "overview" ? 8192 : 512;
        return text.Length > max ? text[..max] : text;
    }

    private static int? Integer(JsonElement item, string key) =>
        Child(item, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int number) ? number : null;

    private static JsonElement Child(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var child) ? child : default;

    private static IEnumerable<JsonElement> Items(JsonElement item, string key) =>
        Child(item, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    private static string[] NamesOf(JsonElement item, string key, int max) =>
        Items(item, key).Take(max).Select(x => Get(x, "name")).OfType<string>().ToArray();

    public void Dispose() { http.Dispose(); gate.Dispose(); }
}

