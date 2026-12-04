using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SkyNova.Core.Abstractions;
using SkyNova.Security.Internal;
using SkyNova.Security.Policy;

namespace SkyNova.Security.Keys;

/// <summary>Public metadata of an archive-encryption key (never the key material).</summary>
public sealed record ArchiveKeyInfo(string Id, string Name, DateTimeOffset CreatedUtc, string Fingerprint);

/// <summary>Outcome of <see cref="KeyVault.ImportRecoveryKitAsync"/>.</summary>
public sealed record RecoveryKitImportResult(IReadOnlyList<ArchiveKeyInfo> Imported, IReadOnlyList<ArchiveKeyInfo> AlreadyPresent);

/// <summary>Thrown when a recovery kit passphrase is wrong or the kit was modified.</summary>
public sealed class InvalidRecoveryPassphraseException(string message) : CryptographicException(message);

/// <summary>
/// Manages archive-encryption data keys (32 random bytes each, id "k-" + 12 hex, fingerprint = first 16 hex chars of
/// SHA-256(key)). Keys are persisted through <see cref="ISecretStore"/> (protected at rest) under
/// <c>archive-key:{id}</c>. Recovery kits export the keys wrapped with AES-256-GCM under a KEK derived from a user
/// passphrase with PBKDF2-HMAC-SHA256 (600,000 iterations, 16-byte random salt); plaintext keys never leave the vault.
/// </summary>
public sealed class KeyVault
{
    /// <summary>Secret-store reference prefix of key records.</summary>
    public const string SecretRefPrefix = "archive-key:";
    /// <summary>PBKDF2 iterations used for new recovery kits.</summary>
    public const int Pbkdf2Iterations = 600_000;
    /// <summary>Recovery kit format identifier.</summary>
    public const string RecoveryKitFormat = "skynova-recovery-kit";

    private const int KeySize = 32, SaltSize = 16, NonceSize = 12, TagSize = 16;
    private const int MinImportIterations = 100_000, MaxImportIterations = 10_000_000;
    private static readonly byte[] VerifierPlaintext = Encoding.ASCII.GetBytes("SKYNOVA-RECOVERY-KIT-OK");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly ISecretStore _store;
    private readonly IClock _clock;

    /// <summary>Creates the vault over a secret store.</summary>
    public KeyVault(ISecretStore store, IClock? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? new SystemClock();
    }

    /// <summary>Computes the key fingerprint: first 16 lower-case hex chars of SHA-256(key).</summary>
    public static string Fingerprint(ReadOnlySpan<byte> key) => Convert.ToHexStringLower(SHA256.HashData(key))[..16];

