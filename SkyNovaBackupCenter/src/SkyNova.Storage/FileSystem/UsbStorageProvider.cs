using Microsoft.Extensions.Logging;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage.FileSystem;

/// <summary>
/// Removable/external disk destination (<see cref="DestinationKind.Usb"/>). The disk is identified by <see cref="StorageDestination.VolumeId"/>
/// (volume GUID path, serial fallback — see <see cref="UsbVolumeEnumerator.TryGetMountRoot"/>), never by drive letter; the mount point is
/// resolved on every operation so letter changes are picked up automatically. <see cref="StorageDestination.RootPath"/> is a folder relative to
/// the volume root. If the disk is absent — or disappears mid-transfer — <see cref="DeviceNotAvailableException"/> is thrown and the
/// <c>.part</c> file is kept for resume.
/// </summary>
public sealed class UsbStorageProvider : FileSystemStorageProviderBase
{
    private readonly IUsbVolumeLocator _locator;

    public UsbStorageProvider(ILogger<UsbStorageProvider>? logger = null) : this(UsbVolumeEnumerator.Instance, logger) { }

    public UsbStorageProvider(IUsbVolumeLocator locator, ILogger? logger = null) : base(logger)
    {
        _locator = locator;
    }

    public override DestinationKind Kind => DestinationKind.Usb;

    protected override Task<string> ResolveRootAsync(StorageDestination destination, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destination.VolumeId))
            throw new ArgumentException("The USB destination has no volume id. Select the disk again in the destination settings.");
        var mount = _locator.TryGetMountRoot(destination.VolumeId) ?? throw NotConnected(destination);
        var segments = RemotePath.SplitRelativeFolder(destination.RootPath);
        return Task.FromResult(RemotePath.ToLocalDirectory(mount, segments));
    }

    protected override async Task<T> ExecuteAsync<T>(StorageDestination destination, bool isTransfer,
        Func<string, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        var root = await ResolveRootAsync(destination, ct).ConfigureAwait(false);
        try
        {
            return await operation(root, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not DestinationFileExistsException
                                   && _locator.TryGetMountRoot(destination.VolumeId!) is null)
        {
            Logger.LogWarning("USB volume of destination {Destination} disappeared during the operation.", destination.Name);
            throw NotConnected(destination);
        }
    }

    private static DeviceNotAvailableException NotConnected(StorageDestination d)
        => new($"USB disk '{d.VolumeLabel ?? (string.IsNullOrEmpty(d.Name) ? "unknown" : d.Name)}' is not connected");
}
