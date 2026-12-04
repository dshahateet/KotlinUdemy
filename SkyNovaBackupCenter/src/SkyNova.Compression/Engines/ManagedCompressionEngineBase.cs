using System.Buffers;
using SkyNova.Compression.Internal;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Engines;

/// <summary>
/// Shared streaming pipeline for in-process (managed) codecs: 1 MiB buffers, ".part" + atomic rename,
/// progress via <see cref="IProgress{T}"/> (input bytes consumed), CPU/memory measurement and an optional
/// below-normal-priority worker thread.
/// </summary>
public abstract class ManagedCompressionEngineBase : ICompressionEngine
{
    /// <summary>I/O buffer size used for every read/write (1 MiB).</summary>
    protected const int BufferSize = 1 << 20;

    /// <inheritdoc />
    public abstract ArchiveFormat Format { get; }
    /// <inheritdoc />
    public abstract string Extension { get; }
    /// <inheritdoc />
    public virtual bool IsAvailable => true;
    /// <inheritdoc />
    public virtual string? UnavailableReason => null;

    /// <summary>Creates the compressing stream that writes into <paramref name="output"/> (which must be left open).</summary>
    /// <param name="output">Destination (.part) file stream.</param>
    /// <param name="entryName">Original file name (used by container formats).</param>
    /// <param name="options">Compression options.</param>
    protected abstract CodecStream CreateCompressor(Stream output, string entryName, CompressionOptions options);

    /// <summary>Creates the decompressing stream over <paramref name="input"/> (may take ownership of it).</summary>
    protected abstract CodecStream CreateDecompressor(Stream input);

    /// <summary>Human readable description of the effective settings (stored in <see cref="CompressionResult.EngineDetail"/>).</summary>
    protected abstract string DescribeSettings(CompressionOptions options);

    /// <summary>Resolves <see cref="CompressionLevel.Automatic"/> to <see cref="CompressionLevel.Balanced"/>.</summary>
    protected static CompressionLevel Effective(CompressionLevel level) => level == CompressionLevel.Automatic ? CompressionLevel.Balanced : level;

    /// <inheritdoc />
    public async Task<CompressionResult> CompressAsync(string sourceFile, string destinationFile, CompressionOptions options,
        IProgress<long>? bytesProcessed, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFile);
        ArgumentNullException.ThrowIfNull(options);
        if (!File.Exists(sourceFile)) throw new FileNotFoundException("Source file not found.", sourceFile);
        ct.ThrowIfCancellationRequested();

        var part = AtomicOutput.Begin(destinationFile);
        var meter = ResourceMeter.StartCurrentProcess();
        try
        {
            var entryName = Path.GetFileName(sourceFile);
            (long input, long output) sizes = options.LowPriority
                ? await LowPriority.Run(() => CompressSync(sourceFile, part, entryName, options, bytesProcessed, ct), $"SkyNova {Format} compression").ConfigureAwait(false)
                : await CompressCoreAsync(sourceFile, part, entryName, options, bytesProcessed, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            AtomicOutput.Commit(part, destinationFile);
            var (duration, cpu, peak) = meter.Stop();
            return new CompressionResult
            {
                OutputPath = Path.GetFullPath(destinationFile),
                InputBytes = sizes.input,
                OutputBytes = sizes.output,
                Duration = duration,
                CpuPercent = cpu,
                PeakMemoryBytes = peak,
                EngineDetail = DescribeSettings(options) + (options.LowPriority ? ", low priority" : ""),
            };
        }
        catch
        {
            AtomicOutput.TryDelete(part);
            throw;
        }
    }

