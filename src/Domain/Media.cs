using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Muqi.Domain;

public enum SourceKind { Local, Smb, WebDav }
public enum LibraryKind { Movie, Tv, Mixed }
public enum SegmentKind { Intro, Recap, Credits, Preview }
[Flags]
public enum ScanIncludes { None = 0, Extras = 1, Specials = 2, BonusFiles = 4 }

public sealed record MediaSource(string Id, SourceKind Kind, LibraryKind Library, string Name,
    string Root, string CredentialRef = "", string Health = "Unknown", bool MetadataEnabled = false,
    ScanIncludes Include = ScanIncludes.None);
public sealed record MediaEntry(string Path, string Name, long Size, long Modified, string? StableId,
    string? ETag, bool Directory = false, bool Placeholder = false, string? IgnoreReason = null)
{
    public string Version => ETag is { Length: > 0 } tag && !tag.StartsWith("W/", StringComparison.OrdinalIgnoreCase)
        ? "etag:" + tag : FormattableString.Invariant($"stat:{Size}:{Modified}");
}
public sealed record MediaName(string Title, int? Year, LibraryKind Kind, int? Season, int[] Episodes,
    string? Edition, string? Quality, int? Tmdb, string? Imdb, bool NeedsReview, int? AbsoluteEpisode = null,
    int ParserVersion = 0, bool CoordinatesConfirmed = false, bool IdConflict = false);
public sealed record EpisodeCoordinates(int Season, int[] Episodes)
{
    public MediaName Apply(MediaName parsed)
    {
        if (parsed.Kind != LibraryKind.Tv || Season is < 0 or > 999 || Episodes.Length is < 1 or > 10 ||
            Episodes.Any(episode => episode is < 0 or > 9999))
            throw new ArgumentException("请输入有效的剧集季号和集号。");
        return parsed with { Season = Season, Episodes = Episodes.Distinct().Order().ToArray(),
            NeedsReview = parsed.IdConflict, CoordinatesConfirmed = true };
    }
}
public sealed record Asset(string Id, string SourceId, string Path, string Name, string Version,
    long Size, long Modified, string? ETag, bool Placeholder, MediaName Parsed,
    string? TitleOverride = null, string? Overview = null, int? ProviderId = null, bool Matched = false, bool Missing = false,
    MediaDetails? Details = null, double? WatchPercent = null, bool ResumeSuggested = false, bool HasLocalOverview = false)
{
    public string Title => TitleOverride ?? Parsed.Title;
}
public sealed record MediaDetails(string OriginalTitle, int? Year, string? ReleaseDate, int? RuntimeMinutes,
    double? Rating, int? Votes, string[] Genres, string[] Cast, string? Director, string? EpisodeTitle,
    string? PosterPath, string? BackdropPath, string? PosterKey = null, string? BackdropKey = null);
public sealed record SeasonDetails(string? Overview, string? PosterPath, string? PosterKey = null);
public sealed record Progress(long Position, long Duration, bool Watched, long Updated, long Revision = 0)
{
    public long Resume => !Watched && Position >= 30_000 && Duration - Position > 10_000
        ? Position - 3_000 : 0;
}
public sealed record Segment(string Id, SegmentKind Kind, long Start, long End, bool Confirmed, string Origin)
{
    public bool Contains(long ms) => ms >= Start && ms < End;
}

