using System.IO;
using System.Text.Json;
using Muqi.Application;
using Muqi.Infrastructure;

namespace Muqi.Desktop;

internal sealed record UserSettings(string? NativeLibrary = null, bool AutoIntro = false, bool AutoCredits = false,
    bool AutoNext = true, bool AutoScan = true, int SchemaVersion = 1, bool ShowSkipButton = true, int Volume = 75,
    ThemePreference Theme = ThemePreference.Dark, bool ShowRottenRatings = false, bool AutoDanmu = false)
{
    private static string Location => Path.Combine(LibraryStore.DataDirectory, "settings.json");

    public static UserSettings Read(out bool recovered)
    {
        recovered = false;
        try
        {
            if (!File.Exists(Location)) return new();
            var value = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(Location));
            if (value is { SchemaVersion: 1 }) return value with
            {
                Volume = Math.Clamp(value.Volume, 0, 100),
                Theme = Enum.IsDefined(value.Theme) ? value.Theme : ThemePreference.Dark
            };
            throw new JsonException();
        }
        catch (JsonException)
        {
            recovered = true;
            try { File.Copy(Location, Location + ".invalid-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
            catch (IOException) { }
            return new();
        }
        catch (IOException) { recovered = true; return new(); }
    }

    public void Write()
    {
        string temp = Location + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp, Location, true);
    }
}