    private async Task<(long, long)> CompressCoreAsync(string source, string part, string entryName, CompressionOptions options,
        IProgress<long>? progress, CancellationToken ct)
    {
        await using var src = OpenRead(source, async: true);
        await using var dst = OpenWrite(part, async: true);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;
        try
        {
            await using (var codec = CreateCompressor(dst, entryName, options))
            {
                int n;
                while ((n = await src.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    await codec.Stream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    total += n;
                    progress?.Report(total);
                }
                ct.ThrowIfCancellationRequested();
            }
            await dst.FlushAsync(ct).ConfigureAwait(false);
            dst.Flush(flushToDisk: true);
            return (total, dst.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Synchronous variant executed on the dedicated low-priority thread.</summary>
    private (long, long) CompressSync(string source, string part, string entryName, CompressionOptions options,
        IProgress<long>? progress, CancellationToken ct)
    {
        using var src = OpenRead(source, async: false);
        using var dst = OpenWrite(part, async: false);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;
        try
        {
            using (var codec = CreateCompressor(dst, entryName, options))
            {
                int n;
                while ((n = src.Read(buffer, 0, BufferSize)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    codec.Stream.Write(buffer, 0, n);
                    total += n;
                    progress?.Report(total);
                }
                ct.ThrowIfCancellationRequested();
            }
            dst.Flush(flushToDisk: true);
            return (total, dst.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    /// <remarks>Progress reports archive (compressed) bytes consumed.</remarks>
    public async Task DecompressAsync(string archiveFile, string destinationFile, IProgress<long>? bytesProcessed, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveFile);
        if (!File.Exists(archiveFile)) throw new FileNotFoundException("Archive not found.", archiveFile);
        ct.ThrowIfCancellationRequested();
        var part = AtomicOutput.Begin(destinationFile);
        try
        {
            await using (var dst = OpenWrite(part, async: true))
            {
                await DecompressIntoAsync(archiveFile, dst, bytesProcessed, ct).ConfigureAwait(false);
                await dst.FlushAsync(ct).ConfigureAwait(false);
                dst.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            AtomicOutput.Commit(part, destinationFile);
        }
        catch
        {
            AtomicOutput.TryDelete(part);
            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>Progress reports archive (compressed) bytes consumed. Nothing is written to disk.</remarks>
    public async Task<(string Sha256, long Length)> HashDecompressedAsync(string archiveFile, IProgress<long>? bytesProcessed, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveFile);
        if (!File.Exists(archiveFile)) throw new FileNotFoundException("Archive not found.", archiveFile);
        using var sink = new HashingWriteStream();
        await DecompressIntoAsync(archiveFile, sink, bytesProcessed, ct).ConfigureAwait(false);
        return (sink.GetHashHex(), sink.Length);
    }

    private async Task DecompressIntoAsync(string archiveFile, Stream sink, IProgress<long>? progress, CancellationToken ct)
    {
        var input = new CountingStream(OpenRead(archiveFile, async: true), progress);
        await using var codec = CreateDecompressor(input);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int n;
            while ((n = await codec.Stream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                await sink.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static FileStream OpenRead(string path, bool async) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
        (async ? FileOptions.Asynchronous : FileOptions.None) | FileOptions.SequentialScan);

    private static FileStream OpenWrite(string path, bool async) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize,
        async ? FileOptions.Asynchronous : FileOptions.None);

    /// <summary>
    /// A codec stream plus an optional owner (e.g. a <c>ZipArchive</c>) disposed after the stream,
    /// and an optional extra resource (e.g. the underlying input) disposed last.
    /// </summary>
    protected sealed class CodecStream(Stream stream, object? owner = null, object? extra = null) : IDisposable, IAsyncDisposable
    {
        /// <summary>The stream to write to (compression) or read from (decompression).</summary>
        public Stream Stream { get; } = stream;

        /// <inheritdoc />
        public void Dispose()
        {
            try { Stream.Dispose(); }
            finally
            {
                try { (owner as IDisposable)?.Dispose(); }
                finally { (extra as IDisposable)?.Dispose(); }
            }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            try { await Stream.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { await DisposeObjectAsync(owner).ConfigureAwait(false); }
                finally { await DisposeObjectAsync(extra).ConfigureAwait(false); }
            }
        }

        private static ValueTask DisposeObjectAsync(object? o)
        {
            if (o is IAsyncDisposable ad) return ad.DisposeAsync();
            (o as IDisposable)?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
