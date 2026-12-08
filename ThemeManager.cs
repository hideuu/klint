using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace PCAssistant;

internal enum ThemeMode
{
    Auto,
    Dark,
    Light
}

internal static class ThemeManager
{
    const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const int DwmwaUseImmersiveDarkMode = 20;
    static readonly Uri LightUri = new("Themes/Light.xaml", UriKind.Relative);
    static readonly Uri DarkUri = new("Themes/Dark.xaml", UriKind.Relative);
    static readonly string PrefPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PCAssistant", "theme.txt");

    static ResourceDictionary? currentPalette;

    internal static ThemeMode Mode { get; private set; } = ThemeMode.Auto;
    internal static bool IsLight { get; private set; } = true;
    internal static event Action? ThemeChanged;

    internal static string DisplayLabel => Mode switch
    {
        ThemeMode.Dark => "Dark mode · click to switch",
        ThemeMode.Light => "Light mode · click to switch",
        _ => "Dark / Light follows Windows"
    };

    internal static void Initialize()
    {
        Mode = ReadSavedMode();
        ApplyCurrent();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    internal static void Shutdown()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    internal static void CycleMode()
    {
        SetMode(Mode switch
        {
            ThemeMode.Auto => ThemeMode.Dark,
            ThemeMode.Dark => ThemeMode.Light,
            _ => ThemeMode.Auto
        });
    }

    internal static void SetMode(ThemeMode mode)
    {
        Mode = mode;
        SaveMode(mode);
        ApplyCurrent();
    }

    internal static void ApplyTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int useDark = IsLight ? 0 : 1;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows versions that do not support immersive dark mode.
        }
    }

    static void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (Mode == ThemeMode.Auto &&
            e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
        {
            Application.Current?.Dispatcher.InvokeAsync(ApplyCurrent);
        }
    }

    static void ApplyCurrent()
    {
        bool light = Mode switch
        {
            ThemeMode.Light => true,
            ThemeMode.Dark => false,
            _ => ReadWindowsUsesLightTheme()
        };
        Apply(light);
    }

    static ThemeMode ReadSavedMode()
    {
        try
        {
            if (File.Exists(PrefPath) && Enum.TryParse<ThemeMode>(File.ReadAllText(PrefPath).Trim(), true, out var parsed))
                return parsed;
        }
        catch
        {
            // Ignore unreadable preference file.
        }
        return ThemeMode.Auto;
    }

    static void SaveMode(ThemeMode mode)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PrefPath)!);
            File.WriteAllText(PrefPath, mode.ToString());
        }
        catch
        {
            // Ignore preference write failures.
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

    static void Apply(bool light)
    {
        IsLight = light;
        var app = Application.Current;
        if (app == null) return;

        var merged = app.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            var src = merged[i].Source?.OriginalString;
            if (src != null && (src.EndsWith("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase) ||
                                src.EndsWith("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase)))
            {
                merged.RemoveAt(i);
            }
        }

        var next = new ResourceDictionary { Source = light ? LightUri : DarkUri };
        merged.Insert(0, next);
        currentPalette = next;

        foreach (Window window in app.Windows)
            ApplyTitleBar(window);

        ThemeChanged?.Invoke();
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
