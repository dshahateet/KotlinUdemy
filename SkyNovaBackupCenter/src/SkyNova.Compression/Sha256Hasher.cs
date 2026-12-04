using System.Buffers;
using System.Security.Cryptography;

namespace SkyNova.Compression;

/// <summary>Streaming SHA-256 helpers (lower-case hex output).</summary>
public static class Sha256Hasher
{
    private const int BufferSize = 1 << 20;

    /// <summary>Computes SHA-256 of a file, reporting bytes hashed so far.</summary>
    public static async Task<string> ComputeFileAsync(string path, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ComputeAsync(fs, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Computes SHA-256 of the remainder of a stream.</summary>
    public static async Task<string> ComputeAsync(Stream stream, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long total = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, n);
                total += n;
                progress?.Report(total);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
