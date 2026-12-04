using SkyNova.Core.Model;
using SkyNova.Storage.Interop;

namespace SkyNova.Storage.FileSystem;

/// <summary>Free/total space for any directory: GetDiskFreeSpaceEx on Windows (works for UNC shares and volume GUID paths, honors quotas), DriveInfo elsewhere.</summary>
internal static class DiskSpace
{
    public static StorageSpaceInfo Get(string directory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var dir = directory.EndsWith('\\') ? directory : directory + "\\";
                if (!NativeMethods.GetDiskFreeSpaceEx(dir, out var freeToCaller, out var total, out _))
                    return new StorageSpaceInfo { Available = false, Detail = $"Free space could not be determined (Win32 error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})." };
                return new StorageSpaceInfo
                {
                    Available = true,
                    TotalBytes = (long)total,
                    FreeBytes = (long)freeToCaller,
                    UsedBytes = (long)total - (long)freeToCaller,
                };
            }

            var d = new DriveInfo(directory);
            return new StorageSpaceInfo
            {
                Available = true,
                TotalBytes = d.TotalSize,
                FreeBytes = d.AvailableFreeSpace,
                UsedBytes = d.TotalSize - d.AvailableFreeSpace,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new StorageSpaceInfo { Available = false, Detail = ex.Message };
        }
    }

    /// <summary>Nearest existing ancestor of <paramref name="path"/> (space queries need an existing directory).</summary>
    public static string ExistingAncestor(string path)
    {
        var p = path;
        while (!string.IsNullOrEmpty(p) && !Directory.Exists(p)) p = Path.GetDirectoryName(p);
        return string.IsNullOrEmpty(p) ? path : p;
    }
}
