using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SkyNova.Core.Abstractions;
using SkyNova.Security.Internal;
using SkyNova.Security.Keys;

namespace SkyNova.Security.Encryption;

/// <summary>Thrown when an encrypted artifact fails authentication (tampering, truncation, reordering, wrong key).</summary>
public sealed class ArtifactAuthenticationException(string message) : CryptographicException(message);

/// <summary>
/// Streaming, chunked AES-256-GCM artifact encryption (".snx").
/// <code>
/// header := magic "SKYNOVA1" (8 bytes ASCII)
///           version (1 byte, = 1)
///           keyIdLength (1 byte) + keyId (UTF-8, 1..255 bytes)
///           salt (32 random bytes, per file)
///           chunkSize (4 bytes, big-endian; 1 MiB)
/// chunk  := length (4 bytes BE, ciphertext length, 0..chunkSize)
///           nonce (12 bytes = 4-byte random per-file prefix || 8-byte BE chunk counter starting at 0)
///           ciphertext (length bytes)
///           tag (16 bytes)
/// file   := header chunk* ; every chunk but the last is exactly chunkSize; the last chunk is flagged final
///           (an empty input produces one empty final chunk).
/// subkey := HKDF-SHA256(ikm = master key, salt = header salt, info = "skynova-archive-v1", 32 bytes)
/// AAD    := SHA-256(header bytes) (32) || chunk index (8 bytes BE) || final flag (1 byte: 1 = final, 0 = not)
/// </code>
/// Binding the header hash, index and final flag into every tag detects header edits, chunk reordering/removal,
/// truncation (the new last chunk was not encrypted as final) and appended data.
/// Output goes to "destination.part" and is atomically renamed on success; decrypted plaintext is only ever written
/// after its chunk authenticated, and the ".part" is deleted if any later chunk fails.
/// </summary>
public sealed class AesGcmArtifactEncryptor : IArtifactEncryptor
{
    /// <summary>File magic.</summary>
    public static ReadOnlySpan<byte> Magic => "SKYNOVA1"u8;
    /// <summary>Current format version.</summary>
    public const byte FormatVersion = 1;
    /// <summary>Default plaintext chunk size (1 MiB).</summary>
    public const int DefaultChunkSize = 1 << 20;
    /// <summary>Largest chunk size accepted when reading (16 MiB) – protects against hostile headers.</summary>
    public const int MaxChunkSize = 16 << 20;

    private const int SaltSize = 32, NonceSize = 12, TagSize = 16, NoncePrefixSize = 4, KeySize = 32;
    private static readonly byte[] HkdfInfo = Encoding.ASCII.GetBytes("skynova-archive-v1");

    private readonly KeyVault _vault;
    private readonly int _chunkSize;

    /// <summary>Creates the encryptor using keys from <paramref name="vault"/> and 1 MiB chunks.</summary>
    public AesGcmArtifactEncryptor(KeyVault vault) : this(vault, DefaultChunkSize) { }

