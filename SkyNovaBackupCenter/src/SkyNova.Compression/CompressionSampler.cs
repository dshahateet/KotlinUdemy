using System.Buffers;
using ZstdSharp;

namespace SkyNova.Compression;

/// <summary>
/// Estimates how well a file compresses by compressing a few evenly spread samples in memory with zstd level 3.
/// The result feeds <c>CompressionContext.SampleSavingsPercent</c> of the smart advisor.
/// </summary>
public static class CompressionSampler
{
    /// <summary>Default number of samples.</summary>
    public const int DefaultSampleCount = 8;
    /// <summary>Default sample size (4 MiB).</summary>
    public const int DefaultSampleBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Returns the estimated saving in percent (0..100). Files smaller than <paramref name="sampleCount"/> x
    /// <paramref name="sampleBytes"/> are sampled entirely. Empty files return 0.
    /// </summary>
    public static async Task<double> EstimateSavingsPercentAsync(string file, int sampleCount = DefaultSampleCount,
        int sampleBytes = DefaultSampleBytes, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleBytes, 4096);

        await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
        var length = fs.Length;
        if (length == 0) return 0;

        // Plan the sample windows.
        var windows = new List<(long Offset, int Count)>();
        if (length <= (long)sampleCount * sampleBytes)
        {
            for (long off = 0; off < length; off += sampleBytes)
                windows.Add((off, (int)Math.Min(sampleBytes, length - off)));
        }
        else
        {
            var stride = (length - sampleBytes) / Math.Max(1, sampleCount - 1);
            for (var i = 0; i < sampleCount; i++) windows.Add((i * stride, sampleBytes));
        }

        using var compressor = new Compressor(3);
        var input = ArrayPool<byte>.Shared.Rent(sampleBytes);
        var output = ArrayPool<byte>.Shared.Rent(Compressor.GetCompressBound(sampleBytes));
        long inTotal = 0, outTotal = 0;
        try
        {
            foreach (var (offset, count) in windows)
            {
                ct.ThrowIfCancellationRequested();
                var read = 0;
                while (read < count)
                {
                    var n = await RandomAccess.ReadAsync(fs.SafeFileHandle, input.AsMemory(read, count - read), offset + read, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    read += n;
                }
                if (read == 0) continue;
                var written = compressor.Wrap(input.AsSpan(0, read), output.AsSpan());
                inTotal += read;
                outTotal += written;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(input);
            ArrayPool<byte>.Shared.Return(output);
        }

        if (inTotal == 0) return 0;
        return Math.Round(Math.Clamp(100.0 * (1 - (double)outTotal / inTotal), 0, 100), 2);
    }
}
