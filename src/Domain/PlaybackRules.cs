namespace Muqi.Domain;

public sealed class SegmentPrompt
{
    public const long TimeoutMs = 8000;
    private string? segment;
    private long enteredAt;

    public bool Observe(string? id, long now, bool enabled)
    {
        if (segment != id)
        {
            segment = id;
            enteredAt = now;
        }
        return enabled && segment != null && now - enteredAt < TimeoutMs;
    }
}

public sealed class WatchTracker
{
    private long? previous;
    private long previousClock;
    private long played;
    private long lastTen;
    public bool Completed { get; private set; }

    public void Interrupt() => previous = null;

    public void Sample(long position, long duration, long monotonicMs, double speed)
    {
        if (previous is long start)
        {
            long wall = monotonicMs - previousClock;
            long media = position - start;
            if (wall is > 0 and <= 1500 && media > 0 && media <= wall * speed + 200)
            {
                played += media;
                if (duration > 0) lastTen += Math.Max(0, position - Math.Max(start, duration - 10_000));
                double threshold = duration * .95;
                if (duration >= 120_000 && played >= 60_000 && start < threshold && position >= threshold)
                    Completed = true;
            }
        }
        previous = position;
        previousClock = monotonicMs;
    }

    public bool FinishNaturally() => Completed |= lastTen >= 2_000;
}

public readonly record struct ByteRange(long Start, long End)
{
    public long Length => End - Start + 1;

    public static bool TryParse(string value, long length, out ByteRange range)
    {
        range = default;
        if (length <= 0 || !value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = value[6..].Trim().Split('-');
        if (parts.Length != 2) return false;
        if (parts[0].Length == 0)
        {
            if (!Number(parts[1], out long suffix) || suffix == 0) return false;
            range = new(Math.Max(0, length - suffix), length - 1);
            return true;
        }
        if (!Number(parts[0], out long start) || start >= length) return false;
        long end = length - 1;
        if (parts[1].Length > 0 && (!Number(parts[1], out end) || end < start)) return false;
        range = new(start, Math.Min(end, length - 1));
        return true;
    }

    private static bool Number(string value, out long number) =>
        long.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out number);
}

