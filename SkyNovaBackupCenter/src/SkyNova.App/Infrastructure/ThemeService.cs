using System.Windows;
using Microsoft.Win32;

namespace SkyNova.App.Infrastructure;

/// <summary>Light / Dark / System palette switching. "System" follows the Windows app theme and reacts to changes live.</summary>
public sealed partial class ThemeService : ObservableObject, IDisposable
{
    public static readonly IReadOnlyList<string> Themes = new[] { "System", "Light", "Dark" };

    /// <summary>Raised after the palette has been swapped (charts re-render themselves on this event).</summary>
    public static event EventHandler? ThemeChanged;

    private ResourceDictionary? _current;
    private bool _subscribed;

    [ObservableProperty] private string _themeSetting = "System";
    [ObservableProperty] private bool _isDark;

    public void Apply(string setting)
    {
        if (!Themes.Contains(setting)) setting = "System";
        ThemeSetting = setting;
        var dark = setting switch { "Dark" => true, "Light" => false, _ => !SystemUsesLightTheme() };
        var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/Palette.{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute) };
        var merged = Application.Current.Resources.MergedDictionaries;
        if (_current is not null) merged.Remove(_current);
        else
        {
            var existing = merged.FirstOrDefault(d => d.Source?.OriginalString.Contains("/Themes/Palette.", StringComparison.OrdinalIgnoreCase) == true);
            if (existing is not null) merged.Remove(existing);
        }
        merged.Insert(0, dict);
        _current = dict;
        IsDark = dark;

        if (!_subscribed)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _subscribed = true;
        }
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Toggle() => Apply(IsDark ? "Light" : "Dark");

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (ThemeSetting != "System") return;
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)) return;
        var app = Application.Current;
        app?.Dispatcher.BeginInvoke(() =>
        {
            var dark = !SystemUsesLightTheme();
            if (dark != IsDark) Apply("System");
        });
    }

    /// <summary>HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme (1 = light, 0 = dark).</summary>
    public static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int v || v != 0;
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (_subscribed) SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _subscribed = false;
    }
}
