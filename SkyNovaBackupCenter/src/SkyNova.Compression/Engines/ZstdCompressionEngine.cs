using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using ZstdSharp;
using ZstdSharp.Unsafe;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Engines;

/// <summary>
/// Zstandard engine (ZstdSharp.Port). Produces a standard single-frame .zst (with content checksum) readable by
/// the <c>zstd</c> command line tool. Multi-threaded through <c>ZSTD_c_nbWorkers</c> when <see cref="CompressionOptions.Threads"/> &gt; 1.
/// </summary>
public sealed class ZstdCompressionEngine : ManagedCompressionEngineBase
{
    /// <inheritdoc />
    public override ArchiveFormat Format => ArchiveFormat.Zstd;
    /// <inheritdoc />
    public override string Extension => ".zst";

    /// <summary>Maps a product level to a zstd level: Fastest=1, Fast=3, Balanced=6, High=12, Maximum=17, Ultra=19.</summary>
    public static int MapLevel(CompressionLevel level) => Effective(level) switch
    {
        CompressionLevel.Fastest => 1,
        CompressionLevel.Fast => 3,
        CompressionLevel.Balanced => 6,
        CompressionLevel.High => 12,
        CompressionLevel.Maximum => 17,
        CompressionLevel.Ultra => 19,
        _ => 6,
    };

    /// <summary>Default window log zstd uses for large inputs at the given level (used only to decide whether a memory cap lowers it).</summary>
    private static int DefaultWindowLog(int level) => level switch { <= 1 => 19, <= 9 => 21, <= 15 => 22, _ => 23 };

    /// <summary>
    /// Window log honouring <see cref="CompressionOptions.MaxMemoryMb"/>: the window is limited to roughly a quarter of the
    /// budget (split across workers). Returns null when no limit is needed.
    /// </summary>
    internal static int? WindowLogFor(CompressionOptions options)
    {
        if (options.MaxMemoryMb <= 0) return null;
        var workers = Math.Max(1, options.Threads);
        var budgetBytes = options.MaxMemoryMb * 1024L * 1024L / 4 / workers;
        var log = (int)Math.Floor(Math.Log2(Math.Max(1024, budgetBytes)));
        log = Math.Clamp(log, 10, 27);
        return log < DefaultWindowLog(MapLevel(options.Level)) ? log : null;
    }

    /// <inheritdoc />
    protected override CodecStream CreateCompressor(Stream output, string entryName, CompressionOptions options)
    {
        var stream = new CompressionStream(output, MapLevel(options.Level), BufferSize, leaveOpen: true);
        try
        {
            stream.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
            if (options.Threads > 1) stream.SetParameter(ZSTD_cParameter.ZSTD_c_nbWorkers, options.Threads);
            if (WindowLogFor(options) is { } wlog) stream.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, wlog);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        return new CodecStream(stream);
    }

    /// <inheritdoc />
    protected override CodecStream CreateDecompressor(Stream input)
        => new(new DecompressionStream(input, BufferSize, checkEndOfStream: true, leaveOpen: false));

    /// <inheritdoc />
    protected override string DescribeSettings(CompressionOptions options)
    {
        var wlog = WindowLogFor(options);
        return $"zstd level {MapLevel(options.Level)}, workers {(options.Threads > 1 ? options.Threads : 0)}" + (wlog is { } w ? $", windowLog {w}" : "");
    }
}
