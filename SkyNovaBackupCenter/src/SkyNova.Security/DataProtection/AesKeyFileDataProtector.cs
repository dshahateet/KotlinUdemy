using System.Security.Cryptography;
using System.Text;
using SkyNova.Core.Abstractions;

namespace SkyNova.Security.DataProtection;

/// <summary>
/// AES-256-GCM protector whose 32-byte key lives in a key file created with owner-only permissions (0600 on Unix).
/// For non-Windows hosts and tests; on Windows use <see cref="DpapiDataProtector"/>.
/// Blob format: <c>[0x01][12-byte nonce][16-byte tag][ciphertext]</c>, AAD "skynova-dp-v1".
/// </summary>
public sealed class AesKeyFileDataProtector : IDataProtector
{
    private const byte Version = 1;
    private const int NonceSize = 12, TagSize = 16, KeySize = 32;
    private static readonly byte[] Aad = Encoding.ASCII.GetBytes("skynova-dp-v1");
    private readonly byte[] _key;

    /// <summary>Loads the key from <paramref name="keyFilePath"/>, creating it (with restrictive permissions) if missing.</summary>
    public AesKeyFileDataProtector(string keyFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyFilePath);
        KeyFilePath = Path.GetFullPath(keyFilePath);
        _key = LoadOrCreateKey(KeyFilePath);
    }

    /// <summary>Full path of the key file.</summary>
    public string KeyFilePath { get; }

    /// <inheritdoc />
    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        var output = new byte[1 + NonceSize + TagSize + plaintext.Length];
        output[0] = Version;
        var nonce = output.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(1 + NonceSize + TagSize), output.AsSpan(1 + NonceSize, TagSize), Aad);
        return output;
    }

    /// <inheritdoc />
    /// <exception cref="CryptographicException">The blob is malformed, was produced with another key, or was tampered with.</exception>
    public byte[] Unprotect(ReadOnlySpan<byte> protectedData)
    {
        if (protectedData.Length < 1 + NonceSize + TagSize || protectedData[0] != Version)
            throw new CryptographicException("Protected data is malformed or uses an unsupported version.");
        var plaintext = new byte[protectedData.Length - 1 - NonceSize - TagSize];
        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(protectedData.Slice(1, NonceSize), protectedData[(1 + NonceSize + TagSize)..],
            protectedData.Slice(1 + NonceSize, TagSize), plaintext, Aad);
        return plaintext;
    }

    private static byte[] LoadOrCreateKey(string path)
    {
        if (File.Exists(path)) return ReadKey(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var key = RandomNumberGenerator.GetBytes(KeySize);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using var fs = new FileStream(path, options);
            fs.Write(key);
            fs.Flush(flushToDisk: true);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another process created it concurrently: use theirs.
            CryptographicOperations.ZeroMemory(key);
            return ReadKey(path);
        }
        if (OperatingSystem.IsWindows())
        {
            try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden); } catch (IOException) { }
        }
        return key;
    }

    private static byte[] ReadKey(string path)
    {
        var key = File.ReadAllBytes(path);
        if (key.Length != KeySize) throw new CryptographicException($"Key file '{path}' is corrupt (expected {KeySize} bytes).");
        return key;
    }
}
