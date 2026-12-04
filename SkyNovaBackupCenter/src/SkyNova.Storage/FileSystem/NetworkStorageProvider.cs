using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.FileSystem;

/// <summary>
/// SMB share destination (<see cref="DestinationKind.Network"/>). <see cref="StorageDestination.RootPath"/> must be a UNC path.
/// When <see cref="StorageDestination.NetworkUsername"/> and <see cref="StorageDestination.CredentialSecretRef"/> are set, a session is
/// established with WNetAddConnection2 (no drive letter, temporary). Otherwise the service identity (LocalSystem = computer account, or gMSA) is used.
/// Transfers that fail with an I/O error reconnect and resume from the partial file.
/// </summary>
public sealed class NetworkStorageProvider : FileSystemStorageProviderBase
{
    private readonly ISecretStore _secrets;
    private readonly INetworkShareConnector _connector;
    private readonly RetryPolicy _reconnectPolicy;
    private readonly bool _allowNonUncForTests;

    public NetworkStorageProvider(ISecretStore secrets, INetworkShareConnector? connector = null, ILogger<NetworkStorageProvider>? logger = null)
        : this(secrets, connector ?? new WNetShareConnector(), logger, new RetryPolicy { MaxAttempts = 4, BaseDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(30) }, false)
    {
    }

    internal NetworkStorageProvider(ISecretStore secrets, INetworkShareConnector connector, ILogger? logger, RetryPolicy reconnectPolicy, bool allowNonUncForTests)
        : base(logger)
    {
        _secrets = secrets;
        _connector = connector;
        _reconnectPolicy = reconnectPolicy;
        _allowNonUncForTests = allowNonUncForTests;
    }

    public override DestinationKind Kind => DestinationKind.Network;

    protected override async Task<string> ResolveRootAsync(StorageDestination destination, CancellationToken ct)
    {
        var (root, share) = Validate(destination);
        await ConnectAsync(destination, share, force: false, ct).ConfigureAwait(false);
        return root;
    }

    protected override async Task<T> ExecuteAsync<T>(StorageDestination destination, bool isTransfer,
        Func<string, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        var (root, share) = Validate(destination);
        await ConnectAsync(destination, share, force: false, ct).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(root, ct).ConfigureAwait(false);
            }
            catch (IOException ex) when (isTransfer && attempt < _reconnectPolicy.MaxAttempts && !ct.IsCancellationRequested
                                         && ex is not DestinationFileExistsException and not FileNotFoundException and not StorageIntegrityException
                                         && ex is not NetworkShareException)
            {
                Logger.LogWarning("I/O error on {Share} (attempt {Attempt}): {Message}. Reconnecting and resuming.", share, attempt, ex.Message);
                await TransferRetry.DelayAsync(_reconnectPolicy, attempt, null, ct).ConfigureAwait(false);
                try { await ConnectAsync(destination, share, force: true, ct).ConfigureAwait(false); }
                catch (NetworkShareException reconnectError) when (attempt + 1 < _reconnectPolicy.MaxAttempts)
                {
                    Logger.LogWarning("Reconnect to {Share} failed: {Message}", share, reconnectError.Message);
                }
            }
        }
    }

    private (string Root, string Share) Validate(StorageDestination destination)
    {
        if (_allowNonUncForTests && destination.RootPath is { } p && !p.StartsWith(@"\\", StringComparison.Ordinal) && !p.StartsWith("//", StringComparison.Ordinal))
            return (Path.GetFullPath(p), p);
        var share = NetworkPath.GetShareRoot(destination.RootPath);
        return (NetworkPath.Normalize(destination.RootPath!), share);
    }

    private async Task ConnectAsync(StorageDestination destination, string share, bool force, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destination.NetworkUsername) || string.IsNullOrWhiteSpace(destination.CredentialSecretRef))
            return; // service identity
        var password = await _secrets.GetAsync(destination.CredentialSecretRef, ct).ConfigureAwait(false)
            ?? throw new NetworkShareException($"The stored credential for {share} is missing. Re-enter the network password for this destination.", 1326);
        await _connector.ConnectAsync(share, destination.NetworkUsername, password, force, ct).ConfigureAwait(false);
    }

    protected override string DescribeFailure(Exception ex) => ex switch
    {
        NetworkShareException => ex.Message,
        UnauthorizedAccessException => "Access denied on the share. Grant the account used by the service (or the configured network user) share and NTFS modify permissions.",
        ArgumentException => ex.Message,
        _ => base.DescribeFailure(ex),
    };
}
