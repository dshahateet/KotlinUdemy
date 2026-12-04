using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression;

/// <summary>Outcome of one benchmark candidate.</summary>
public sealed record CompressionBenchmarkResult(
    ArchiveFormat Format,
    CompressionLevel Level,
    bool Success,
    bool Verified,
    long InputBytes,
    long OutputBytes,
    TimeSpan Duration,
    TimeSpan VerifyDuration,
    double? CpuPercent,
    long? PeakMemoryBytes,
    string? EngineDetail,
    string? Error)
{
    /// <summary>Saving in percent relative to the input (0 when not successful).</summary>
    public double SavingsPercent => !Success || InputBytes <= 0 ? 0 : 100.0 * (1 - (double)OutputBytes / InputBytes);

    /// <summary>Compression throughput in bytes per second.</summary>
    public double BytesPerSecond => Duration.TotalSeconds <= 0 ? 0 : InputBytes / Duration.TotalSeconds;
}

/// <summary>
/// Runs (format, level) candidates against an existing file in a temporary folder, verifies each output by
/// <see cref="ICompressionEngine.HashDecompressedAsync"/> against the source SHA-256 and deletes the outputs.
/// </summary>
public sealed class CompressionBenchmark(CompressionEngineRegistry registry)
{
    private readonly CompressionEngineRegistry _registry = registry ?? throw new ArgumentNullException(nameof(registry));

    /// <summary>Runs the benchmark sequentially (candidates never compete for CPU).</summary>
    /// <param name="sourceFile">File to compress (left untouched).</param>
    /// <param name="candidates">Formats/levels to try; unavailable formats are reported as failures.</param>
    /// <param name="baseOptions">Threads/memory/priority settings applied to every candidate (Level is overridden).</param>
    /// <param name="tempFolder">Working folder; defaults to a new folder under the system temp path. Removed afterwards if created here.</param>
    /// <param name="onResult">Optional callback after each candidate.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<CompressionBenchmarkResult>> RunAsync(string sourceFile,
        IEnumerable<(ArchiveFormat Format, CompressionLevel Level)> candidates, CompressionOptions? baseOptions = null,
        string? tempFolder = null, IProgress<CompressionBenchmarkResult>? onResult = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        ArgumentNullException.ThrowIfNull(candidates);
        if (!File.Exists(sourceFile)) throw new FileNotFoundException("Source file not found.", sourceFile);
        baseOptions ??= new CompressionOptions();

        var ownsFolder = tempFolder is null;
        var folder = tempFolder ?? Path.Combine(Path.GetTempPath(), "skynova-bench-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);

        var results = new List<CompressionBenchmarkResult>();
        try
        {
            var sourceHash = await Sha256Hasher.ComputeFileAsync(sourceFile, null, ct).ConfigureAwait(false);
            var inputBytes = new FileInfo(sourceFile).Length;
            var index = 0;
            foreach (var (format, level) in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var result = await RunOneAsync(sourceFile, sourceHash, inputBytes, format, level, baseOptions, folder, index++, ct).ConfigureAwait(false);
                results.Add(result);
                onResult?.Report(result);
            }
            return results;
        }
        finally
        {
            if (ownsFolder)
            {
                try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private async Task<CompressionBenchmarkResult> RunOneAsync(string sourceFile, string sourceHash, long inputBytes, ArchiveFormat format,
        CompressionLevel level, CompressionOptions baseOptions, string folder, int index, CancellationToken ct)
    {
        if (!_registry.TryGet(format, out var engine) || engine is null)
            return new(format, level, false, false, inputBytes, 0, TimeSpan.Zero, TimeSpan.Zero, null, null, null, $"{format} engine is not available.");

        var output = Path.Combine(folder, $"bench-{index}-{format}-{level}{engine.Extension}".ToLowerInvariant());
        try
        {
            var options = new CompressionOptions { Level = level, Threads = baseOptions.Threads, MaxMemoryMb = baseOptions.MaxMemoryMb, LowPriority = baseOptions.LowPriority };
            var r = await engine.CompressAsync(sourceFile, output, options, null, ct).ConfigureAwait(false);
            var verifyStart = System.Diagnostics.Stopwatch.StartNew();
            var (hash, length) = await engine.HashDecompressedAsync(output, null, ct).ConfigureAwait(false);
            verifyStart.Stop();
            var verified = string.Equals(hash, sourceHash, StringComparison.OrdinalIgnoreCase) && length == inputBytes;
            return new(format, level, verified, verified, r.InputBytes, r.OutputBytes, r.Duration, verifyStart.Elapsed, r.CpuPercent, r.PeakMemoryBytes,
                r.EngineDetail, verified ? null : "Decompressed payload does not match the source SHA-256.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new(format, level, false, false, inputBytes, 0, TimeSpan.Zero, TimeSpan.Zero, null, null, null, ex.Message);
        }
        finally
        {
            try { if (File.Exists(output)) File.Delete(output); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
