using System.Windows;
using Keytile.App.Models;
using Microsoft.Win32;

namespace Keytile.App.Services;

/// <summary>
/// Manages real-time Light / Dark / Windows-System theme switching across all open WPF windows.
/// Reads HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme.
/// </summary>
public static class ThemeManager
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private static readonly Uri LightUri = new("Themes/LightColors.xaml", UriKind.Relative);
    private static readonly Uri DarkUri = new("Themes/DarkColors.xaml", UriKind.Relative);

    public static bool IsDarkActive { get; private set; }
    public static event Action<bool>? ThemeChanged;

    public static bool IsWindowsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            if (key?.GetValue(AppsUseLightThemeValue) is int val)
                return val == 0;
        }
        catch
        {
            // Default to light if registry cannot be read.
        }
        return false;
    }

    public static bool ResolveIsDark(ThemePreference preference) => preference switch
    {
        ThemePreference.Dark => true,
        ThemePreference.Light => false,
        _ => IsWindowsSystemDark()
    };

    public static void Apply(ThemePreference preference)
    {
        bool dark = ResolveIsDark(preference);
        IsDarkActive = dark;

        var app = Application.Current;
        if (app is null)
            return;

        var merged = app.Resources.MergedDictionaries;
        var targetUri = dark ? DarkUri : LightUri;

        // Replace existing palette dictionary in-place so DynamicResource bindings update instantaneously
        int paletteIndex = -1;
        for (int i = 0; i < merged.Count; i++)
        {
            string? src = merged[i].Source?.OriginalString;
            if (src is not null &&
                (src.EndsWith("LightColors.xaml", StringComparison.OrdinalIgnoreCase) ||
                 src.EndsWith("DarkColors.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                paletteIndex = i;
                break;
            }
        }

        var nextDict = new ResourceDictionary { Source = targetUri };
        if (paletteIndex >= 0)
            merged[paletteIndex] = nextDict;
        else
            merged.Insert(0, nextDict);

        ThemeChanged?.Invoke(dark);
    }
}
