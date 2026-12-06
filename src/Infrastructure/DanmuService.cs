using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Muqi.Domain;

namespace Muqi.Infrastructure;

public sealed record DanmuEpisode(long Id, string AnimeTitle, string EpisodeTitle)
{
    public string Label => $"{AnimeTitle} · {EpisodeTitle}";
}

public sealed class DanmuService
{
    public const string Credential = "danmu-service";
    private static readonly HttpClient Client = new(HttpTransport.CreateHandler()) { MaxResponseContentBufferSize = DanmuXml.MaxBytes };
    private readonly Uri root;

    public DanmuService(string address)
    {
        if (!Uri.TryCreate(address.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请输入 HTTPS 服务根地址。本机回环服务也支持 HTTP。");
        root = uri;
    }

    public async Task<List<DanmuComment>?> MatchAndLoadAsync(DanmuMatch match, CancellationToken cancellation)
    {
        if (match.Season == null && match.Episode is int unseasoned)
        {
            // The match endpoint expects a season with an episode. Use the explicit episode filter when only a number is known.
            var candidates = await SearchAsync(match.Title, cancellation, unseasoned).ConfigureAwait(false);
            string key = Names.Key(match.Year is int year ? FormattableString.Invariant($"{match.Title} ({year})") : match.Title);
            var ids = candidates.Where(item => Names.Key(item.AnimeTitle) == key).Select(item => item.Id).Distinct().Take(2).ToArray();
            return ids is [long selected] ? await LoadAsync(selected, cancellation).ConfigureAwait(false) : null;
        }
        string title = match.Year is int date ? FormattableString.Invariant($"{match.Title} ({date})") : match.Title;
        string query = match is { Season: int season, Episode: int episode }
            ? FormattableString.Invariant($"{title} S{season:D2}E{episode:D2}") : title;
        using var body = new StringContent(JsonSerializer.Serialize(new { fileName = query }), Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(new Uri(root, "api/v2/match"), body, cancellation)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false));
        var result = document.RootElement;
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True ||
            !result.TryGetProperty("isMatched", out var matched) || matched.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException("弹幕服务返回了无效的匹配结果。");
        if (!matched.GetBoolean() || !ArrayProperty(result, "matches", out var matches) ||
            matches.GetArrayLength() != 1 || !TryEpisodeId(matches[0], out long id)) return null;
        return await LoadAsync(id, cancellation).ConfigureAwait(false);
    }

    public async Task<List<DanmuEpisode>> SearchAsync(string title, CancellationToken cancellation, int? episodeNumber = null)
    {
        string route = "api/v2/search/episodes?anime=" + Uri.EscapeDataString(title);
        if (episodeNumber is int number) route += FormattableString.Invariant($"&episode={number}");
        var bytes = await Client.GetByteArrayAsync(new Uri(root, route), cancellation)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        if (!ArrayProperty(document.RootElement, "animes", out var animes))
            throw new InvalidDataException("弹幕服务返回了无效的搜索结果。");
        List<DanmuEpisode> matches = [];
        foreach (var anime in animes.EnumerateArray())
        {
            if (!ArrayProperty(anime, "episodes", out var episodes)) continue;
            string name = StringProperty(anime, "animeTitle");
            foreach (var episode in episodes.EnumerateArray())
            {
                if (!TryEpisodeId(episode, out long id)) continue;
                matches.Add(new(id, name, StringProperty(episode, "episodeTitle")));
                if (matches.Count == 10_000) return matches;
            }
        }
        return matches;
    }

    public async Task<List<DanmuComment>> LoadAsync(long episode, CancellationToken cancellation)
    {
        var bytes = await Client.GetByteArrayAsync(new Uri(root, FormattableString.Invariant($"api/v2/comment/{episode}?format=xml")), cancellation)
            .ConfigureAwait(false);
        using var stream = new MemoryStream(bytes);
        return DanmuXml.Read(stream, cancellation);
    }

    private static bool ArrayProperty(JsonElement element, string key, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Array;
    }

    private static string StringProperty(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static bool TryEpisodeId(JsonElement episode, out long id)
    {
        id = 0;
        return episode.ValueKind == JsonValueKind.Object && episode.TryGetProperty("episodeId", out var value) &&
            long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }
}
