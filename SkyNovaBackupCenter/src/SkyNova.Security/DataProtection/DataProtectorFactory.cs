using SkyNova.Core.Abstractions;

namespace SkyNova.Security.DataProtection;

/// <summary>Chooses the platform's default <see cref="IDataProtector"/>.</summary>
public static class DataProtectorFactory
{
    /// <summary>Name of the key file used by <see cref="AesKeyFileDataProtector"/> on non-Windows hosts.</summary>
    public const string KeyFileName = "protector.key";

    /// <summary>DPAPI (LocalMachine) on Windows; otherwise an AES-GCM key-file protector stored in <paramref name="dataDir"/>.</summary>
    public static IDataProtector CreateDefault(string dataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        if (OperatingSystem.IsWindows()) return new DpapiDataProtector();
        return new AesKeyFileDataProtector(Path.Combine(dataDir, KeyFileName));
    }
}