    /// <summary>Generates and stores a new random key.</summary>
    public async Task<ArchiveKeyInfo> CreateKeyAsync(string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var key = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            var id = "k-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
            var record = new KeyRecord(id, name.Trim(), _clock.UtcNow, Convert.ToBase64String(key), Fingerprint(key));
            await SaveAsync(record, ct).ConfigureAwait(false);
            return record.ToInfo();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>Lists all keys (metadata only), oldest first.</summary>
    public async Task<IReadOnlyList<ArchiveKeyInfo>> ListKeysAsync(CancellationToken ct = default)
    {
        var list = new List<ArchiveKeyInfo>();
        foreach (var r in await _store.ListRefsAsync(ct).ConfigureAwait(false))
        {
            if (!r.StartsWith(SecretRefPrefix, StringComparison.Ordinal)) continue;
            var rec = await LoadAsync(r[SecretRefPrefix.Length..], ct).ConfigureAwait(false);
            if (rec is not null) list.Add(rec.ToInfo());
        }
        return list.OrderBy(k => k.CreatedUtc).ThenBy(k => k.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Returns the key's metadata, or null.</summary>
    public async Task<ArchiveKeyInfo?> GetKeyInfoAsync(string keyId, CancellationToken ct = default)
        => (await LoadAsync(keyId, ct).ConfigureAwait(false))?.ToInfo();

    /// <summary>
    /// Returns a copy of the key material (caller should zero it after use), or null when the key does not exist.
    /// </summary>
    /// <exception cref="CryptographicException">Stored key does not match its fingerprint.</exception>
    public async Task<byte[]?> GetKeyMaterialAsync(string keyId, CancellationToken ct = default)
    {
        var rec = await LoadAsync(keyId, ct).ConfigureAwait(false);
        if (rec is null) return null;
        var key = Convert.FromBase64String(rec.Key);
        if (key.Length != KeySize || Fingerprint(key) != rec.Fingerprint)
            throw new CryptographicException($"Key '{keyId}' is corrupt (fingerprint mismatch).");
        return key;
    }

    /// <summary>Deletes a key. Archives encrypted with it become unreadable unless a recovery kit exists.</summary>
    public Task DeleteKeyAsync(string keyId, CancellationToken ct = default)
    {
        ValidateId(keyId);
        return _store.DeleteAsync(SecretRefPrefix + keyId, ct);
    }

    /// <summary>
    /// Writes a recovery kit (JSON) containing the selected keys (all when <paramref name="keyIds"/> is null) wrapped
    /// under a passphrase-derived KEK. The file is created atomically and never overwrites an existing file.
    /// </summary>
    public async Task ExportRecoveryKitAsync(string path, string passphrase, IEnumerable<string>? keyIds = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        PasswordPolicy.EnsureValid(passphrase, nameof(passphrase));

        var ids = keyIds?.ToList() ?? (await ListKeysAsync(ct).ConfigureAwait(false)).Select(k => k.Id).ToList();
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var kek = DeriveKek(passphrase, salt, Pbkdf2Iterations);
        try
        {
            using var aes = new AesGcm(kek, TagSize);
            var kit = new RecoveryKit
            {
                Format = RecoveryKitFormat,
                Version = 1,
                CreatedUtc = _clock.UtcNow,
                Kdf = new KdfParams { Algorithm = "PBKDF2-HMAC-SHA256", Iterations = Pbkdf2Iterations, Salt = Convert.ToBase64String(salt) },
                Cipher = "AES-256-GCM",
                Verifier = Wrap(aes, VerifierPlaintext, VerifierAad()),
            };
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                var rec = await LoadAsync(id, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException($"Key '{id}' does not exist.");
                var key = Convert.FromBase64String(rec.Key);
                try
                {
                    var w = Wrap(aes, key, KeyAad(rec.Id, rec.Fingerprint));
                    kit.Keys.Add(new KitKey { Id = rec.Id, Name = rec.Name, CreatedUtc = rec.CreatedUtc, Fingerprint = rec.Fingerprint, Nonce = w.Nonce, Ciphertext = w.Ciphertext, Tag = w.Tag });
                }
                finally { CryptographicOperations.ZeroMemory(key); }
            }

            var part = AtomicFile.BeginPart(path);
            try
            {
                await File.WriteAllBytesAsync(part, JsonSerializer.SerializeToUtf8Bytes(kit, Json), ct).ConfigureAwait(false);
                AtomicFile.Commit(part, path);
            }
            catch
            {
                AtomicFile.TryDelete(part);
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }

    /// <summary>
    /// Imports keys from a recovery kit. All keys are authenticated before any is stored. Keys already present with the
    /// same material are reported in <see cref="RecoveryKitImportResult.AlreadyPresent"/>.
    /// </summary>
    /// <exception cref="InvalidRecoveryPassphraseException">Wrong passphrase or tampered kit.</exception>
    /// <exception cref="InvalidDataException">The file is not a valid recovery kit.</exception>
    /// <exception cref="InvalidOperationException">A key id in the kit exists in the vault with different material.</exception>
    public async Task<RecoveryKitImportResult> ImportRecoveryKitAsync(string path, string passphrase, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrEmpty(passphrase);
        RecoveryKit kit;
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            kit = await JsonSerializer.DeserializeAsync<RecoveryKit>(fs, Json, ct).ConfigureAwait(false)
                  ?? throw new InvalidDataException("Empty recovery kit.");
        }
        catch (JsonException ex) { throw new InvalidDataException("The file is not a valid SkyNova recovery kit.", ex); }

        if (kit.Format != RecoveryKitFormat || kit.Version != 1 || kit.Kdf is null || kit.Verifier is null || kit.Keys is null)
            throw new InvalidDataException("The file is not a supported SkyNova recovery kit.");
        if (kit.Kdf.Algorithm != "PBKDF2-HMAC-SHA256" || kit.Kdf.Iterations is < MinImportIterations or > MaxImportIterations)
            throw new InvalidDataException("Unsupported key-derivation parameters in recovery kit.");

        var salt = Convert.FromBase64String(kit.Kdf.Salt ?? "");
        if (salt.Length < SaltSize) throw new InvalidDataException("Recovery kit salt is invalid.");
        var kek = DeriveKek(passphrase, salt, kit.Kdf.Iterations);
        var unwrapped = new List<(KitKey Meta, byte[] Key)>();
        try
        {
            using var aes = new AesGcm(kek, TagSize);
            try { CryptographicOperations.ZeroMemory(Unwrap(aes, kit.Verifier, VerifierAad())); }
            catch (CryptographicException) { throw new InvalidRecoveryPassphraseException("The recovery kit passphrase is incorrect (or the kit was modified)."); }

            foreach (var k in kit.Keys)
            {
                ValidateId(k.Id);
                byte[] key;
                try { key = Unwrap(aes, k, KeyAad(k.Id, k.Fingerprint ?? "")); }
                catch (CryptographicException) { throw new InvalidRecoveryPassphraseException($"Key '{k.Id}' in the recovery kit failed authentication."); }
                if (key.Length != KeySize || Fingerprint(key) != k.Fingerprint)
                    throw new InvalidRecoveryPassphraseException($"Key '{k.Id}' in the recovery kit has an invalid fingerprint.");
                unwrapped.Add((k, key));
            }

            // Conflict check before writing anything.
            var imported = new List<ArchiveKeyInfo>();
            var present = new List<ArchiveKeyInfo>();
            var toWrite = new List<KeyRecord>();
            foreach (var (meta, key) in unwrapped)
            {
                var existing = await LoadAsync(meta.Id, ct).ConfigureAwait(false);
                if (existing is not null)
                {
                    if (existing.Fingerprint != meta.Fingerprint)
                        throw new InvalidOperationException($"Key '{meta.Id}' already exists in the vault with different key material.");
                    present.Add(existing.ToInfo());
                    continue;
                }
                var rec = new KeyRecord(meta.Id, meta.Name ?? meta.Id, meta.CreatedUtc, Convert.ToBase64String(key), meta.Fingerprint!);
                toWrite.Add(rec);
                imported.Add(rec.ToInfo());
            }
            foreach (var rec in toWrite) await SaveAsync(rec, ct).ConfigureAwait(false);
            return new RecoveryKitImportResult(imported, present);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            foreach (var (_, key) in unwrapped) CryptographicOperations.ZeroMemory(key);
        }
    }

    // ---------------- internals ----------------

    private static byte[] DeriveKek(string passphrase, byte[] salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, KeySize);

    private static byte[] VerifierAad() => Encoding.UTF8.GetBytes(RecoveryKitFormat + "-v1|verifier");
    private static byte[] KeyAad(string id, string fingerprint) => Encoding.UTF8.GetBytes($"{RecoveryKitFormat}-v1|key|{id}|{fingerprint}");

    private static WrappedBlob Wrap(AesGcm aes, ReadOnlySpan<byte> plaintext, byte[] aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ct = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        aes.Encrypt(nonce, plaintext, ct, tag, aad);
        return new WrappedBlob { Nonce = Convert.ToBase64String(nonce), Ciphertext = Convert.ToBase64String(ct), Tag = Convert.ToBase64String(tag) };
    }

    private static byte[] Unwrap(AesGcm aes, WrappedBlob blob, byte[] aad)
    {
        byte[] nonce, ct, tag;
        try
        {
            nonce = Convert.FromBase64String(blob.Nonce ?? "");
            ct = Convert.FromBase64String(blob.Ciphertext ?? "");
            tag = Convert.FromBase64String(blob.Tag ?? "");
        }
        catch (FormatException) { throw new CryptographicException("Malformed wrapped key."); }
        if (nonce.Length != NonceSize || tag.Length != TagSize) throw new CryptographicException("Malformed wrapped key.");
        var pt = new byte[ct.Length];
        aes.Decrypt(nonce, ct, tag, pt, aad);
        return pt;
    }

    private static void ValidateId(string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        if (keyId.Length > 64 || keyId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("Invalid key id.", nameof(keyId));
    }

    private async Task<KeyRecord?> LoadAsync(string keyId, CancellationToken ct)
    {
        ValidateId(keyId);
        var json = await _store.GetAsync(SecretRefPrefix + keyId, ct).ConfigureAwait(false);
        if (json is null) return null;
        return JsonSerializer.Deserialize<KeyRecord>(json, Json) ?? throw new CryptographicException($"Key record '{keyId}' is corrupt.");
    }

    private Task SaveAsync(KeyRecord record, CancellationToken ct)
        => _store.SetAsync(SecretRefPrefix + record.Id, JsonSerializer.Serialize(record, Json), ct);

    private sealed record KeyRecord(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("createdUtc")] DateTimeOffset CreatedUtc,
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("fingerprint")] string Fingerprint)
    {
        public ArchiveKeyInfo ToInfo() => new(Id, Name, CreatedUtc, Fingerprint);
    }

    private class WrappedBlob
    {
        [JsonPropertyName("nonce")] public string? Nonce { get; set; }
        [JsonPropertyName("ciphertext")] public string? Ciphertext { get; set; }
        [JsonPropertyName("tag")] public string? Tag { get; set; }
    }

    private sealed class KitKey : WrappedBlob
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("createdUtc")] public DateTimeOffset CreatedUtc { get; set; }
        [JsonPropertyName("fingerprint")] public string? Fingerprint { get; set; }
    }

    private sealed class KdfParams
    {
        [JsonPropertyName("algorithm")] public string Algorithm { get; set; } = "";
        [JsonPropertyName("iterations")] public int Iterations { get; set; }
        [JsonPropertyName("salt")] public string? Salt { get; set; }
    }

    private sealed class RecoveryKit
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "";
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("createdUtc")] public DateTimeOffset CreatedUtc { get; set; }
        [JsonPropertyName("kdf")] public KdfParams? Kdf { get; set; }
        [JsonPropertyName("cipher")] public string Cipher { get; set; } = "";
        [JsonPropertyName("verifier")] public WrappedBlob? Verifier { get; set; }
        [JsonPropertyName("keys")] public List<KitKey> Keys { get; set; } = new();
    }
}
