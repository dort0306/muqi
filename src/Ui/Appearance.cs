using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Muqi.Application;

namespace Muqi.Ui;

/// <summary>
/// Resolves the shared design tokens once and publishes them as dynamic resources, so the library
/// window, the dialogs and the isolated player host all follow the same palette and theme switch.
/// </summary>
internal sealed class Appearance : IDisposable
{
    // Background layers go from furthest (window) to nearest (hovered control) so surfaces can stack.
    private static readonly (string Key, uint Dark, uint Light)[] Palette =
    [
        ("Background", 0xFF0A0B10, 0xFFF7F4EE), ("Sidebar", 0xFF0D0E14, 0xFFF1EDE5),
        ("Panel", 0xFF14161E, 0xFFFFFDF9), ("Surface", 0xFF1A1D27, 0xFFF2EDE4),
        ("Elevated", 0xFF222633, 0xFFE9E2D6), ("Line", 0xFF282C39, 0xFFDBD3C6),
        ("LineSoft", 0xFF1D202B, 0xFFEAE4D9),
        ("Ink", 0xFFF5F3EF, 0xFF1E1F26), ("Muted", 0xFFA5A9B7, 0xFF5B5D67),
        ("Faint", 0xFF757A89, 0xFF8B8D96),
        ("Accent", 0xFFFFB869, 0xFFAC531E), ("AccentSoft", 0x2EFFB869, 0x22AC531E),
        ("AccentInk", 0xFF241708, 0xFFFFFFFF),
        ("Hover", 0xFF20242F, 0xFFEDE6DA), ("Selection", 0xFF2C251A, 0xFFF6E4D0),
        ("SelectionEdge", 0xFFC08A54, 0xFFB1734A), ("Track", 0xFF343849, 0xFFCEC5B6),
        ("TitleBar", 0xFF0D0E14, 0xFFFFFBF5),
        ("CloseHover", 0xFFB33B44, 0xFFA42E40), ("CloseInk", 0xFFFFFFFF, 0xFFFFFFFF),
        ("HeroNear", 0xFF14161E, 0xFFFFFDF9), ("HeroBody", 0xEA14161E, 0xF2FFFDF9),
        ("HeroMiddle", 0xC414161E, 0xDEFFFDF9), ("HeroFar", 0x0014161E, 0x00FFFDF9),
        ("PlaceholderStart", 0xFF3A3346, 0xFFE7DFD1), ("PlaceholderEnd", 0xFF15171F, 0xFFF6F2EA),
        ("Success", 0xFF57D2A6, 0xFF1B8262), ("Warning", 0xFFF0BE6A, 0xFF8F6412),
        ("Danger", 0xFFE4737B, 0xFFAC3641),
        ("Scrim", 0xF007080C, 0xF0F7F4EE), ("Shadow", 0x7F000000, 0x33000000)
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
            // Gradients address the same token as a Color, so every key publishes both forms.
            resources[key + "Color"] = color;
        }
    }

    private static Color Decode(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static Color ContrastColor(string key) => key switch
    {
        "Ink" or "Muted" or "Line" or "LineSoft" or "Track" or "SelectionEdge" or "Faint" => SystemColors.WindowTextColor,
        "Accent" or "CloseHover" or "Hover" or "Selection" or "Elevated" or "PlaceholderStart" => SystemColors.HighlightColor,
        "AccentInk" or "CloseInk" or "Success" or "Warning" or "Danger" => SystemColors.HighlightTextColor,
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
