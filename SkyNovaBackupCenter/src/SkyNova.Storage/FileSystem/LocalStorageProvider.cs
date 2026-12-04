using Microsoft.Extensions.Logging;
using SkyNova.Core.Model;

namespace SkyNova.Storage.FileSystem;

/// <summary>Local folder destination (<see cref="DestinationKind.Local"/>). <see cref="StorageDestination.RootPath"/> must be an absolute path.</summary>
public sealed class LocalStorageProvider(ILogger<LocalStorageProvider>? logger = null) : FileSystemStorageProviderBase(logger)
{
    public override DestinationKind Kind => DestinationKind.Local;

    protected override Task<string> ResolveRootAsync(StorageDestination destination, CancellationToken ct)
    {
        var root = destination.RootPath;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("The local destination needs an absolute folder path (for example D:\\Backups).");
        return Task.FromResult(Path.GetFullPath(root));
    }
}