public static partial class Names
{
    public const int ParserVersion = 2;
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".ts", ".m2ts", ".webm", ".wmv" };

    public static bool IsVideo(string name) => VideoExtensions.Contains(Path.GetExtension(name)) &&
        !Regex.IsMatch(Path.GetFileNameWithoutExtension(name), @"(^|[ ._-])sample($|[ ._-])", RegexOptions.IgnoreCase);

    public static string Key(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormKC).ToUpperInvariant(),
        @"[\p{P}\p{Z}\s]+", " ").Trim();

    public static MediaName Parse(string path, LibraryKind library)
    {
        var parts = path.Replace('\\','/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var raw = Path.GetFileNameWithoutExtension(parts[^1]);
        var tmdbMatches = TmdbId().Matches(raw);
        var imdbMatches = ImdbId().Matches(raw);
        int? tmdb = tmdbMatches.Count == 1 && int.TryParse(tmdbMatches[0].Groups[1].Value, out int id) && id > 0 ? id : null;
        string? imdb = imdbMatches.Count == 1 ? imdbMatches[0].Groups[1].Value.ToLowerInvariant() : null;
        var clean = CleanRelease(ImdbId().Replace(TmdbId().Replace(raw, ""), "").Trim(), out string? bracketQuality);
        var quality = Quality().Match(clean);
        if (quality.Success) clean = clean[..quality.Index].Trim(' ', '.', '_', '-');
        string? edition = null;
        var cut = Cut().Match(clean);
        if (cut.Success)
        {
            edition = NormalizeTitle(cut.Value);
            clean = clean.Remove(cut.Index, cut.Length);
        }
        var episode = Episode().Match(clean);
        var localEpisode = LocalEpisode().Match(clean);
        var absolute = AbsoluteEpisode().Match(clean);
        int? absoluteNumber = absolute.Success && (absolute.Index > 0 || library == LibraryKind.Tv)
            ? int.Parse(absolute.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        var seasonFolder = parts.Length > 1 ? SeasonFolder().Match(parts[^2]) : Match.Empty;
        int? folderSeason = seasonFolder.Success ? int.Parse(seasonFolder.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        int? season = null;
        int[] episodes = [];
        bool idConflict = tmdbMatches.Count > 1 || imdbMatches.Count > 1 ||
            (tmdb is not null && imdb is not null) || (tmdbMatches.Count == 1 && tmdb is null);
        bool review = idConflict || Regex.IsMatch(clean, @"(^\d{4}[-.]\d{2}[-.]\d{2}|\b(?:part|cd)[ ._-]*\d+$)", RegexOptions.IgnoreCase);
        if (episode.Success)
        {
            season = int.Parse(episode.Groups["s"].Value, CultureInfo.InvariantCulture);
            int first = int.Parse(episode.Groups["e"].Value, CultureInfo.InvariantCulture);
            if (episode.Groups["last"].Success)
            {
                int last = int.Parse(episode.Groups["last"].Value, CultureInfo.InvariantCulture);
                if (last < first || last - first >= 10) review = true;
                else episodes = Enumerable.Range(first, last - first + 1).ToArray();
            }
            else
            {
                episodes = episode.Groups["more"].Captures.Select(x => int.Parse(x.Value, CultureInfo.InvariantCulture))
                    .Prepend(first).Distinct().Order().ToArray();
                if (episodes.Length > 10) { episodes = []; review = true; }
            }
            clean = clean[..episode.Index];
            if (library == LibraryKind.Movie || folderSeason is int parentSeason && parentSeason != season ||
                localEpisode.Success) review = true;
        }
        else if (localEpisode.Success)
        {
            var number = localEpisode.Groups["bracket"].Success ? localEpisode.Groups["bracket"] : localEpisode.Groups["text"];
            episodes = [int.Parse(number.Value, CultureInfo.InvariantCulture)];
            season = folderSeason;
            clean = clean[..localEpisode.Index];
            if (season is null || library == LibraryKind.Movie || episodes[0] == 0) review = true;
        }
        else if (absoluteNumber.HasValue)
        {
            clean = clean[..absolute.Index];
            review = true;
        }
        if ((string.IsNullOrWhiteSpace(clean) || Key(clean) == "VIDEO") && parts.Length > 1)
        {
            if (!seasonFolder.Success || parts.Length > 2)
                clean = CleanRelease(seasonFolder.Success ? parts[^3] : parts[^2], out _);
            else review = true;
        }
        if (clean.TrimEnd(' ', '.', '_', '-') is { } preceding && PartNumber().IsMatch(preceding))
            review = true;
        var yearMatch = Year().Match(clean);
        int? year = null;
        if (yearMatch.Success && yearMatch.Index > 0 && !string.IsNullOrWhiteSpace(clean[..yearMatch.Index]))
        {
            year = int.Parse(yearMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            clean = clean[..yearMatch.Index];
        }
        var kind = episode.Success || localEpisode.Success || library == LibraryKind.Tv ? LibraryKind.Tv : LibraryKind.Movie;
        if (kind == LibraryKind.Tv && episodes.Length == 0) review = true;
        return new(NormalizeTitle(clean) is { Length: > 0 } title ? title : raw, year, kind, season, episodes,
            edition, quality.Success ? quality.Groups[1].Value : bracketQuality, tmdb, imdb, review, absoluteNumber,
            ParserVersion, IdConflict: idConflict);
    }

    public static bool IsBonusVideo(string name) =>
        IsVideo(name) && Bonus().IsMatch(CleanRelease(Path.GetFileNameWithoutExtension(name), out _));

    private static string CleanRelease(string input, out string? quality)
    {
        string text = input.Normalize(NormalizationForm.FormKC);
        string? detected = null;
        bool releaseEvidence = false;
        text = Bracket().Replace(text, match =>
        {
            string tag = match.Groups[1].Value.Trim();
            if (!ReleaseTag().IsMatch(tag)) return match.Value;
            releaseEvidence = true;
            var found = Quality().Match(tag);
            if (found.Success) detected ??= found.Groups[1].Value;
            return " ";
        }).Trim();
        var group = GroupPrefix().Match(text);
        if (group.Success && (releaseEvidence || LocalEpisode().IsMatch(text) || AbsoluteEpisode().IsMatch(text) || Episode().IsMatch(text)))
        {
            string remainder = text[group.Length..].TrimStart();
            if (LocalEpisode().Match(remainder) is not { Success: true, Index: 0 } &&
                AbsoluteEpisode().Match(remainder) is not { Success: true, Index: 0 } &&
                Year().Match(remainder) is not { Success: true, Index: 0 } &&
                Episode().Match(remainder) is not { Success: true, Index: 0 })
                text = remainder;
        }
        quality = detected;
        return text;
    }

    private static string NormalizeTitle(string input) => Regex.Replace(input, @"[._\s]+", " ").Trim(' ', '-');
    [GeneratedRegex(@"\{tmdb-(\d+)\}", RegexOptions.IgnoreCase)] private static partial Regex TmdbId();
    [GeneratedRegex(@"\{imdb-(tt\d+)\}", RegexOptions.IgnoreCase)] private static partial Regex ImdbId();
    [GeneratedRegex(@"(?:^|[ ._(-])((?:480|576|720|1080|1440|2160|4320)[pi]|web[-. ]?dl|blu[-. ]?ray|x26[45]|h26[45])\b", RegexOptions.IgnoreCase)] private static partial Regex Quality();
    [GeneratedRegex(@"(?:^|[ ._\[-])(?:S(?<s>[0-9]{1,3})E(?<e>[0-9]{1,4})(?:-E?(?<last>[0-9]{1,4})|(?:E(?<more>[0-9]{1,4}))*)|(?<s>[0-9]{1,3})x(?<e>[0-9]{1,4}))(?![0-9])", RegexOptions.IgnoreCase)] private static partial Regex Episode();
    [GeneratedRegex(@"(?:^|[ ._(\[])((?:18|19|20)[0-9]{2})[)\]]?[ ._-]*$")] private static partial Regex Year();
    [GeneratedRegex(@"(?:Director'?s[ ._-]+Cut|Extended(?:[ ._-]+Edition)?|Theatrical(?:[ ._-]+Cut)?)", RegexOptions.IgnoreCase)] private static partial Regex Cut();
    [GeneratedRegex(@"^(?:Season[ ._-]*|第\s*)([0-9]{1,3})(?:\s*季)?$", RegexOptions.IgnoreCase)] private static partial Regex SeasonFolder();
    [GeneratedRegex(@"(?:\[(?<bracket>[0-9]{1,2})\]|第\s*(?<text>[0-9]{1,3})\s*[话話集])(?:v[2-9])?[ ._-]*$", RegexOptions.IgnoreCase)] private static partial Regex LocalEpisode();
    [GeneratedRegex(@"(?:^|[ \[-])([0-9]{3})\]?(?:v[2-9])?[ ._-]*$", RegexOptions.IgnoreCase)] private static partial Regex AbsoluteEpisode();
    [GeneratedRegex(@"(?:\b(?:part|cour|cd)[ ._-]*[0-9]+|第[0-9]+(?:部分|部分集))$", RegexOptions.IgnoreCase)] private static partial Regex PartNumber();
    [GeneratedRegex(@"\[([^\[\]]+)\]")] private static partial Regex Bracket();
    [GeneratedRegex(@"^\[(?=[^\[\]]*\p{L})[^\[\]]{1,48}\]\s*(?=\S)")] private static partial Regex GroupPrefix();
    [GeneratedRegex(@"^(?:(?:480|576|720|1080|1440|2160|4320)[pi]|[1-9][0-9]{2,3}x[1-9][0-9]{2,3}|BDRip|BDRemux|Blu[ .-]?Ray|WEB[ .-]?(?:DL|Rip)|[xh][ .]?26[45]|HEVC|AVC|AV1|10[ .-]?bit|8[ .-]?bit|Hi10P|AAC|FLAC|DTS|xvid|[0-9a-f]{8})(?:[ /+._-]+(?:(?:480|576|720|1080|1440|2160|4320)[pi]|BDRip|BDRemux|HEVC|AVC|AV1|[xh][ .]?26[45]|10[ .-]?bit|8[ .-]?bit|Hi10P|AAC|FLAC|DTS))*$", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseTag();
    [GeneratedRegex(@"^(?:NC[ ._-]?(?:OP|ED)(?:[ ._-]?[0-9]{1,2})?|Menu(?:[ ._-]?[0-9]{1,2})?)$", RegexOptions.IgnoreCase)] private static partial Regex Bonus();
}

