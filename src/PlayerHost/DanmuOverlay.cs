using System.Globalization;
using System.Text;
using Muqi.Domain;

namespace Muqi.PlayerHost;

internal sealed class DanmuOverlay
{
    private const int DurationMs = 6000;
    private readonly List<Entry> entries = [];
    public int Count => entries.Count;
    private sealed record Entry(long Start, int Mode, int Y, int Width, string Style, string Text);

    public DanmuOverlay(IEnumerable<DanmuComment> comments)
    {
        long[] lanes = new long[18];
        foreach (var item in comments.OrderBy(c => c.StartMs))
        {
            // Keep fixed comments apart from scrolling comments and leave the subtitle area free.
            var (first, count) = item.Mode switch { 5 => (0, 3), 4 => (15, 3), _ => (3, 12) };
            int lane = Array.FindIndex(lanes, first, count, until => until <= item.StartMs);
            if (lane < 0) continue;
            lanes[lane] = item.StartMs + DurationMs;
            int rgb = item.Color;
            int bgr = ((rgb & 255) << 16) | (rgb & 0xff00) | (rgb >> 16);
            string style = $"\\an{(item.Mode is 4 or 5 ? 8 : 7)}\\q2\\fs25\\bord1.5\\shad0\\1c&H{bgr:X6}&\\3c&H000000&";
            var text = new StringBuilder();
            foreach (char ch in item.Text)
            {
                // A zero-width space after a literal backslash prevents ASS escapes such as \N.
                switch (ch)
                {
                    case '\\': text.Append("\\\u200b"); break;
                    case '{': text.Append("\\{"); break;
                    default: text.Append(char.IsControl(ch) ? ' ' : ch); break;
                }
            }
            entries.Add(new(item.StartMs, item.Mode, 12 + lane * 32, item.Text.Length * 27, style, text.ToString()));
        }
    }

    public string Frame(long timeMs, int width)
    {
        // Locate the active six-second window even after a backward seek.
        int lo = 0, hi = entries.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (entries[mid].Start <= timeMs - DurationMs) lo = mid + 1;
            else hi = mid;
        }
        var frame = new StringBuilder();
        for (int i = lo; i < entries.Count && entries[i].Start <= timeMs; i++)
        {
            var item = entries[i];
            double progress = (timeMs - item.Start) / (double)DurationMs;
            bool fixedText = item.Mode is 4 or 5;
            int x = fixedText ? width / 2 : (int)Math.Round(width - (width + item.Width) * progress);
            if (item.Mode == 6) x = width - x - item.Width;
            if (frame.Length > 0) frame.Append('\n');
            frame.Append(CultureInfo.InvariantCulture, $"{{{item.Style}\\pos({x},{item.Y})}}{item.Text}");
        }
        return frame.ToString();
    }
}
