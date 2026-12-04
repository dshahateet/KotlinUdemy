using System.Buffers.Binary;
using SkyNova.Security.Encryption;
using SkyNova.Security.Keys;

namespace SkyNova.Security.Tests;

public class EncryptorTests
{
    private const int Chunk = 1 << 20;
    private const int HeaderFixed = 8 + 1 + 1 + 32 + 4;
    private const int RecordOverhead = 4 + 12 + 16;

    private static async Task<(KeyVault vault, AesGcmArtifactEncryptor enc, string keyId)> CreateAsync(int chunk = Chunk)
    {
        var vault = new KeyVault(new MemorySecretStore());
        var key = await vault.CreateKeyAsync("primary", TestContext.Current.CancellationToken);
        return (vault, new AesGcmArtifactEncryptor(vault, chunk), key.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(Chunk - 1)]
    [InlineData(Chunk)]          // exactly one chunk
    [InlineData(Chunk + 1)]
    [InlineData(3 * Chunk)]      // exact multiple
    [InlineData(3 * Chunk + 12345)]
    public async Task RoundTrip(int size)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, enc, keyId) = await CreateAsync();
        using var dir = new TempDir();
        var src = dir.File("a.bak.zst");
        await File.WriteAllBytesAsync(src, Bytes.Random(size), ct);
        var snx = src + enc.Extension;

        long lastProgress = -1;
        await enc.EncryptAsync(src, snx, keyId, new SyncProgress<long>(v => lastProgress = v), ct);
        Assert.Equal(size, lastProgress);
        Assert.False(File.Exists(snx + ".part"));

