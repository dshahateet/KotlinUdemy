using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkyNova.Core.Abstractions;
using SkyNova.Security.Internal;

namespace SkyNova.Security.Secrets;

/// <summary>
/// <see cref="ISecretStore"/> persisted in a single JSON file (<c>{dataDir}/secrets.dat</c>). Every value is individually
/// protected with an <see cref="IDataProtector"/> and bound to its reference (a protected value cannot be moved to another
/// reference). The file is rewritten atomically (temp file + replace); access is serialised with a semaphore.
/// Values are never logged or included in exception messages.
/// </summary>
public sealed class FileSecretStore : ISecretStore, IDisposable
{
    /// <summary>File name inside the data directory.</summary>
    public const string FileName = "secrets.dat";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly IDataProtector _protector;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates the store over <c>{dataDir}/secrets.dat</c>.</summary>
    public FileSecretStore(string dataDir, IDataProtector protector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        FilePath = Path.Combine(Path.GetFullPath(dataDir), FileName);
    }

    /// <summary>Full path of the secrets file.</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public async Task SetAsync(string secretRef, string value, CancellationToken ct = default)
    {
        SecretRefs.Validate(secretRef);
        ArgumentNullException.ThrowIfNull(value);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(ct).ConfigureAwait(false);
            doc.Entries[secretRef] = Convert.ToBase64String(Protect(secretRef, value));
            await SaveAsync(doc, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    /// <exception cref="CryptographicException">The stored value cannot be unprotected (other machine/key or tampering).</exception>
    public async Task<string?> GetAsync(string secretRef, CancellationToken ct = default)
    {
        SecretRefs.Validate(secretRef);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(ct).ConfigureAwait(false);
            return doc.Entries.TryGetValue(secretRef, out var b64) ? Unprotect(secretRef, b64) : null;
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string secretRef, CancellationToken ct = default)
    {
        SecretRefs.Validate(secretRef);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(ct).ConfigureAwait(false);
            if (doc.Entries.Remove(secretRef)) await SaveAsync(doc, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListRefsAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(ct).ConfigureAwait(false);
            return doc.Entries.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    // The reference is protected together with the value so entries cannot be swapped between references.
    private byte[] Protect(string secretRef, string value)
    {
        var payload = Encoding.UTF8.GetBytes(secretRef + "\0" + value);
        try { return _protector.Protect(payload); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private string Unprotect(string secretRef, string base64)
    {
        byte[] payload;
        try { payload = _protector.Unprotect(Convert.FromBase64String(base64)); }
        catch (FormatException) { throw new CryptographicException($"Secret '{secretRef}' is corrupt."); }
        try
        {
            var text = Encoding.UTF8.GetString(payload);
            var sep = text.IndexOf('\0');
            if (sep < 0 || !string.Equals(text[..sep], secretRef, StringComparison.Ordinal))
                throw new CryptographicException($"Secret '{secretRef}' is bound to a different reference.");
            return text[(sep + 1)..];
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    private async Task<SecretFile> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(FilePath)) return new SecretFile();
        await using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        try
        {
            var doc = await JsonSerializer.DeserializeAsync<SecretFile>(fs, JsonOptions, ct).ConfigureAwait(false) ?? new SecretFile();
            if (doc.Version != 1) throw new InvalidDataException($"Unsupported secrets file version {doc.Version}.");
            doc.Entries ??= new(StringComparer.Ordinal);
            return doc;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Secrets file '{FilePath}' is corrupt.", ex);
        }
    }

    private Task SaveAsync(SecretFile doc, CancellationToken ct)
        => AtomicFile.WriteAllBytesReplaceAsync(FilePath, JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions), ct);

    private sealed class SecretFile
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("entries")] public Dictionary<string, string> Entries { get; set; } = new(StringComparer.Ordinal);
    }
}
