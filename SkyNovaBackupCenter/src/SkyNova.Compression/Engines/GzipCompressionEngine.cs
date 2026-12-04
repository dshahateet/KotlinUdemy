using System.Buffers.Binary;
using System.IO.Compression;
using SkyNova.Compression.Internal;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;
using SysLevel = System.IO.Compression.CompressionLevel;

namespace SkyNova.Compression.Engines;

/// <summary>GZip engine (System.IO.Compression, single-threaded deflate).</summary>
public sealed class GzipCompressionEngine : ManagedCompressionEngineBase
{
    /// <inheritdoc />
    public override ArchiveFormat Format => ArchiveFormat.Gzip;
    /// <inheritdoc />
    public override string Extension => ".gz";

    /// <summary>Fastest/Fast → Fastest, Balanced/High → Optimal, Maximum/Ultra → SmallestSize.</summary>
    public static SysLevel MapLevel(CompressionLevel level) => Effective(level) switch
    {
        CompressionLevel.Fastest or CompressionLevel.Fast => SysLevel.Fastest,
        CompressionLevel.Maximum or CompressionLevel.Ultra => SysLevel.SmallestSize,
        _ => SysLevel.Optimal,
    };

    /// <inheritdoc />
    /// <remarks>GZipStream emits nothing for empty input; a canonical empty gzip member is written instead so the file stays valid.</remarks>
    protected override CodecStream CreateCompressor(Stream output, string entryName, CompressionOptions options)
    {
        var counting = new CountingStream(output, null, leaveOpen: true);
        return new(new GZipStream(counting, MapLevel(options.Level), leaveOpen: true), new EmptyMemberWriter(counting, output));
    }

    /// <summary>Writes an empty gzip member if the compressor produced no bytes at all.</summary>
    private sealed class EmptyMemberWriter(CountingStream counting, Stream output) : IDisposable, IAsyncDisposable
    {
        // header (magic, deflate, no flags, mtime 0, xfl 0, OS unknown) + empty final static block + CRC32 0 + ISIZE 0
        private static readonly byte[] EmptyMember = [0x1f, 0x8b, 0x08, 0, 0, 0, 0, 0, 0, 0xff, 0x03, 0x00, 0, 0, 0, 0, 0, 0, 0, 0];

        public void Dispose()
        {
            if (counting.BytesTransferred == 0) output.Write(EmptyMember);
        }

        public async ValueTask DisposeAsync()
        {
            if (counting.BytesTransferred == 0) await output.WriteAsync(EmptyMember).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>The CRC-32/ISIZE trailer is validated at end of stream (GZipStream alone accepts truncated input).</remarks>
    protected override CodecStream CreateDecompressor(Stream input)
    {
        try
        {
            if (!input.CanSeek || input.Length < 18) throw new InvalidDataException("Not a valid gzip archive (too short).");
            Span<byte> trailer = stackalloc byte[8];
            var start = input.Position;
            input.Seek(-8, SeekOrigin.End);
            input.ReadExactly(trailer);
            input.Position = start;
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]);
            return new(new GzipTrailerValidatingStream(new GZipStream(input, CompressionMode.Decompress, leaveOpen: false), crc, size));
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    protected override string DescribeSettings(CompressionOptions options) => $"gzip {MapLevel(options.Level)}";
}
