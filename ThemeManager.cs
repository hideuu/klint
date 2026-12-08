using System.Windows;
using Microsoft.Win32;

namespace PCAssistant;

internal static class ThemeManager
{
    const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    static readonly Uri LightUri = new("Themes/Light.xaml", UriKind.Relative);
    static readonly Uri DarkUri = new("Themes/Dark.xaml", UriKind.Relative);
    static ResourceDictionary? currentPalette;

    internal static bool IsLight { get; private set; } = true;
    internal static event Action? ThemeChanged;

    internal static void Initialize()
    {
        Apply(ReadWindowsUsesLightTheme());
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    internal static void Shutdown()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
        {
            Application.Current?.Dispatcher.InvokeAsync(() => Apply(ReadWindowsUsesLightTheme()));
        }
    }

    static bool ReadWindowsUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            if (key?.GetValue("AppsUseLightTheme") is int value)
                return value != 0;
        }
        catch
        {
            // Default to light theme if registry access is unavailable.
        }
        return true;
    }

    internal static void Apply(bool light)
    {
        IsLight = light;
        var app = Application.Current;
        if (app == null) return;

        var merged = app.Resources.MergedDictionaries;
        var next = new ResourceDictionary { Source = light ? LightUri : DarkUri };
        if (currentPalette != null)
            merged.Remove(currentPalette);
        merged.Insert(0, next);
        currentPalette = next;
        ThemeChanged?.Invoke();
    }
}
