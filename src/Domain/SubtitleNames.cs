namespace Muqi.Domain;

public sealed record SubtitleMatch(string? Language, bool Forced, bool HearingImpaired);

public static class SubtitleNames
{
    public const int MaxTracks = 20;
    public const long MaxBytes = 20L * 1024 * 1024;
    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "zh", ["chi"] = "zh", ["zho"] = "zh", ["chs"] = "zh-Hans", ["cht"] = "zh-Hant",
        ["zh-cn"] = "zh-Hans", ["zh-hans"] = "zh-Hans", ["zh-sg"] = "zh-Hans",
        ["zh-tw"] = "zh-Hant", ["zh-hk"] = "zh-Hant", ["zh-hant"] = "zh-Hant",
        ["sc"] = "zh-Hans", ["tc"] = "zh-Hant", ["简体"] = "zh-Hans", ["繁体"] = "zh-Hant",
        ["en"] = "en", ["eng"] = "en", ["en-us"] = "en-US", ["en-gb"] = "en-GB",
        ["ja"] = "ja", ["jpn"] = "ja", ["jp"] = "ja", ["ko"] = "ko", ["kor"] = "ko",
        ["fr"] = "fr", ["fre"] = "fr", ["fra"] = "fr", ["de"] = "de", ["deu"] = "de", ["ger"] = "de",
        ["es"] = "es", ["spa"] = "es", ["pt"] = "pt", ["por"] = "pt", ["pt-br"] = "pt-BR",
        ["ru"] = "ru", ["rus"] = "ru"
    };

    public static SubtitleMatch? Match(string videoName, string subtitleName)
    {
        if (Path.GetExtension(subtitleName).ToLowerInvariant() is not (".srt" or ".ass" or ".ssa" or ".vtt" or ".sup"))
            return null;
        var video = Path.GetFileNameWithoutExtension(videoName);
        var subtitle = Path.GetFileNameWithoutExtension(subtitleName);
        if (subtitle.Equals(video, StringComparison.OrdinalIgnoreCase)) return new(null, false, false);
        if (!subtitle.StartsWith(video + ".", StringComparison.OrdinalIgnoreCase)) return null;
        var suffix = subtitle[(video.Length + 1)..].Replace('_', '-').ToLowerInvariant();
        bool forced = false, hearingImpaired = false;
        while (suffix.Length > 0)
        {
            int delimiter = suffix.LastIndexOfAny(['.', '-']);
            string token = suffix[(delimiter + 1)..];
            if (token == "forced" && !forced) forced = true;
            else if (token is ("sdh" or "hi" or "cc") && !hearingImpaired) hearingImpaired = true;
            else break;
            suffix = delimiter < 0 ? "" : suffix[..delimiter];
        }
        if (Languages.TryGetValue(suffix, out var language)) return new(language, forced, hearingImpaired);
        return suffix.Length == 0 && (forced || hearingImpaired) ? new(null, forced, hearingImpaired) : null;
    }

    public static string? DisplayLanguage(string? language) =>
        (language != null && Languages.TryGetValue(language, out var canonical) ? canonical : language) switch
        {
            "zh" => "中文", "zh-Hans" => "简体中文", "zh-Hant" => "繁体中文",
            "en" or "en-US" or "en-GB" => "英语", "ja" => "日语", "ko" => "韩语",
            "fr" => "法语", "de" => "德语", "es" => "西班牙语", "pt" or "pt-BR" => "葡萄牙语",
            "ru" => "俄语", "und" or "" => null, _ => language
        };
}
