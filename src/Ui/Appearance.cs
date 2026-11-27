using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Muqi.Application;

namespace Muqi.Ui;

internal sealed class Appearance : IDisposable
{
    private static readonly (string Key, uint Dark, uint Light)[] Palette =
    [
        ("Background", 0xFF101118, 0xFFF6F4EF), ("Panel", 0xFF1D202B, 0xFFFFFDF8),
        ("Surface", 0xFF252631, 0xFFEFEAE2), ("Line", 0xFF383B49, 0xFFC9C1B5),
        ("Ink", 0xFFF7F3EF, 0xFF23242C), ("Muted", 0xFFBFC0CC, 0xFF565761),
        ("Accent", 0xFFFFC984, 0xFF8E441E), ("AccentInk", 0xFF21170E, 0xFFFFFFFF),
        ("Hover", 0xFF292C38, 0xFFE9E1D5), ("Selection", 0xFF352C2C, 0xFFF4DFCE),
        ("SelectionEdge", 0xFFA98160, 0xFFAE6A41), ("Track", 0xFF494656, 0xFFC8BCAE),
        ("Sidebar", 0xFF15161F, 0xFFF0ECE4), ("TitleBar", 0xFF191A23, 0xFFFFFCF6),
        ("CloseHover", 0xFFAA3545, 0xFFA42E40), ("CloseInk", 0xFFFFFFFF, 0xFFFFFFFF),
        ("HeroNear", 0xFA151720, 0xFCF9F5EE), ("HeroBody", 0xEF151720, 0xF7F9F5EE),
        ("HeroMiddle", 0xD5151720, 0xE8F9F5EE), ("HeroFar", 0x34151720, 0x38F9F5EE),
        ("PlaceholderStart", 0xFF433841, 0xFFE9DED1), ("PlaceholderEnd", 0xFF1B1D27, 0xFFEEEAE2)
    ];

    private readonly ResourceDictionary resources;
    private readonly Dispatcher dispatcher;
    private ThemePreference preference;
    private (bool Light, bool Contrast)? applied;
    private bool disposed;

    public Appearance(ResourceDictionary resources, Dispatcher dispatcher, ThemePreference preference)
    {
        this.resources = resources;
        this.dispatcher = dispatcher;
        Set(preference);
        SystemEvents.UserPreferenceChanged += SystemPreferenceChanged;
        SystemParameters.StaticPropertyChanged += SystemParametersChanged;
    }

    public void Set(ThemePreference value)
    {
        preference = value;
        Refresh();
    }

    private void Refresh()
    {
        if (disposed) return;
        bool contrast = SystemParameters.HighContrast;
        bool light = preference == ThemePreference.Light || (preference == ThemePreference.System && WindowsUsesLightApps());
        if (!contrast && applied == (light, contrast)) return;
        applied = (light, contrast);
        foreach (var (key, dark, pale) in Palette)
        {
            Color color = contrast ? ContrastColor(key) : Decode(light ? pale : dark);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
            if (key.StartsWith("Hero", StringComparison.Ordinal) || key.StartsWith("Placeholder", StringComparison.Ordinal))
                resources[key + "Color"] = color;
        }
    }

    private static Color Decode(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static Color ContrastColor(string key) => key switch
    {
        "Ink" or "Muted" or "Line" or "Track" or "SelectionEdge" => SystemColors.WindowTextColor,
        "Accent" or "CloseHover" or "Hover" or "Selection" => SystemColors.HighlightColor,
        "AccentInk" or "CloseInk" => SystemColors.HighlightTextColor,
        _ => SystemColors.WindowColor
    };

    private static bool WindowsUsesLightApps()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not 0;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException) { return true; }
    }

    private void SystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => dispatcher.InvokeAsync(Refresh);

    private void SystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) dispatcher.InvokeAsync(Refresh);
    }

    public void Dispose()
    {
        disposed = true;
        SystemEvents.UserPreferenceChanged -= SystemPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= SystemParametersChanged;
    }
}