    /// <summary>Creates the encryptor with a custom chunk size (tests).</summary>
    internal AesGcmArtifactEncryptor(KeyVault vault, int chunkSize)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 16);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(chunkSize, MaxChunkSize);
        _chunkSize = chunkSize;
    }

    /// <inheritdoc />
    public string Extension => ".snx";

    /// <inheritdoc />
    /// <remarks>Progress reports plaintext bytes read.</remarks>
    public async Task EncryptAsync(string sourceFile, string destinationFile, string keyId, IProgress<long>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        if (!File.Exists(sourceFile)) throw new FileNotFoundException("Source file not found.", sourceFile);
        var keyIdBytes = Encoding.UTF8.GetBytes(keyId);
        if (keyIdBytes.Length is 0 or > 255) throw new ArgumentException("Key id must be 1..255 UTF-8 bytes.", nameof(keyId));
        var master = await _vault.GetKeyMaterialAsync(keyId, ct).ConfigureAwait(false)
                     ?? throw new KeyNotFoundException($"Encryption key '{keyId}' was not found in the key vault.");

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var header = BuildHeader(keyIdBytes, salt, _chunkSize);
        var headerHash = SHA256.HashData(header);
        var noncePrefix = RandomNumberGenerator.GetBytes(NoncePrefixSize);
        var subkey = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, salt, HkdfInfo);
        CryptographicOperations.ZeroMemory(master);

        var part = AtomicFile.BeginPart(destinationFile);
        var bufA = ArrayPool<byte>.Shared.Rent(_chunkSize);
        var bufB = ArrayPool<byte>.Shared.Rent(_chunkSize);
        var cipher = ArrayPool<byte>.Shared.Rent(_chunkSize);
        try
        {
            using var aes = new AesGcm(subkey, TagSize);
            await using (var src = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                await dst.WriteAsync(header, ct).ConfigureAwait(false);
                var record = new byte[4 + NonceSize];
                var tag = new byte[TagSize];
                var aad = new byte[32 + 8 + 1];
                headerHash.CopyTo(aad, 0);

                var cur = bufA; var next = bufB;
                var curLen = await ReadFullAsync(src, cur.AsMemory(0, _chunkSize), ct).ConfigureAwait(false);
                long index = 0, read = curLen;
                progress?.Report(read);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int nextLen = 0;
                    bool final;
                    if (curLen < _chunkSize) final = true;
                    else
                    {
                        nextLen = await ReadFullAsync(src, next.AsMemory(0, _chunkSize), ct).ConfigureAwait(false);
                        final = nextLen == 0;
                    }

                    BinaryPrimitives.WriteInt32BigEndian(record, curLen);
                    noncePrefix.CopyTo(record, 4);
                    BinaryPrimitives.WriteInt64BigEndian(record.AsSpan(4 + NoncePrefixSize), index);
                    BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan(32), index);
                    aad[40] = final ? (byte)1 : (byte)0;
                    aes.Encrypt(record.AsSpan(4, NonceSize), cur.AsSpan(0, curLen), cipher.AsSpan(0, curLen), tag, aad);

                    await dst.WriteAsync(record, ct).ConfigureAwait(false);
                    await dst.WriteAsync(cipher.AsMemory(0, curLen), ct).ConfigureAwait(false);
                    await dst.WriteAsync(tag, ct).ConfigureAwait(false);
                    if (final) break;

                    (cur, next) = (next, cur);
                    curLen = nextLen;
                    read += nextLen;
                    index++;
                    progress?.Report(read);
                }
                await dst.FlushAsync(ct).ConfigureAwait(false);
                dst.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            AtomicFile.Commit(part, destinationFile);
        }
        catch
        {
            AtomicFile.TryDelete(part);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(subkey);
            ReturnZeroed(bufA, bufB, cipher);
        }
    }

    /// <inheritdoc />
    /// <remarks>Progress reports encrypted bytes consumed.</remarks>
    /// <exception cref="ArtifactAuthenticationException">The file was modified, truncated, reordered or the key is wrong.</exception>
    public async Task DecryptAsync(string sourceFile, string destinationFile, IProgress<long>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        if (!File.Exists(sourceFile)) throw new FileNotFoundException("Encrypted file not found.", sourceFile);
        var part = AtomicFile.BeginPart(destinationFile);
        try
        {
            await using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous))
            {
                await ProcessAsync(sourceFile, dst, progress, ct).ConfigureAwait(false);
                await dst.FlushAsync(ct).ConfigureAwait(false);
                dst.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            AtomicFile.Commit(part, destinationFile);
        }
        catch
        {
            AtomicFile.TryDelete(part);
            throw;
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArtifactAuthenticationException">Authentication failed.</exception>
    public Task VerifyAsync(string sourceFile, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        if (!File.Exists(sourceFile)) throw new FileNotFoundException("Encrypted file not found.", sourceFile);
        return ProcessAsync(sourceFile, null, null, ct);
    }

    /// <inheritdoc />
    /// <returns>The key id from the header, or null when the file is not a SkyNova encrypted artifact.</returns>
    public async Task<string?> ReadKeyIdAsync(string sourceFile, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        await using var fs = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        try
        {
            var h = await ReadHeaderAsync(fs, ct).ConfigureAwait(false);
            return h.KeyId;
        }
        catch (InvalidDataException) { return null; }
        catch (EndOfStreamException) { return null; }
    }

    // ---------------- internals ----------------

    private static byte[] BuildHeader(byte[] keyId, byte[] salt, int chunkSize)
    {
        var header = new byte[8 + 1 + 1 + keyId.Length + SaltSize + 4];
        var span = header.AsSpan();
        Magic.CopyTo(span);
        span[8] = FormatVersion;
        span[9] = (byte)keyId.Length;
        keyId.CopyTo(span[10..]);
        salt.CopyTo(span[(10 + keyId.Length)..]);
        BinaryPrimitives.WriteInt32BigEndian(span[(10 + keyId.Length + SaltSize)..], chunkSize);
        return header;
    }

    private sealed record Header(byte[] Bytes, string KeyId, byte[] Salt, int ChunkSize);

    private static async Task<Header> ReadHeaderAsync(Stream s, CancellationToken ct)
    {
        var fixedPart = new byte[10];
        await s.ReadExactlyAsync(fixedPart, ct).ConfigureAwait(false);
        if (!fixedPart.AsSpan(0, 8).SequenceEqual(Magic)) throw new InvalidDataException("Not a SkyNova encrypted artifact (bad magic).");
        if (fixedPart[8] != FormatVersion) throw new InvalidDataException($"Unsupported encrypted artifact version {fixedPart[8]}.");
        var keyIdLen = fixedPart[9];
        if (keyIdLen == 0) throw new InvalidDataException("Encrypted artifact header has an empty key id.");
        var rest = new byte[keyIdLen + SaltSize + 4];
        await s.ReadExactlyAsync(rest, ct).ConfigureAwait(false);
        var chunkSize = BinaryPrimitives.ReadInt32BigEndian(rest.AsSpan(keyIdLen + SaltSize));
        if (chunkSize is < 16 or > MaxChunkSize) throw new InvalidDataException("Encrypted artifact header has an invalid chunk size.");
        string keyId;
        try { keyId = new UTF8Encoding(false, true).GetString(rest, 0, keyIdLen); }
        catch (DecoderFallbackException) { throw new InvalidDataException("Encrypted artifact header has an invalid key id."); }
        return new Header([.. fixedPart, .. rest], keyId, rest.AsSpan(keyIdLen, SaltSize).ToArray(), chunkSize);
    }

    /// <summary>Authenticates (and optionally writes) every chunk.</summary>
    private async Task ProcessAsync(string sourceFile, Stream? sink, IProgress<long>? progress, CancellationToken ct)
    {
        await using var src = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var fileLength = src.Length;
        Header header;
        try { header = await ReadHeaderAsync(src, ct).ConfigureAwait(false); }
        catch (EndOfStreamException) { throw new ArtifactAuthenticationException("Encrypted artifact is truncated (incomplete header)."); }
        catch (InvalidDataException ex) { throw new ArtifactAuthenticationException(ex.Message); }

        var master = await _vault.GetKeyMaterialAsync(header.KeyId, ct).ConfigureAwait(false)
                     ?? throw new KeyNotFoundException($"Encryption key '{header.KeyId}' was not found in the key vault.");
        var subkey = HKDF.DeriveKey(HashAlgorithmName.SHA256, master, KeySize, header.Salt, HkdfInfo);
        CryptographicOperations.ZeroMemory(master);

        var aad = new byte[32 + 8 + 1];
        SHA256.HashData(header.Bytes, aad);
        var record = new byte[4 + NonceSize];
        var tag = new byte[TagSize];
        var cipher = ArrayPool<byte>.Shared.Rent(header.ChunkSize);
        var plain = ArrayPool<byte>.Shared.Rent(header.ChunkSize);
        byte[]? noncePrefix = null;
        try
        {
            using var aes = new AesGcm(subkey, TagSize);
            for (long index = 0; ; index++)
            {
                ct.ThrowIfCancellationRequested();
                var got = await ReadFullAsync(src, record, ct).ConfigureAwait(false);
                if (got == 0) throw new ArtifactAuthenticationException("Encrypted artifact is truncated (final chunk missing).");
                if (got < record.Length) throw new ArtifactAuthenticationException("Encrypted artifact is truncated (incomplete chunk header).");

                var len = BinaryPrimitives.ReadInt32BigEndian(record);
                if (len < 0 || len > header.ChunkSize) throw new ArtifactAuthenticationException($"Chunk {index} has an invalid length.");
                var nonce = record.AsSpan(4, NonceSize);
                noncePrefix ??= nonce[..NoncePrefixSize].ToArray();
                if (!nonce[..NoncePrefixSize].SequenceEqual(noncePrefix) || BinaryPrimitives.ReadInt64BigEndian(nonce[NoncePrefixSize..]) != index)
                    throw new ArtifactAuthenticationException($"Chunk {index} is out of order.");

                if (await ReadFullAsync(src, cipher.AsMemory(0, len), ct).ConfigureAwait(false) < len
                    || await ReadFullAsync(src, tag, ct).ConfigureAwait(false) < TagSize)
                    throw new ArtifactAuthenticationException("Encrypted artifact is truncated (incomplete chunk).");

                // The last record in the file must be the one encrypted as final; anything else fails authentication.
                var final = src.Position == fileLength;
                if (!final && len < header.ChunkSize)
                    throw new ArtifactAuthenticationException($"Chunk {index} is short but not the last chunk.");
                BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan(32), index);
                aad[40] = final ? (byte)1 : (byte)0;
                try
                {
                    aes.Decrypt(record.AsSpan(4, NonceSize), cipher.AsSpan(0, len), tag, plain.AsSpan(0, len), aad);
                }
                catch (AuthenticationTagMismatchException)
                {
                    throw new ArtifactAuthenticationException(final
                        ? $"Chunk {index} failed authentication (tampered, truncated, or wrong key)."
                        : $"Chunk {index} failed authentication (tampered, reordered, or wrong key).");
                }

                if (sink is not null) await sink.WriteAsync(plain.AsMemory(0, len), ct).ConfigureAwait(false);
                progress?.Report(src.Position);
                if (final) return;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(subkey);
            ReturnZeroed(cipher, plain);
        }
    }

    private static async ValueTask<int> ReadFullAsync(Stream s, Memory<byte> buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await s.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static void ReturnZeroed(params byte[][] buffers)
    {
        foreach (var b in buffers)
        {
            CryptographicOperations.ZeroMemory(b);
            ArrayPool<byte>.Shared.Return(b);
        }
    }
}
