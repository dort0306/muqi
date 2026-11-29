using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Muqi.Domain;

public enum SourceKind { Local, Smb, WebDav }
public enum LibraryKind { Movie, Tv, Mixed }
public enum SegmentKind { Intro, Recap, Credits, Preview }

public sealed record MediaSource(string Id, SourceKind Kind, LibraryKind Library, string Name,
    string Root, string CredentialRef = "", string Health = "Unknown", bool MetadataEnabled = false);
public sealed record MediaEntry(string Path, string Name, long Size, long Modified, string? StableId,
    string? ETag, bool Directory = false, bool Placeholder = false)
{
    public string Version => ETag is { Length: > 0 } tag && !tag.StartsWith("W/", StringComparison.OrdinalIgnoreCase)
        ? "etag:" + tag : FormattableString.Invariant($"stat:{Size}:{Modified}");
}
public sealed record MediaName(string Title, int? Year, LibraryKind Kind, int? Season, int[] Episodes,
    string? Edition, string? Quality, int? Tmdb, string? Imdb, bool NeedsReview);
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
        var clean = ImdbId().Replace(TmdbId().Replace(raw, ""), "").Trim();
        var quality = Quality().Match(clean);
        if (quality.Success) clean = clean[..quality.Index].Trim(' ', '.', '_', '-', '[');
        var episode = Episode().Match(clean);
        int? season = null;
        int[] episodes = [];
        bool review = tmdbMatches.Count > 1 || imdbMatches.Count > 1 || (tmdb is not null && imdb is not null)
            || Regex.IsMatch(clean, @"(^\d{4}[-.]\d{2}[-.]\d{2}|[ -]\d{3}$|\b(?:part|cd)[ ._-]*\d+$)", RegexOptions.IgnoreCase);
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
            if (library == LibraryKind.Movie) review = true;
        }
        string? edition = null;
        var cut = Cut().Match(clean);
        if (cut.Success)
        {
            edition = NormalizeTitle(cut.Value);
            clean = clean.Remove(cut.Index, cut.Length);
        }
        if ((string.IsNullOrWhiteSpace(clean) || Key(clean) == "VIDEO") && parts.Length > 1)
        {
            var parent = parts[^2];
            clean = parts.Length > 2 && Regex.IsMatch(parent, @"^season[ ._-]*\d+$", RegexOptions.IgnoreCase)
                ? parts[^3] : parent;
        }
        var yearMatch = Year().Match(clean);
        int? year = null;
        if (yearMatch.Success && yearMatch.Index > 0)
        {
            year = int.Parse(yearMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            clean = clean[..yearMatch.Index];
        }
        var kind = episode.Success || library == LibraryKind.Tv ? LibraryKind.Tv : LibraryKind.Movie;
        if (kind == LibraryKind.Tv && episodes.Length == 0) review = true;
        return new(NormalizeTitle(clean) is { Length: > 0 } title ? title : raw, year, kind, season, episodes,
            edition, quality.Success ? quality.Groups[1].Value : null, tmdb, imdb, review);
    }

    private static string NormalizeTitle(string input) => Regex.Replace(input, @"[._\s]+", " ").Trim(' ', '-', '[', '(');
    [GeneratedRegex(@"\{tmdb-(\d+)\}", RegexOptions.IgnoreCase)] private static partial Regex TmdbId();
    [GeneratedRegex(@"\{imdb-(tt\d+)\}", RegexOptions.IgnoreCase)] private static partial Regex ImdbId();
    [GeneratedRegex(@"(?:^|[ ._(-])((?:480|576|720|1080|1440|2160|4320)[pi]|web[-. ]?dl|blu[-. ]?ray|x26[45]|h26[45])\b", RegexOptions.IgnoreCase)] private static partial Regex Quality();
    [GeneratedRegex(@"(?:^|[ ._-])(?:S(?<s>\d{1,3})E(?<e>\d{1,4})(?:-E?(?<last>\d{1,4})|(?:E(?<more>\d{1,4}))*)|(?<s>\d{1,3})x(?<e>\d{1,4}))(?!\d)", RegexOptions.IgnoreCase)] private static partial Regex Episode();
    [GeneratedRegex(@"(?:^|[ ._(])((?:18|19|20)\d{2})\)?[ ._-]*$")] private static partial Regex Year();
    [GeneratedRegex(@"(?:Director'?s[ ._-]+Cut|Extended(?:[ ._-]+Edition)?|Theatrical(?:[ ._-]+Cut)?)", RegexOptions.IgnoreCase)] private static partial Regex Cut();
}

