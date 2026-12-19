using System.Text.Json.Serialization;
using Muqi.Domain;

namespace Muqi.Application;

public sealed record SourceRequest(MediaSource Source, string Operation, Asset? Asset = null, string? Destination = null,
    string[]? IncludedDirectories = null);
public sealed record DirectoryBatch(string Directory, MediaEntry[] Entries, bool Complete, string? Error = null,
    string? IgnoreReason = null);
public sealed record ScanExclusion(string Path, bool Directory, string Reason, string Parent);
public sealed record MediaLease(string Address, long Length, bool Seekable, string Version, SubtitleFile[]? SubtitleFiles = null);
public sealed record SubtitleFile(string Address, string Name, SubtitleMatch Match);
public sealed record ProbeResult(bool Readable, bool? Seekable, string? Sample);
[JsonConverter(typeof(JsonStringEnumConverter<ThemePreference>))]
public enum ThemePreference { Dark, Light, System }
public enum EpisodeDirection { Previous, Next }
public sealed record PlayerRequest(string Session, MediaLease Lease, string Title, long Start,
    Segment[] Segments, bool AutoIntro, bool AutoCredits, string? NativeLibrary, bool ShowSkipButton = true, int Volume = 75,
    ThemePreference Theme = ThemePreference.Dark, bool CanPlayPrevious = false, bool CanPlayNext = false,
    int DesktopProcessId = 0, DanmuPlayback? Danmu = null, bool KeepWindowOnEnd = false);
public sealed record DanmuPlayback(string Title, DanmuMatch? Match, string? ServerAddress);
public sealed record ThumbnailRequest(MediaLease Lease, string? NativeLibrary);
public sealed record PlayerUpdate(string Session, long Seq, string State, long Position, long Duration,
    bool Played, bool Watched, bool Save, Segment? Segment = null, string? Detail = null, bool? ShowSkipButton = null,
    int? Volume = null, EpisodeDirection? EpisodeChange = null);
public sealed record HostHello(int Version, string Role, string Nonce);
public sealed record Frame(string Type, System.Text.Json.JsonElement Data);
public sealed record MetadataCandidate(int Id, string Title, string Original, int? Year, string? Overview,
    MediaDetails? Details = null);

