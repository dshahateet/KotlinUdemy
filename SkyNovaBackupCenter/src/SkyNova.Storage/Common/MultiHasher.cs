using System.Security.Cryptography;

namespace SkyNova.Storage;

/// <summary>Hash algorithms a <see cref="MultiHasher"/> computes simultaneously.</summary>
[Flags]
public enum HashKinds
{
    None = 0,
    Sha256 = 1,
    Md5 = 2,
    QuickXor = 4,
}

/// <summary>Result of a <see cref="MultiHasher"/>: SHA-256 and MD5 as lowercase hex, QuickXorHash as Base64.</summary>
public sealed record HashResults(string? Sha256Hex, string? Md5Hex, string? QuickXorBase64, long Length);

/// <summary>Computes SHA-256, MD5 and/or QuickXorHash in a single pass over the data.</summary>
public sealed class MultiHasher : IDisposable
{
    private readonly IncrementalHash? _sha256;
    private readonly IncrementalHash? _md5;
    private readonly QuickXorHash? _quickXor;

    public MultiHasher(HashKinds kinds)
    {
        Kinds = kinds;
        if (kinds.HasFlag(HashKinds.Sha256)) _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (kinds.HasFlag(HashKinds.Md5)) _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        if (kinds.HasFlag(HashKinds.QuickXor)) _quickXor = new QuickXorHash();
    }

    public HashKinds Kinds { get; }

    /// <summary>Number of bytes hashed so far (the next expected stream position for sequential hashing).</summary>
    public long BytesHashed { get; private set; }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        _sha256?.AppendData(data);
        _md5?.AppendData(data);
        _quickXor?.Append(data);
        BytesHashed += data.Length;
    }

    /// <summary>
    /// Feeds bytes that start at absolute position <paramref name="position"/>. Bytes already hashed are skipped, so a
    /// chunk that is re-sent after a retry is not hashed twice. A gap (position beyond <see cref="BytesHashed"/>) is a bug.
    /// </summary>
    public void AppendAt(long position, ReadOnlySpan<byte> data)
    {
        if (position > BytesHashed) throw new InvalidOperationException("Sequential hashing gap detected.");
        var skip = BytesHashed - position;
        if (skip >= data.Length) return;
        Append(data[(int)skip..]);
    }

    /// <summary>Hashes <paramref name="file"/> from <see cref="BytesHashed"/> up to <paramref name="target"/>.</summary>
    public async Task CatchUpAsync(string file, long target, CancellationToken ct)
    {
        if (BytesHashed >= target) return;
        await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        fs.Position = BytesHashed;
        var buffer = new byte[1024 * 1024];
        while (BytesHashed < target)
        {
            var n = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, target - BytesHashed)), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("The local file is shorter than expected.");
            Append(buffer.AsSpan(0, n));
        }
    }

    /// <summary>Returns the current hash values (does not reset the state).</summary>
    public HashResults GetResults() => new(
        _sha256 is null ? null : Convert.ToHexStringLower(_sha256.GetCurrentHash()),
        _md5 is null ? null : Convert.ToHexStringLower(_md5.GetCurrentHash()),
        _quickXor is null ? null : Convert.ToBase64String(_quickXor.GetCurrentHash()),
        BytesHashed);

    public void Dispose()
    {
        _sha256?.Dispose();
        _md5?.Dispose();
        _quickXor?.Dispose();
    }
}
