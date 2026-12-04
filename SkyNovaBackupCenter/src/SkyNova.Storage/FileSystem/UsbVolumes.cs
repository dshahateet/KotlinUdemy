using System.Runtime.Versioning;
using System.Text;
using SkyNova.Storage.Interop;

namespace SkyNova.Storage.FileSystem;

/// <summary>
/// A mounted volume as seen by the service. <see cref="VolumeId"/> is the volume GUID path (<c>\\?\Volume{...}\</c>) on Windows and
/// <c>path:&lt;mount point&gt;</c> elsewhere. <see cref="SerialNumber"/> (8 hex digits) is usable as a fallback id (<c>serial:XXXXXXXX</c>).
/// Field names mirror SkyNova.Ipc's <c>UsbVolume</c> DTO.
/// </summary>
public sealed record UsbVolumeInfo(
    string VolumeId,
    string? DriveLetter,
    string? Label,
    string? FileSystem,
    long TotalBytes,
    long FreeBytes,
    bool IsRemovable,
    string? SerialNumber);

/// <summary>Locates the current mount root of a volume identified by a stable id.</summary>
public interface IUsbVolumeLocator
{
    /// <summary>Returns the current root (e.g. "E:\") of the volume, or null when it is not connected.</summary>
    string? TryGetMountRoot(string volumeId);
}

/// <summary>Enumerates volumes and resolves volume ids to their current drive letter / mount point.</summary>
public sealed class UsbVolumeEnumerator : IUsbVolumeLocator
{
    public static UsbVolumeEnumerator Instance { get; } = new();

    /// <summary>
    /// Lists ready, local (fixed or removable) volumes. <see cref="UsbVolumeInfo.IsRemovable"/> is true for removable media and for
    /// disks on the USB bus (external USB hard disks report themselves as "fixed").
    /// </summary>
    public static IReadOnlyList<UsbVolumeInfo> GetVolumes()
    {
        var result = new List<UsbVolumeInfo>();
        foreach (var d in SafeGetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                var root = d.RootDirectory.FullName;
                if (OperatingSystem.IsWindows())
                {
                    var guid = Windows.GetVolumeGuidPath(root);
                    var serial = Windows.GetSerial(root);
                    var removable = d.DriveType == DriveType.Removable || Windows.IsUsbBus(root);
                    result.Add(new UsbVolumeInfo(guid ?? (serial is null ? "path:" + root : "serial:" + serial),
                        root.TrimEnd('\\'), d.VolumeLabel, d.DriveFormat, d.TotalSize, d.AvailableFreeSpace, removable, serial));
                }
                else
                {
                    result.Add(new UsbVolumeInfo("path:" + root, null, d.VolumeLabel, d.DriveFormat, d.TotalSize, d.AvailableFreeSpace,
                        d.DriveType == DriveType.Removable, null));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Volume vanished or is locked (BitLocker) while enumerating; skip it.
            }
        }
        return result;
    }

    /// <summary>
    /// Resolves <paramref name="volumeId"/> to the current mount root. Accepted forms: <c>\\?\Volume{GUID}\</c>, <c>serial:XXXXXXXX</c>,
    /// <c>path:/mnt/usb</c>, and a combined <c>\\?\Volume{GUID}\|serial:XXXXXXXX</c> (GUID first, serial as fallback).
    /// </summary>
    public string? TryGetMountRoot(string volumeId)
    {
        if (string.IsNullOrWhiteSpace(volumeId)) return null;
        foreach (var part in volumeId.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var root = ResolveOne(part);
            if (root is not null) return root;
        }
        return null;
    }

    private static string? ResolveOne(string id)
    {
        if (id.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
        {
            var p = id[5..];
            return Directory.Exists(p) ? p : null;
        }

        if (!OperatingSystem.IsWindows()) return null;

        if (id.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            return Windows.ResolveGuid(id.EndsWith('\\') ? id : id + "\\");

        var serial = id.StartsWith("serial:", StringComparison.OrdinalIgnoreCase) ? id[7..] : id;
        if (serial.Length == 8 && serial.All(char.IsAsciiHexDigit))
        {
            foreach (var d in SafeGetDrives())
            {
                try
                {
                    if (d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable &&
                        string.Equals(Windows.GetSerial(d.RootDirectory.FullName), serial, StringComparison.OrdinalIgnoreCase))
                        return d.RootDirectory.FullName;
                }
                catch (IOException) { }
            }
        }
        return null;
    }

    private static DriveInfo[] SafeGetDrives()
    {
        try { return DriveInfo.GetDrives(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    [SupportedOSPlatform("windows")]
    private static class Windows
    {
        public static string? GetVolumeGuidPath(string mountPoint)
        {
            var sb = new StringBuilder(64);
            var mp = mountPoint.EndsWith('\\') ? mountPoint : mountPoint + "\\";
            return NativeMethods.GetVolumeNameForVolumeMountPoint(mp, sb, sb.Capacity) ? sb.ToString() : null;
        }

        public static string? GetSerial(string root)
        {
            var r = root.EndsWith('\\') ? root : root + "\\";
            return NativeMethods.GetVolumeInformation(r, null, 0, out var serial, out _, out _, null, 0)
                ? serial.ToString("X8") : null;
        }

        public static string? ResolveGuid(string guidPath)
        {
            var buffer = new char[1024];
            if (!NativeMethods.GetVolumePathNamesForVolumeName(guidPath, buffer, buffer.Length, out var len))
                return null; // not present (ERROR_FILE_NOT_FOUND / ERROR_INVALID_NAME) or buffer too small
            var names = new string(buffer, 0, Math.Max(0, len)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            // Prefer a drive-letter mount point; a volume without one is still reachable through its GUID path.
            var mount = names.FirstOrDefault(n => n.Length == 3 && n[1] == ':') ?? names.FirstOrDefault() ?? guidPath;
            return Directory.Exists(mount) ? mount : null;
        }

        /// <summary>IOCTL_STORAGE_QUERY_PROPERTY(StorageDeviceProperty) → STORAGE_DEVICE_DESCRIPTOR.BusType == BusTypeUsb.</summary>
        public static bool IsUsbBus(string root)
        {
            if (root.Length < 2 || root[1] != ':') return false;
            using var h = NativeMethods.CreateFile($@"\\.\{root[0]}:", 0, NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) return false;
            var query = new byte[12]; // STORAGE_PROPERTY_QUERY { PropertyId = 0, QueryType = 0, AdditionalParameters[1] }
            var output = new byte[1024];
            if (!NativeMethods.DeviceIoControl(h, NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY, query, query.Length, output, output.Length, out var returned, IntPtr.Zero)
                || returned < 32)
                return false;
            return BitConverter.ToInt32(output, 28) == NativeMethods.BusTypeUsb;
        }
    }
}
