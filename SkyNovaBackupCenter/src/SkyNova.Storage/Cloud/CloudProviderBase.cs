using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.Cloud;

/// <summary>Common plumbing of the cloud providers (account resolution, checksum memory, hashing download sink).</summary>
public abstract class CloudStorageProviderBase
{
    private readonly ICloudAccountResolver _accounts;
    private readonly ConcurrentDictionary<string, HashResults> _uploadedHashes = new(StringComparer.Ordinal);

    private protected CloudStorageProviderBase(ICloudAccountResolver accounts, CloudTransferOptions? options, ILogger? logger)
    {
        _accounts = accounts;
        Options = options ?? CloudTransferOptions.Default;
        Options.Validate();
        Logger = logger ?? NullLogger.Instance;
    }

    protected CloudTransferOptions Options { get; }
    protected ILogger Logger { get; }
    public abstract DestinationKind Kind { get; }

    protected async Task<CloudAccount> GetAccountAsync(StorageDestination destination, CancellationToken ct)
    {
        if (destination.CloudAccountId is not { } id)
            throw new ArgumentException($"Destination '{destination.Name}' has no cloud account configured.");
        var account = await _accounts.GetAsync(id, ct).ConfigureAwait(false)
            ?? throw new ArgumentException($"The cloud account of destination '{destination.Name}' no longer exists.");
        if (account.Provider != Kind)
            throw new ArgumentException($"The cloud account '{account.DisplayName}' belongs to {account.Provider}, not {Kind}.");
        return account;
    }

    /// <summary>Remembers locally computed hashes of uploaded items (keyed by remote id) for later verification in this process.</summary>
    protected void RememberHashes(string remoteId, HashResults hashes)
    {
        if (_uploadedHashes.Count > 10_000) _uploadedHashes.Clear();
        _uploadedHashes[remoteId] = hashes;
    }

    protected HashResults? RecallHashes(string remoteId) => _uploadedHashes.TryGetValue(remoteId, out var h) ? h : null;

    protected static bool HashEquals(string? a, string? b) => a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    protected static string RequireId(RemoteRef remote)
        => string.IsNullOrWhiteSpace(remote.Id) ? throw new ArgumentException("The remote reference has no item id; cloud items are addressed by id only.") : remote.Id;

    /// <summary>Write-only sink that SHA-256 hashes the downloaded bytes without touching disk.</summary>
    protected sealed class Sha256Sink : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Written { get; private set; }
        public string HashHex() => Convert.ToHexStringLower(_hash.GetCurrentHash());
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) { _hash.AppendData(buffer); Written += buffer.Length; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { Write(buffer.Span); return ValueTask.CompletedTask; }
        protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
    }

    internal static string FormatBytes(long b) => FileSystem.FileSystemStorageProviderBase.FormatBytes(b);
}
