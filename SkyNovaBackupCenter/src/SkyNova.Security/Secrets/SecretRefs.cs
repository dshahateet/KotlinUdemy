namespace SkyNova.Security.Secrets;

/// <summary>Helpers for opaque secret references such as <c>server:{guid}:password</c>.</summary>
public static class SecretRefs
{
    /// <summary>Maximum length of a secret reference.</summary>
    public const int MaxLength = 256;

    /// <summary>Builds a reference "{kind}:{id:D}:{name}".</summary>
    public static string For(string kind, Guid id, string name) => $"{kind}:{id:D}:{name}";

    /// <summary>Throws if <paramref name="secretRef"/> is empty, too long or contains control characters.</summary>
    public static void Validate(string secretRef)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretRef);
        if (secretRef.Length > MaxLength) throw new ArgumentException($"Secret reference exceeds {MaxLength} characters.", nameof(secretRef));
        foreach (var c in secretRef)
            if (char.IsControl(c)) throw new ArgumentException("Secret reference contains control characters.", nameof(secretRef));
    }
}
