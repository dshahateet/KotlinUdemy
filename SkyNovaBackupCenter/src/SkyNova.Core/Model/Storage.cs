namespace SkyNova.Core.Model;

public sealed class StorageDestination
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public DestinationKind Kind { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Local folder, UNC path, or path relative to the USB volume root.</summary>
    public string? RootPath { get; set; }
    /// <summary>For USB: the volume GUID path (\\?\Volume{...}\) or volume serial used to identify the disk regardless of drive letter.</summary>
    public string? VolumeId { get; set; }
    public string? VolumeLabel { get; set; }
    public string? NetworkUsername { get; set; }
    public string? CredentialSecretRef { get; set; }

    /// <summary>For cloud: the account record (tokens live in the secret store).</summary>
    public Guid? CloudAccountId { get; set; }
    /// <summary>Remote folder id (Google Drive folder id / OneDrive driveItem id).</summary>
    public string? RemoteFolderId { get; set; }
    public string? RemoteFolderPath { get; set; }

    public string FolderTemplate { get; set; } = Naming.FolderTemplate.Default;
    public long MinimumFreeBytes { get; set; } = 5L * 1024 * 1024 * 1024;
    public int MaxBandwidthKBps { get; set; }
    /// <summary>True only if the provider really enforces WORM/immutability (none of the built-ins do by default).</summary>
    public bool ImmutableStorage { get; set; }
    /// <summary>Marks removable media rotated off-site (counts as an offline copy in 3-2-1-1-0).</summary>
    public bool OfflineRotation { get; set; }
    public RetentionPolicy? Retention { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ModifiedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class CloudAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DestinationKind Provider { get; set; }
    public string DisplayName { get; set; } = "";
    public string? AccountEmail { get; set; }
    /// <summary>OneDrive: "consumers", "organizations" or a tenant id.</summary>
    public string? Tenant { get; set; }
    public string ClientId { get; set; } = "";
    /// <summary>Secret ref for the OAuth client secret (Google desktop clients have one, it's not confidential but still protected).</summary>
    public string? ClientSecretRef { get; set; }
    /// <summary>Secret ref of the refresh token.</summary>
    public string TokenSecretRef { get; set; } = "";
    public DateTimeOffset? TokenRefreshedUtc { get; set; }
    public string? LastAuthError { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class StorageSpaceInfo
{
    public long? TotalBytes { get; init; }
    public long? FreeBytes { get; init; }
    public long? UsedBytes { get; init; }
    public bool Available { get; init; }
    public string? Detail { get; init; }
}
