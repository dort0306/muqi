using System.Globalization;
using System.Xml;

namespace Muqi.Domain;

public sealed record DanmuComment(long StartMs, int Mode, int Color, string Text);

public sealed record DanmuMatch(string Title, int? Year, int? Season, int? Episode)
{
    public static DanmuMatch? For(Asset asset)
    {
        var media = asset.Parsed;
        string title = asset.Title.Trim();
        if (title.Length == 0 || media.Episodes.Length > 1 || media.IdConflict) return null;
        int? year = asset.Details?.Year ?? media.Year;
        if (media.Episodes is [int episode])
        {
            if (media.Season is int season && (!media.NeedsReview || media.CoordinatesConfirmed))
                return new(title, year, season, episode);
            if (media.Season == null && episode > 0)
                return new(title, year, null, episode);
        }
        if (media.Kind == LibraryKind.Tv && media.Season == null && media.AbsoluteEpisode is int absolute && absolute > 0)
            return new(title, year, null, absolute);
        return media.Kind == LibraryKind.Movie && !media.NeedsReview ? new(title, year, null, null) : null;
    }
}

public static class DanmuXml
{
    public const int MaxBytes = 8 * 1024 * 1024;
    public static List<DanmuComment> Read(Stream stream, CancellationToken cancellation)
    {
        using var xml = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes
        });
        if (xml.MoveToContent() != XmlNodeType.Element || xml.Name != "i")
            throw new InvalidDataException("需要 Bilibili 格式的 XML 弹幕。");
        List<DanmuComment> comments = [];
        xml.Read();
        while (!xml.EOF)
        {
            cancellation.ThrowIfCancellationRequested();
            if (xml.NodeType != XmlNodeType.Element || xml.Depth != 1 || xml.Name != "d")
            {
                xml.Read();
                continue;
            }
            var fields = xml.GetAttribute("p")?.Split(',', 5);
            string text = xml.ReadElementContentAsString().Trim();
            if (fields is not { Length: >= 4 } || text.Length is 0 or > 300 ||
                !decimal.TryParse(fields[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
                seconds > (long.MaxValue - 10_000) / 1000 ||
                !int.TryParse(fields[1], out var mode) || mode is < 1 or > 6 ||
                !int.TryParse(fields[3], out var color) || color is < 0 or > 0xffffff) continue;
            if (comments.Count == 100_000) throw new InvalidDataException("弹幕超过 10 万条。");
            comments.Add(new((long)decimal.Round(seconds * 1000), mode, color, text));
        }
        return comments;
    }
}
