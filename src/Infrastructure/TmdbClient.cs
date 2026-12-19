using System.Net.Http;
using System.Text.Json;
using Muqi.Application;
using Muqi.Domain;

namespace Muqi.Infrastructure;

public sealed record MatchEvidence(int Id, string Title, int? Year, double Score, double TitleScore, double ContextScore,
    string? Rejection);

public sealed record AutomaticMatch(MetadataCandidate? Candidate, bool NeedsReview, string Reason,
    string? Query = null, MatchEvidence[]? Evidence = null);

public sealed partial class TmdbClient : IDisposable
{
    public const string Credential = "tmdb-read-token";
    private readonly HttpClient http;
    private readonly Func<string?> token;
    public TmdbClient() : this(() => WindowsCredentials.Read(Credential)?.Password) { }

    internal TmdbClient(Func<string?> token) : this(HttpTransport.CreateHandler(), token) { }

    public TmdbClient(Func<DateTimeOffset> readThrottle, Action<DateTimeOffset> saveThrottle) :
        this(HttpTransport.CreateHandler(), () => WindowsCredentials.Read(Credential)?.Password, readThrottle, saveThrottle) { }

    internal TmdbClient(HttpMessageHandler handler, Func<string?> token, Func<DateTimeOffset>? readThrottle = null,
        Action<DateTimeOffset>? saveThrottle = null, TimeProvider? time = null)
    {
        this.token = token;
        pausedUntil = readThrottle?.Invoke() ?? DateTimeOffset.MinValue;
        this.saveThrottle = saveThrottle;
        this.time = time ?? TimeProvider.System;
        http = new(handler) { BaseAddress = new Uri("https://api.themoviedb.org/3/"), Timeout = TimeSpan.FromSeconds(12) };
    }

    public void CheckCredentials() => _ = ReadToken();

    private string ReadToken() => token() is { } value && !string.IsNullOrWhiteSpace(value) ? value :
        throw new TmdbAuthException("请先在设置中保存 TMDB Read Access Token。");

    public async Task<List<MetadataCandidate>> SearchAsync(MediaName parsed, string query, CancellationToken ct) =>
        (await SearchCandidatesAsync(parsed, query, ct, -1)).Candidates;

    private async Task<(List<MetadataCandidate> Candidates, bool Incomplete)> SearchCandidatesAsync(
        MediaName parsed, string query, CancellationToken ct, long refresh)
    {
        bool tv = parsed.Kind == LibraryKind.Tv;
        int length = Math.Min(query.Length, 256);
        if (length < query.Length && char.IsHighSurrogate(query[length - 1])) length--;
        string path = $"search/{(tv ? "tv" : "movie")}?include_adult=false&query={Uri.EscapeDataString(query[..length])}";
        var result = new List<MetadataCandidate>();
        bool incomplete = false;
        if (parsed.Year is int year)
            await AddAsync(path + $"&{(tv ? "first_air_date_year" : "primary_release_year")}={year}");
        await AddAsync(path);
        return (result.DistinctBy(candidate => candidate.Id).ToList(), incomplete);

        async Task AddAsync(string request)
        {
            var data = await GetAsync(request, "zh-CN", ct, refresh);
            var items = Child(data, "results");
            incomplete |= Integer(data, "total_pages") > 1 ||
                items.ValueKind == JsonValueKind.Array && items.GetArrayLength() >= 20 && Integer(data, "total_results") != 20;
            result.AddRange(Candidates(data, "results", tv));
        }
    }

    public async Task<MetadataCandidate?> SelectAutomaticAsync(Asset asset, CancellationToken ct) =>
        (await MatchAutomaticAsync(asset, ct)).Candidate;

