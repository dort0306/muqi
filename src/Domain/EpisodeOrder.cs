namespace Muqi.Domain;

public static class EpisodeOrder
{
    public static bool IsRegularEpisode(Asset asset) => asset.Parsed.Kind == LibraryKind.Tv &&
        asset.Parsed.Season is > 0 && asset.Parsed.Episodes.Length > 0;

    public static (Asset? Previous, Asset? Next) Adjacent(Asset current, IEnumerable<Asset> series)
    {
        if (!IsRegularEpisode(current)) return (null, null);

        int season = current.Parsed.Season!.Value;
        int first = current.Parsed.Episodes.Min();
        int last = current.Parsed.Episodes.Max();
        var episodes = series.Where(asset => asset.Id != current.Id && IsRegularEpisode(asset))
            .Select(asset => (Asset: asset, Season: asset.Parsed.Season!.Value,
                First: asset.Parsed.Episodes.Min(), Last: asset.Parsed.Episodes.Max()))
            .ToArray();

        var previous = episodes.Where(e => e.Season == season && e.Last == first - 1);
        if (first == 1)
        {
            var previousSeason = episodes.Where(e => e.Season == season - 1);
            int lastOfSeason = previousSeason.Select(e => e.Last).DefaultIfEmpty().Max();
            previous = previousSeason.Where(e => e.Last == lastOfSeason);
        }

        var next = episodes.Where(e => e.Season == season && e.First == last + 1);
        if (!episodes.Any(e => e.Season == season && e.Last > last))
            next = episodes.Where(e => e.Season == season + 1 && e.First == 1);

        return (previous.Select(e => e.Asset).FirstOrDefault(CanPlay), next.Select(e => e.Asset).FirstOrDefault(CanPlay));
    }

    private static bool CanPlay(Asset asset) => !asset.Missing && !asset.Placeholder;
}
