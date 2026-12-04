using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using SkyNova.Core.Abstractions;

namespace SkyNova.Security.DataProtection;

/// <summary>
/// Windows DPAPI protector. Defaults to <see cref="DataProtectionScope.LocalMachine"/> so the service (LocalSystem /
/// virtual account) and the admin UI on the same machine can both read the data, plus a fixed application entropy.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiDataProtector : IDataProtector
{
    /// <summary>Fixed application entropy (not a secret; it scopes the blobs to SkyNova).</summary>
    public static readonly byte[] DefaultEntropy = Encoding.UTF8.GetBytes("SkyNova.BackupCenter/DPAPI/v1");

    private readonly DataProtectionScope _scope;
    private readonly byte[] _entropy;

    /// <summary>Creates the protector.</summary>
    public DpapiDataProtector(DataProtectionScope scope = DataProtectionScope.LocalMachine, byte[]? entropy = null)
    {
        _scope = scope;
        _entropy = entropy ?? DefaultEntropy;
    }

    /// <inheritdoc />
    public byte[] Protect(ReadOnlySpan<byte> plaintext) => ProtectedData.Protect(plaintext.ToArray(), _entropy, _scope);

    /// <inheritdoc />
    public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => ProtectedData.Unprotect(protectedData.ToArray(), _entropy, _scope);
}