    public async Task<AutomaticMatch> MatchAutomaticAsync(Asset asset, CancellationToken ct, long refresh = -1)
    {
        var parsed = asset.Parsed;
        if (parsed.NeedsReview) return new(null, true, "命名、季集或外部 ID 需要确认。");
        int? id = parsed.Tmdb;
        if (parsed.Imdb is { } imdb)
        {
            var found = await GetAsync("find/" + Uri.EscapeDataString(imdb) + "?external_source=imdb_id", "zh-CN", ct, refresh);
            var candidates = Candidates(found, parsed.Kind == LibraryKind.Tv ? "tv_results" : "movie_results", parsed.Kind == LibraryKind.Tv).ToArray();
            id = candidates.Length == 1 ? candidates[0].Id : null;
            if (id is null) return new(null, true, "IMDb ID 未找到唯一且同类型的作品。");
        }
        if (id is int explicitId)
        {
            var match = await DetailAsync(parsed, explicitId, ct, refresh);
            return match == null ? new(null, true, "显式 ID 的作品、类型或季集无法核对。") :
                new(match, false, "已校验显式 ID。");
        }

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
        string query = parsed.Title;
        var search = await SearchCandidatesAsync(parsed, query, ct, refresh);
        var scored = search.Candidates
            .Select(x => (Candidate: x, Match: Matching.Score(parsed, x.Title, x.Original, x.Year, folder)))
            .ToArray();
        if (scored.Length == 0) return new(null, search.Incomplete, search.Incomplete ? "候选结果不完整。" : "TMDB 未返回候选。", query);
        double requiredTitle = parsed.Year == null ? 1 : .92;
        bool checkAliases = parsed.Kind == LibraryKind.Tv && !search.Incomplete && scored.Length <= 5 &&
            !scored.Any(x => !x.Match.YearConflict && x.Match.Title >= requiredTitle);
        if (checkAliases)
        {
            for (int index = 0; index < scored.Length; index++)
            {
                var (candidate, score) = scored[index];
                if (score.YearConflict) continue;
                var aliases = await AlternativeTvTitlesAsync(candidate.Id, ct, refresh);
                scored[index] = (candidate, Matching.Score(parsed, candidate.Title, candidate.Original, candidate.Year, folder, aliases));
            }
        }
        bool strongYear = parsed.Year != null && scored.Any(x => x.Match.Title == 1 && x.Candidate.Year == parsed.Year);
        double Rank(MetadataCandidate candidate, (double Score, double Title, double Context, bool YearConflict) score) =>
            strongYear ? (0.6 * score.Title + 0.25 * (candidate.Year == parsed.Year ? 1 :
                candidate.Year is int y && Math.Abs(y - parsed.Year!.Value) == 1 ? 0.6 : 0)) / 0.85 :
                parsed.Year == null ? score.Title : score.Score;
        var ranked = scored.Select(x => (x.Candidate, x.Match, Rank: Rank(x.Candidate, x.Match)))
            .OrderByDescending(x => x.Rank).ThenBy(x => x.Candidate.Id).ToArray();
        Dictionary<int, string> rejected = [];
        foreach (var item in ranked)
        {
            if (item.Match.YearConflict) rejected[item.Candidate.Id] = "年份冲突";
            else if (parsed.Year == null && item.Match.Title < 1) rejected[item.Candidate.Id] = "没有年份且标题不完全一致";
            else if (parsed.Year != null && (item.Match.Title < requiredTitle || item.Rank < .90))
                rejected[item.Candidate.Id] = "低于自动确认阈值";
        }
        if (parsed.Year == null)
        {
            var exact = ranked.Where(x => !rejected.ContainsKey(x.Candidate.Id)).ToArray();
            if (search.Incomplete || exact.Length > 5) return Result(null, true, "搜索结果过多或不完整，无法排除歧义。");
            if (parsed.Kind == LibraryKind.Tv)
            {
                foreach (var item in exact)
                    if (!(await FindEpisodesAsync(parsed, item.Candidate.Id, ct, refresh)).Exists)
                        rejected[item.Candidate.Id] = "没有对应季集";
            }
            var eligible = exact.Where(x => !rejected.ContainsKey(x.Candidate.Id)).ToArray();
            if (eligible.Length != 1)
                return Result(null, eligible.Length > 1 || ranked[0].Rank >= .65,
                    eligible.Length > 1 ? "多部同名作品仍符合条件。" : "没有标题与季集均符合的候选。");
            return await ConfirmAsync(eligible[0].Candidate, "已核对唯一的精确标题候选。");
        }

        var top = ranked[0];
        if (rejected.ContainsKey(top.Candidate.Id))
            return Result(null, top.Rank >= .65, "候选未达到自动确认条件。");
        if (ranked.Length > 1 && top.Rank - ranked[1].Rank < .10)
            return Result(null, true, "同类候选分差不足。");
        return await ConfirmAsync(top.Candidate, strongYear ? "标题与年份完全一致。" : "候选达到评分和分差门槛。");

        async Task<AutomaticMatch> ConfirmAsync(MetadataCandidate selected, string reason)
        {
            var detail = await DetailAsync(parsed, selected.Id, ct, refresh);
            if (detail == null || parsed.Year is int year && detail.Year is int actual && Math.Abs(year - actual) > 1)
            {
                rejected[selected.Id] = "详情的类型、年份或季集无法确认";
                return Result(null, true, "详情未通过核对。");
            }
            return Result(detail, false, checkAliases ? "已核对 TMDB 别名及季集。" : reason);
        }

        AutomaticMatch Result(MetadataCandidate? candidate, bool review, string reason) => new(candidate, review, reason, query,
            ranked.Take(5).Select(x => new MatchEvidence(x.Candidate.Id, x.Candidate.Title, x.Candidate.Year, x.Rank,
                x.Match.Title, x.Match.Context, rejected.GetValueOrDefault(x.Candidate.Id))).ToArray());
    }

