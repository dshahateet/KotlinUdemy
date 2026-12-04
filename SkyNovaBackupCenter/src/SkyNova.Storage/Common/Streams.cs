using System.Diagnostics;

namespace SkyNova.Storage;

/// <summary>Base class for forward-only read wrappers.</summary>
public abstract class ReadOnlyWrapperStream(Stream inner, bool leaveOpen) : Stream
{
    protected Stream Inner { get; } = inner;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen) Inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!leaveOpen) await Inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Token-bucket bandwidth limiter. Thread-safe; one instance can be shared by several streams to cap their combined rate.
/// Burst capacity is 1/5 second of traffic (minimum 16 KiB) so throughput stays smooth.
/// </summary>
public sealed class BandwidthThrottle
{
    private readonly object _gate = new();
    private readonly double _bytesPerSecond;
    private readonly double _capacity;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _tokens;
    private double _lastSeconds;

    public BandwidthThrottle(long bytesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerSecond);
        _bytesPerSecond = bytesPerSecond;
        _capacity = Math.Max(bytesPerSecond / 5.0, 16 * 1024);
        _tokens = _capacity;
    }

    public long BytesPerSecond => (long)_bytesPerSecond;

    /// <summary>Creates a throttle for a KB/s limit (1 KB = 1024 bytes); null when <paramref name="kbps"/> is 0 or negative (unlimited).</summary>
    public static BandwidthThrottle? FromKBps(int kbps) => kbps > 0 ? new BandwidthThrottle(kbps * 1024L) : null;

    /// <summary>Debits <paramref name="bytes"/> and waits until the bucket is no longer in deficit.</summary>
    public Task ConsumeAsync(int bytes, CancellationToken ct)
    {
        var wait = Debit(bytes);
        return wait > TimeSpan.Zero ? Task.Delay(wait, ct) : Task.CompletedTask;
    }

    public void Consume(int bytes)
    {
        var wait = Debit(bytes);
        if (wait > TimeSpan.Zero) Thread.Sleep(wait);
    }

    private TimeSpan Debit(int bytes)
    {
        lock (_gate)
        {
            var now = _clock.Elapsed.TotalSeconds;
            _tokens = Math.Min(_capacity, _tokens + (now - _lastSeconds) * _bytesPerSecond);
            _lastSeconds = now;
            _tokens -= bytes;
            return _tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_tokens / _bytesPerSecond);
        }
    }
}

/// <summary>Stream wrapper that limits read and write throughput with a <see cref="BandwidthThrottle"/>.</summary>
public sealed class ThrottledStream(Stream inner, BandwidthThrottle throttle, bool leaveOpen = false) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = inner.Read(buffer);
        if (n > 0) throttle.Consume(n);
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (n > 0) await throttle.ConsumeAsync(n, cancellationToken).ConfigureAwait(false);
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        throttle.Consume(buffer.Length);
        inner.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await throttle.ConsumeAsync(buffer.Length, cancellationToken).ConfigureAwait(false);
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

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

/// <summary>Read wrapper that reports the absolute position (<c>startOffset + bytes read</c>) after every read.</summary>
public sealed class ProgressStream(Stream inner, IProgress<long>? progress, long startOffset = 0, bool leaveOpen = false)
    : ReadOnlyWrapperStream(inner, leaveOpen)
{
    private long _position = startOffset;

    public long AbsolutePosition => _position;

    public override int Read(Span<byte> buffer)
    {
        var n = Inner.Read(buffer);
        Advance(n);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await Inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Advance(n);
        return n;
    }

    private void Advance(int n)
    {
        if (n <= 0) return;
        _position += n;
        progress?.Report(_position);
    }
}

/// <summary>
/// Read wrapper that feeds a <see cref="MultiHasher"/> (SHA-256 / MD5 / QuickXor simultaneously) with the bytes it reads.
/// The wrapped data is assumed to start at absolute position <c>startOffset</c>; bytes already hashed are skipped (see <see cref="MultiHasher.AppendAt"/>).
/// </summary>
public sealed class HashingStream(Stream inner, MultiHasher hasher, long startOffset = 0, bool leaveOpen = false)
    : ReadOnlyWrapperStream(inner, leaveOpen)
{
    private long _position = startOffset;

    public override int Read(Span<byte> buffer)
    {
        var n = Inner.Read(buffer);
        Feed(buffer[..n]);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await Inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Feed(buffer.Span[..n]);
        return n;
    }

    private void Feed(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        hasher.AppendAt(_position, data);
        _position += data.Length;
    }
}

/// <summary>Exposes at most <c>length</c> bytes of the inner stream from its current position.</summary>
internal sealed class SubReadStream(Stream inner, long length, bool leaveOpen = false) : ReadOnlyWrapperStream(inner, leaveOpen)
{
    private long _remaining = length;

    public override int Read(Span<byte> buffer)
    {
        if (_remaining <= 0) return 0;
        var n = Inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
        _remaining -= n;
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining <= 0) return 0;
        var n = await Inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken).ConfigureAwait(false);
        _remaining -= n;
        return n;
    }
}
