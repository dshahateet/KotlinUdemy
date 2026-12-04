namespace SkyNova.Compression.Internal;

/// <summary>
/// Pass-through stream that counts bytes read and written and reports the running total
/// (reads + writes) to an optional <see cref="IProgress{T}"/>. Seeking is forwarded unchanged.
/// </summary>
internal sealed class CountingStream(Stream inner, IProgress<long>? progress, bool leaveOpen = false) : Stream
{
    private long _bytes;

    /// <summary>Total bytes transferred through this wrapper.</summary>
    public long BytesTransferred => Interlocked.Read(ref _bytes);

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }

    private void Add(int n)
    {
        if (n <= 0) return;
        var total = Interlocked.Add(ref _bytes, n);
        progress?.Report(total);
    }

    public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); Add(n); return n; }
    public override int Read(Span<byte> buffer) { var n = inner.Read(buffer); Add(n); return n; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Add(n);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); Add(count); }
    public override void Write(ReadOnlySpan<byte> buffer) { inner.Write(buffer); Add(buffer.Length); }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        Add(buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen) inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!leaveOpen) await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
