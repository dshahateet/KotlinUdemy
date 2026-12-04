using System.Security.Cryptography;

namespace SkyNova.Compression;

/// <summary>
/// Write-only sink that computes SHA-256 (and length) of everything written to it, optionally forwarding the
/// bytes to an inner stream. Used to hash decompressed payloads without writing them to disk.
/// </summary>
public sealed class HashingWriteStream : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly Stream? _forwardTo;
    private readonly bool _leaveOpen;
    private string? _final;
    private long _length;

    /// <summary>Creates a hashing sink that discards the data.</summary>
    public HashingWriteStream() { }

    /// <summary>Creates a hashing sink that also forwards the data to <paramref name="forwardTo"/>.</summary>
    public HashingWriteStream(Stream forwardTo, bool leaveOpen = true)
    {
        _forwardTo = forwardTo ?? throw new ArgumentNullException(nameof(forwardTo));
        _leaveOpen = leaveOpen;
    }

    /// <summary>Number of bytes written so far.</summary>
    public override long Length => _length;

    /// <summary>Finalises the hash and returns it as lower-case hex. Further writes are rejected.</summary>
    public string GetHashHex()
    {
        _final ??= Convert.ToHexStringLower(_hash.GetHashAndReset());
        return _final;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => _final is null;
    public override long Position { get => _length; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureOpen();
        _hash.AppendData(buffer);
        _length += buffer.Length;
        _forwardTo?.Write(buffer);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureOpen();
        _hash.AppendData(buffer.Span);
        _length += buffer.Length;
        if (_forwardTo is not null) await _forwardTo.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => _forwardTo?.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _forwardTo?.FlushAsync(cancellationToken) ?? Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private void EnsureOpen()
    {
        if (_final is not null) throw new InvalidOperationException("The hash has already been finalised.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
            if (!_leaveOpen) _forwardTo?.Dispose();
        }
        base.Dispose(disposing);
    }
}
