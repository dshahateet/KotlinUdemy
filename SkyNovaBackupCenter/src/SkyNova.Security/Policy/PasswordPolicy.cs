namespace SkyNova.Security.Policy;

/// <summary>Result of <see cref="PasswordPolicy.Validate"/>.</summary>
public sealed record PasswordPolicyResult(bool IsValid, IReadOnlyList<string> Problems);

/// <summary>Rules for user-chosen passphrases (recovery kits, exported packages).</summary>
public static class PasswordPolicy
{
    /// <summary>Minimum passphrase length (characters).</summary>
    public const int MinimumPassphraseLength = 12;

    /// <summary>Checks the passphrase: minimum length, not whitespace-only, at least 5 distinct characters.</summary>
    public static PasswordPolicyResult Validate(string? passphrase, int minimumLength = MinimumPassphraseLength)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(passphrase))
        {
            problems.Add("A passphrase is required.");
            return new(false, problems);
        }
        if (passphrase.Length < minimumLength) problems.Add($"The passphrase must be at least {minimumLength} characters long.");
        if (passphrase.Distinct().Count() < 5) problems.Add("The passphrase is too repetitive.");
        return new(problems.Count == 0, problems);
    }

    /// <summary>Throws <see cref="ArgumentException"/> listing the problems when the passphrase is not acceptable.</summary>
    public static void EnsureValid(string? passphrase, string paramName = "passphrase")
    {
        var r = Validate(passphrase);
        if (!r.IsValid) throw new ArgumentException(string.Join(" ", r.Problems), paramName);
    }
}