    private async Task<string[]> AlternativeTvTitlesAsync(int id, CancellationToken ct, long refresh)
    {
        var data = await GetAsync($"tv/{id}/alternative_titles", "zh-CN", ct, refresh);
        if (data.ValueKind == JsonValueKind.Undefined) return [];
        if (Child(data, "results").ValueKind != JsonValueKind.Array || Integer(data, "id") is int actual && actual != id)
            throw new TmdbRequestException("TMDB 返回了无法核对的剧集别名。");
        return Items(data, "results").Take(64).Select(item => Get(item, "title")).OfType<string>().ToArray();
    }

    public async Task<MetadataCandidate?> DetailAsync(MediaName parsed, int id, CancellationToken ct, long refresh = -1)
    {
        if (id <= 0) return null;
        bool tv = parsed.Kind == LibraryKind.Tv;
        string path = $"{(tv ? "tv" : "movie")}/{id}?append_to_response=credits";
        var detail = Extract(await GetAsync(path, "zh-CN", ct, refresh), tv);
        if (detail?.Details is not { } fields || detail.Id != id) return null;
        if (tv)
        {
            var episodes = await FindEpisodesAsync(parsed, id, ct, refresh);
            if (!episodes.Exists) return null;
            fields = fields with { EpisodeTitle = episodes.Title };
        }
        if (string.IsNullOrWhiteSpace(detail.Overview) || fields.PosterPath == null || fields.BackdropPath == null)
        {
            MetadataCandidate? fallback = null;
            try { fallback = Extract(await GetAsync(path, "en-US", ct, refresh), tv); }
            catch (Exception error) when (TranslationUnavailable(error, ct)) { }
            if (fallback?.Details is { } english && fallback.Id == id)
            {
                if (string.IsNullOrWhiteSpace(detail.Overview)) detail = detail with { Overview = fallback.Overview };
                fields = fields with { PosterPath = fields.PosterPath ?? english.PosterPath,
                    BackdropPath = fields.BackdropPath ?? english.BackdropPath };
            }
        }
        return detail with { Details = fields };
    }

