namespace SkyNova.Compression.Internal;

/// <summary>CRC-32 (IEEE 802.3, reflected, polynomial 0xEDB88320) as used by gzip; slicing-by-8 implementation.</summary>
internal sealed class Crc32
{
    private static readonly uint[][] Tables = BuildTables();
    private uint _crc = 0xFFFFFFFFu;

    public uint Value => ~_crc;

    public void Append(ReadOnlySpan<byte> data)
    {
        var crc = _crc;
        var t = Tables;
        while (data.Length >= 8)
        {
            var one = (uint)(data[0] | data[1] << 8 | data[2] << 16 | data[3] << 24) ^ crc;
            var two = (uint)(data[4] | data[5] << 8 | data[6] << 16 | data[7] << 24);
            crc = t[7][one & 0xFF] ^ t[6][(one >> 8) & 0xFF] ^ t[5][(one >> 16) & 0xFF] ^ t[4][one >> 24]
                ^ t[3][two & 0xFF] ^ t[2][(two >> 8) & 0xFF] ^ t[1][(two >> 16) & 0xFF] ^ t[0][two >> 24];
            data = data[8..];
        }
        foreach (var b in data) crc = t[0][(crc ^ b) & 0xFF] ^ (crc >> 8);
        _crc = crc;
    }

    private static uint[][] BuildTables()
    {
        var tables = new uint[8][];
        for (var i = 0; i < 8; i++) tables[i] = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            tables[0][i] = c;
        }
        for (var i = 0; i < 256; i++)
            for (var s = 1; s < 8; s++)
                tables[s][i] = (tables[s - 1][i] >> 8) ^ tables[0][tables[s - 1][i] & 0xFF];
        return tables;
    }
}

/// <summary>
/// Read-only wrapper over a <c>GZipStream</c> that, at end of stream, checks CRC-32 and ISIZE of the decompressed data
/// against the gzip trailer (last 8 bytes of the file). <c>GZipStream</c> silently stops on truncated input; this
/// turns truncation/corruption into an <see cref="InvalidDataException"/>. Intended for single-member gzip files
/// (as produced by SkyNova); concatenated multi-member files fail validation.
/// </summary>
internal sealed class GzipTrailerValidatingStream(Stream decompressed, uint expectedCrc, uint expectedSizeMod32) : Stream
{
    private readonly Crc32 _crc = new();
    private long _length;
    private bool _validated;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _length; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = decompressed.Read(buffer);
        return Track(buffer[..n], n);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await decompressed.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return Track(buffer.Span[..n], n);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Track(ReadOnlySpan<byte> data, int n)
    {
        if (n > 0)
        {
            _crc.Append(data);
            _length += n;
            return n;
        }
        if (!_validated)
        {
            _validated = true;
            if (_crc.Value != expectedCrc || (uint)_length != expectedSizeMod32)
                throw new InvalidDataException("The gzip archive is truncated or corrupt (CRC-32/size trailer mismatch).");
        }
        return 0;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) decompressed.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await decompressed.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
