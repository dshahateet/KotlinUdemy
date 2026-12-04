using SkyNova.Core.Model;
using SkyNova.Storage.Cloud.Google;
using SkyNova.Storage.Cloud.OneDrive;

namespace SkyNova.Storage.Cloud;

/// <summary>A remote folder for the UI folder picker (mirrors SkyNova.Ipc's <c>CloudFolder</c> DTO).</summary>
public sealed record CloudFolderInfo(string Id, string Name, string Path);

/// <summary>Lists and creates folders in a cloud account (used by the destination editor's folder picker).</summary>
public interface ICloudFolderBrowser
{
    /// <summary>Lists the child folders of <paramref name="parentId"/> (null = drive root). <paramref name="parentPath"/> is only used to build display paths.</summary>
    Task<IReadOnlyList<CloudFolderInfo>> ListFoldersAsync(CloudAccount account, string? parentId, string? parentPath, CancellationToken ct);

    /// <summary>Creates (or returns the existing) folder <paramref name="name"/> under <paramref name="parentId"/>.</summary>
    Task<CloudFolderInfo> CreateFolderAsync(CloudAccount account, string? parentId, string? parentPath, string name, CancellationToken ct);
}

/// <summary>
/// Folder browser for Google Drive and OneDrive. Note: with the <c>drive.file</c> scope Google Drive only exposes folders created by
/// SkyNova, so the picker should offer "create folder" as the primary action for Google accounts.
/// </summary>
public sealed class CloudFolderBrowser(GoogleDriveStorageProvider google, OneDriveStorageProvider oneDrive) : ICloudFolderBrowser
{
    public async Task<IReadOnlyList<CloudFolderInfo>> ListFoldersAsync(CloudAccount account, string? parentId, string? parentPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        var result = new List<CloudFolderInfo>();
        switch (account.Provider)
        {
            case DestinationKind.GoogleDrive:
                await foreach (var f in google.Api.ListChildrenAsync(account, parentId ?? "root", foldersOnly: true, ct).ConfigureAwait(false))
                    result.Add(new CloudFolderInfo(f.Id, f.Name, Child(parentPath, f.Name)));
                break;
            case DestinationKind.OneDrive:
                await foreach (var i in oneDrive.Api.ListChildrenAsync(account, parentId ?? "root", ct).ConfigureAwait(false))
                    if (i.IsFolder) result.Add(new CloudFolderInfo(i.Id, i.Name, Child(parentPath, i.Name)));
                break;
            default:
                throw new NotSupportedException($"{account.Provider} is not a cloud provider.");
        }
        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return result;
    }

    public async Task<CloudFolderInfo> CreateFolderAsync(CloudAccount account, string? parentId, string? parentPath, string name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        RemotePath.ValidateFileName(name);
        switch (account.Provider)
        {
            case DestinationKind.GoogleDrive:
            {
                var parent = parentId ?? "root";
                var f = await google.Api.FindChildAsync(account, parent, name, folder: true, ct).ConfigureAwait(false)
                        ?? await google.Api.CreateFolderAsync(account, parent, name, ct).ConfigureAwait(false);
                return new CloudFolderInfo(f.Id, f.Name, Child(parentPath, f.Name));
            }
            case DestinationKind.OneDrive:
            {
                var i = await oneDrive.Api.CreateFolderAsync(account, parentId ?? "root", name, ct).ConfigureAwait(false);
                return new CloudFolderInfo(i.Id, i.Name, Child(parentPath, i.Name));
            }
            default:
                throw new NotSupportedException($"{account.Provider} is not a cloud provider.");
        }
    }

    private static string Child(string? parentPath, string name)
        => (string.IsNullOrEmpty(parentPath) ? "" : parentPath.TrimEnd('/')) + "/" + name;
}