        var chunks = Math.Max(1, (size + Chunk - 1) / Chunk);
        Assert.Equal(HeaderFixed + keyId.Length + size + chunks * RecordOverhead, new FileInfo(snx).Length);
        Assert.Equal("SKYNOVA1", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(snx), 0, 8));

        Assert.Equal(keyId, await enc.ReadKeyIdAsync(snx, ct));
        await enc.VerifyAsync(snx, ct);

        var restored = dir.File("restored");
        await enc.DecryptAsync(snx, restored, null, ct);
        Assert.Equal(Bytes.Sha(src), Bytes.Sha(restored));
        Assert.False(File.Exists(restored + ".part"));
    }

    [Fact]
    public async Task Ciphertext_DiffersEachTime_AndHidesPlaintext()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, enc, keyId) = await CreateAsync();
        using var dir = new TempDir();
        var src = dir.File("p");
        await File.WriteAllTextAsync(src, string.Concat(Enumerable.Repeat("SECRET-PAYLOAD ", 1000)), ct);
        await enc.EncryptAsync(src, dir.File("1.snx"), keyId, null, ct);
        await enc.EncryptAsync(src, dir.File("2.snx"), keyId, null, ct);
        var a = await File.ReadAllBytesAsync(dir.File("1.snx"), ct);
        var b = await File.ReadAllBytesAsync(dir.File("2.snx"), ct);
        Assert.NotEqual(a, b);
        Assert.DoesNotContain("SECRET-PAYLOAD", System.Text.Encoding.ASCII.GetString(a));
    }

    private static async Task<(AesGcmArtifactEncryptor enc, string snx, TempDir dir, int chunk)> EncryptedMultiChunkAsync(CancellationToken ct)
    {
        const int chunk = 4096;
        var (_, enc, keyId) = await CreateAsync(chunk);
        var dir = new TempDir();
        var src = dir.File("src");
        await File.WriteAllBytesAsync(src, Bytes.Random(chunk * 3 + 100), ct); // 4 chunks
        var snx = dir.File("src.snx");
        await enc.EncryptAsync(src, snx, keyId, null, ct);
        return (enc, snx, dir, chunk);
    }

    private static async Task AssertRejectedAsync(AesGcmArtifactEncryptor enc, string snx, TempDir dir, CancellationToken ct)
    {
        await Assert.ThrowsAsync<ArtifactAuthenticationException>(() => enc.VerifyAsync(snx, ct));
        var output = dir.File("out-" + Guid.NewGuid().ToString("N")[..6]);
        await Assert.ThrowsAsync<ArtifactAuthenticationException>(() => enc.DecryptAsync(snx, output, null, ct));
        Assert.False(File.Exists(output));
        Assert.False(File.Exists(output + ".part"));
    }

    [Theory]
    [InlineData(30)]   // header salt
    [InlineData(-1)]   // last byte (final tag)
    [InlineData(-5000)] // somewhere in a ciphertext chunk
    public async Task Tamper_FlipByte_IsDetected(int offset)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enc, snx, dir, _) = await EncryptedMultiChunkAsync(ct);
        using var _d = dir;
        var bytes = await File.ReadAllBytesAsync(snx, ct);
        var pos = offset >= 0 ? offset : bytes.Length + offset;
        bytes[pos] ^= 0x01;
        await File.WriteAllBytesAsync(snx, bytes, ct);
        await AssertRejectedAsync(enc, snx, dir, ct);
    }

    [Fact]
    public async Task Tamper_FinalChunkRemoved_IsDetected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enc, snx, dir, chunk) = await EncryptedMultiChunkAsync(ct);
        using var _d = dir;
        var bytes = await File.ReadAllBytesAsync(snx, ct);
        var finalRecord = RecordOverhead + 100;
        await File.WriteAllBytesAsync(snx, bytes.AsMemory(0, bytes.Length - finalRecord), ct); // ends exactly after a full chunk
        await AssertRejectedAsync(enc, snx, dir, ct);
    }

    [Fact]
    public async Task Tamper_TruncatedMidChunk_IsDetected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enc, snx, dir, _) = await EncryptedMultiChunkAsync(ct);
        using var _d = dir;
        var bytes = await File.ReadAllBytesAsync(snx, ct);
        await File.WriteAllBytesAsync(snx, bytes.AsMemory(0, bytes.Length - 10), ct);
        await AssertRejectedAsync(enc, snx, dir, ct);
    }

    [Fact]
    public async Task Tamper_AppendedData_IsDetected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enc, snx, dir, _) = await EncryptedMultiChunkAsync(ct);
        using var _d = dir;
        await using (var fs = new FileStream(snx, FileMode.Append)) await fs.WriteAsync(new byte[50], ct);
        await AssertRejectedAsync(enc, snx, dir, ct);
    }

    [Fact]
    public async Task Tamper_ReorderedChunks_IsDetected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enc, snx, dir, chunk) = await EncryptedMultiChunkAsync(ct);
        using var _d = dir;
        var bytes = await File.ReadAllBytesAsync(snx, ct);
        var keyIdLen = bytes[9];
        var headerLen = HeaderFixed + keyIdLen;
        var rec = RecordOverhead + chunk;
        var swapped = bytes.ToArray();
        // swap chunk 0 and chunk 1 (both full size), including their nonces
        Array.Copy(bytes, headerLen + rec, swapped, headerLen, rec);
        Array.Copy(bytes, headerLen, swapped, headerLen + rec, rec);
        await File.WriteAllBytesAsync(snx, swapped, ct);
        await AssertRejectedAsync(enc, snx, dir, ct);

        // Rewriting the nonce counters to look in-order must still fail (index is bound in AAD/nonce).
        BinaryPrimitives.WriteInt64BigEndian(swapped.AsSpan(headerLen + 4 + 4), 0);
        BinaryPrimitives.WriteInt64BigEndian(swapped.AsSpan(headerLen + rec + 4 + 4), 1);
        await File.WriteAllBytesAsync(snx, swapped, ct);
        await AssertRejectedAsync(enc, snx, dir, ct);
    }

    [Fact]
    public async Task Tamper_DroppedMiddleChunk_IsDetected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enc, snx, dir, chunk) = await EncryptedMultiChunkAsync(ct);
        using var _d = dir;
        var bytes = await File.ReadAllBytesAsync(snx, ct);
        var headerLen = HeaderFixed + bytes[9];
        var rec = RecordOverhead + chunk;
        var dropped = bytes.Take(headerLen + rec).Concat(bytes.Skip(headerLen + 2 * rec)).ToArray();
        await File.WriteAllBytesAsync(snx, dropped, ct);
        await AssertRejectedAsync(enc, snx, dir, ct);
    }

    [Fact]
    public async Task WrongKey_IsDetected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (vault, enc, keyId) = await CreateAsync();
        using var dir = new TempDir();
        var src = dir.File("src");
        await File.WriteAllBytesAsync(src, Bytes.Random(5000), ct);
        var snx = dir.File("src.snx");
        await enc.EncryptAsync(src, snx, keyId, null, ct);

        // Another vault holding a different key under the same id.
        var otherStore = new MemorySecretStore();
        var otherVault = new KeyVault(otherStore);
        var other = await otherVault.CreateKeyAsync("other", TestContext.Current.CancellationToken);
        var json = otherStore.Values[KeyVault.SecretRefPrefix + other.Id].Replace(other.Id, keyId);
        otherStore.Values.Clear();
        otherStore.Values[KeyVault.SecretRefPrefix + keyId] = json;
        await AssertRejectedAsync(new AesGcmArtifactEncryptor(otherVault), snx, dir, ct);

        // Missing key.
        await vault.DeleteKeyAsync(keyId, ct);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => enc.VerifyAsync(snx, ct));
    }

    [Fact]
    public async Task NeverOverwrites_AndReadKeyIdOfForeignFileIsNull()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, enc, keyId) = await CreateAsync();
        using var dir = new TempDir();
        var src = dir.File("src");
        await File.WriteAllBytesAsync(src, Bytes.Random(100), ct);
        var dest = dir.File("exists.snx");
        await File.WriteAllTextAsync(dest, "keep", ct);
        await Assert.ThrowsAsync<IOException>(() => enc.EncryptAsync(src, dest, keyId, null, ct));
        Assert.Equal("keep", await File.ReadAllTextAsync(dest, ct));

        Assert.Null(await enc.ReadKeyIdAsync(src, ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => enc.EncryptAsync(src, dir.File("x.snx"), "k-000000000000", null, ct));
        Assert.False(File.Exists(dir.File("x.snx.part")));
    }

    [Fact]
    public async Task Cancellation_DeletesPart()
    {
        var (_, enc, keyId) = await CreateAsync(4096);
        using var dir = new TempDir();
        var src = dir.File("src");
        await File.WriteAllBytesAsync(src, Bytes.Random(4096 * 50), TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();
        var dest = dir.File("c.snx");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            enc.EncryptAsync(src, dest, keyId, new SyncProgress<long>(v => { if (v > 4096 * 10) cts.Cancel(); }), cts.Token));
        Assert.False(File.Exists(dest));
        Assert.False(File.Exists(dest + ".part"));
    }
}

public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
