using System.Windows;
using System.Windows.Markup;

namespace SkyNova.App.Infrastructure;

/// <summary>
/// Swaps the string-table ResourceDictionary at runtime (English / Arabic), sets the thread cultures and exposes the
/// flow direction the shell binds at its root. Every user-visible string is a DynamicResource, so most of the UI updates
/// immediately; converter-produced text is refreshed by rebuilding the current view (see <see cref="LanguageChanged"/>).
/// </summary>
public sealed partial class LocalizationService : ObservableObject
{
    public static readonly IReadOnlyList<LanguageOption> Languages = new[]
    {
        new LanguageOption("en", "English", "en-US"),
        new LanguageOption("ar", "العربية", "ar-AE"),
    };

    public static CultureInfo CurrentCulture { get; private set; } = CultureInfo.GetCultureInfo("en-US");
    public static bool IsRtl { get; private set; }

    private ResourceDictionary? _current;

    [ObservableProperty] private string _language = "en";
    [ObservableProperty] private FlowDirection _flowDirection = FlowDirection.LeftToRight;
    [ObservableProperty] private XmlLanguage _xmlLanguage = XmlLanguage.GetLanguage("en-US");

    public bool IsRightToLeft => FlowDirection == FlowDirection.RightToLeft;

    public event EventHandler? LanguageChanged;

    public void Apply(string language)
    {
        var option = Languages.FirstOrDefault(l => l.Code == language) ?? Languages[0];
        var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/Localization/Strings.{option.Code}.xaml", UriKind.Absolute) };
        var merged = Application.Current.Resources.MergedDictionaries;
        if (_current is not null) merged.Remove(_current);
        else
        {
            var existing = merged.FirstOrDefault(d => d.Source?.OriginalString.Contains("/Localization/Strings.", StringComparison.OrdinalIgnoreCase) == true);
            if (existing is not null) merged.Remove(existing);
        }
        merged.Add(dict);
        _current = dict;

        var culture = CultureInfo.GetCultureInfo(option.Culture);
        CurrentCulture = culture;
        IsRtl = option.Code == "ar";
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        Language = option.Code;
        XmlLanguage = XmlLanguage.GetLanguage(option.Culture);
        FlowDirection = IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        OnPropertyChanged(nameof(IsRightToLeft));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }
}

public sealed record LanguageOption(string Code, string NativeName, string Culture)
{
    public override string ToString() => NativeName;
}