    private async Task<(bool Exists, string? Title)> FindEpisodesAsync(MediaName parsed, int id, CancellationToken ct, long refresh)
    {
        if (parsed.Season is not int season || parsed.Episodes.Length == 0) return (false, null);
        var data = await GetAsync($"tv/{id}/season/{season}", "zh-CN", ct, refresh);
        if (data.ValueKind == JsonValueKind.Undefined) return (false, null);
        var episodes = Child(data, "episodes");
        if (episodes.ValueKind != JsonValueKind.Array || Integer(data, "season_number") is int actual && actual != season)
            throw new TmdbRequestException("TMDB 返回了无法核对的季集数据。");
        if (episodes.EnumerateArray().Any(item => Integer(item, "episode_number") == null))
            throw new TmdbRequestException("TMDB 返回了不完整的季集数据。");
        var available = episodes.EnumerateArray()
            .DistinctBy(e => Integer(e, "episode_number")).ToDictionary(e => Integer(e, "episode_number")!.Value);
        if (!parsed.Episodes.All(available.ContainsKey)) return (false, null);
        return (true, parsed.Episodes.Length == 1 ? Get(available[parsed.Episodes[0]], "name") : null);
    }

    private static bool TranslationUnavailable(Exception error, CancellationToken ct) =>
        error is TmdbRequestException or JsonException || error is OperationCanceledException && !ct.IsCancellationRequested;

    public async Task<SeasonDetails?> SeasonDetailAsync(int id, int season, CancellationToken ct, bool force = false)
    {
        if (id <= 0 || season < 0) return null;
        string path = $"tv/{id}/season/{season}";
        long refresh = force ? BeginRefresh() : -1;
        var data = await GetAsync(path, "zh-CN", ct, refresh);
        if (data.ValueKind == JsonValueKind.Undefined) return null;
        if (Integer(data, "season_number") != season) throw new IOException("TMDB 返回的季信息不匹配。");
        var result = ReadSeason(data);
        if (result.Overview != null && result.PosterPath != null) return result;
        try
        {
            var english = await GetAsync(path, "en-US", ct, refresh);
            if (Integer(english, "season_number") == season)
            {
                var fallback = ReadSeason(english);
                result = new(result.Overview ?? fallback.Overview, result.PosterPath ?? fallback.PosterPath);
            }
        }
        catch (Exception error) when (TranslationUnavailable(error, ct)) { }
        return result;

        static SeasonDetails ReadSeason(JsonElement item)
        {
            string? overview = Get(item, "overview");
            string? poster = Get(item, "poster_path");
            return new(string.IsNullOrWhiteSpace(overview) ? null : overview,
                ArtworkCache.ValidProviderPath(poster) ? poster : null);
        }
    }

    public async Task<MediaDetails> FetchArtworkAsync(MediaDetails details, ArtworkCache artwork, CancellationToken ct, long refresh = -1)
    {
        var (poster, backdrop) = await FetchImagesAsync(details.PosterKey == null ? details.PosterPath : null,
            details.BackdropKey == null ? details.BackdropPath : null, artwork, ct, refresh);
        return details with { PosterKey = poster ?? details.PosterKey, BackdropKey = backdrop ?? details.BackdropKey };
    }

    public async Task<string?> FetchSeasonPosterAsync(string path, ArtworkCache artwork, CancellationToken ct)
    {
        var (poster, _) = await FetchImagesAsync(path, null, artwork, ct);
        return poster;
    }

    private async Task<(string? Poster, string? Backdrop)> FetchImagesAsync(string? posterPath, string? backdropPath,
        ArtworkCache artwork, CancellationToken ct, long refresh = -1)
    {
        if (posterPath == null && backdropPath == null) return (null, null);
        var configuration = await GetAsync("configuration", "zh-CN", ct, refresh);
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

    public void Dispose() => http.Dispose();
}

