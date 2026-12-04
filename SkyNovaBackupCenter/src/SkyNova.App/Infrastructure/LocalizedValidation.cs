using System.ComponentModel.DataAnnotations;

namespace SkyNova.App.Infrastructure;

/// <summary>Required-value validation whose message comes from the localized string table.</summary>
public sealed class LocRequiredAttribute(string messageKey) : ValidationAttribute
{
    public override bool IsValid(object? value) => value switch
    {
        null => false,
        string s => !string.IsNullOrWhiteSpace(s),
        _ => true,
    };

    public override string FormatErrorMessage(string name) => Loc.T(messageKey);
}

/// <summary>Numeric range validation with a localized message ("Validation.Range" takes {0} min and {1} max).</summary>
public sealed class LocRangeAttribute(double minimum, double maximum) : ValidationAttribute
{
    public override bool IsValid(object? value) => value switch
    {
        null => true,
        int i => i >= minimum && i <= maximum,
        long l => l >= minimum && l <= maximum,
        double d => d >= minimum && d <= maximum,
        _ => true,
    };

    public override string FormatErrorMessage(string name) => Loc.F("Validation.Range", minimum, maximum);
}
