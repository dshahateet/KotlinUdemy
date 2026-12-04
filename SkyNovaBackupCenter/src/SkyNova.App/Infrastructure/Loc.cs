using System.Windows;

namespace SkyNova.App.Infrastructure;

/// <summary>Code-side access to the localized string tables (Localization/Strings.*.xaml).</summary>
public static class Loc
{
    /// <summary>Returns the localized string for <paramref name="key"/>, or the key itself when it is missing.</summary>
    public static string T(string key)
    {
        if (Application.Current?.TryFindResource(key) is string s) return s;
        return key;
    }

    /// <summary>Returns the localized string or null when the key does not exist.</summary>
    public static string? TryT(string key) => Application.Current?.TryFindResource(key) as string;

    /// <summary>Formats a localized composite format string with the current UI culture.</summary>
    public static string F(string key, params object?[] args)
    {
        var format = T(key);
        try { return string.Format(LocalizationService.CurrentCulture, format, args); }
        catch (FormatException) { return format; }
    }

    /// <summary>Localized display text of an enum value (key "Enum.{Type}.{Value}"), falling back to a humanized name.</summary>
    public static string Enum(object? value)
    {
        if (value is null) return "";
        var type = value.GetType();
        if (!type.IsEnum) return value.ToString() ?? "";
        var key = $"Enum.{type.Name}.{value}";
        return TryT(key) ?? Humanize(value.ToString() ?? "");
    }

    public static string Humanize(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var sb = new System.Text.StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (i > 0 && char.IsUpper(ch) && !char.IsUpper(name[i - 1])) sb.Append(' ');
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
