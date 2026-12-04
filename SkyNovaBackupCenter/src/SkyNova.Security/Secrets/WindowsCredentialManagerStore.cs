using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SkyNova.Core.Abstractions;

namespace SkyNova.Security.Secrets;

/// <summary>
/// <see cref="ISecretStore"/> backed by the Windows Credential Manager (generic credentials, target "SkyNova:{ref}",
/// persisted per local machine for the current user profile). Note that credentials belong to the account that
/// writes them: the service account and an interactive admin do not share them. Values are limited to 1280 characters.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialManagerStore : ISecretStore
{
    /// <summary>Prefix of every target name written by this store.</summary>
    public const string TargetPrefix = "SkyNova:";

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxBlobBytes = 5 * 512;

    /// <inheritdoc />
    public Task SetAsync(string secretRef, string value, CancellationToken ct = default)
    {
        SecretRefs.Validate(secretRef);
        ArgumentNullException.ThrowIfNull(value);
        ct.ThrowIfCancellationRequested();
        var blob = Encoding.Unicode.GetBytes(value);
        if (blob.Length > MaxBlobBytes) throw new ArgumentException("Secret value is too long for the Windows Credential Manager.", nameof(value));

        var target = Marshal.StringToHGlobalUni(TargetPrefix + secretRef);
        var user = Marshal.StringToHGlobalUni("SkyNova");
        var blobPtr = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
        try
        {
            Marshal.Copy(blob, 0, blobPtr, blob.Length);
            var cred = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                UserName = user,
            };
            if (!CredWrite(ref cred, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "CredWrite failed.");
        }
        finally
        {
            ZeroAndFree(blobPtr, blob.Length);
            Array.Clear(blob);
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(user);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<string?> GetAsync(string secretRef, CancellationToken ct = default)
    {
        SecretRefs.Validate(secretRef);
        ct.ThrowIfCancellationRequested();
        if (!CredRead(TargetPrefix + secretRef, CredTypeGeneric, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound) return Task.FromResult<string?>(null);
            throw new Win32Exception(err, "CredRead failed.");
        }
        try
        {
            var cred = Marshal.PtrToStructure<NativeCredential>(ptr);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return Task.FromResult<string?>("");
            return Task.FromResult<string?>(Marshal.PtrToStringUni(cred.CredentialBlob, (int)cred.CredentialBlobSize / 2));
        }
        finally { CredFree(ptr); }
    }

    /// <inheritdoc />
    public Task DeleteAsync(string secretRef, CancellationToken ct = default)
    {
        SecretRefs.Validate(secretRef);
        ct.ThrowIfCancellationRequested();
        if (!CredDelete(TargetPrefix + secretRef, CredTypeGeneric, 0))
        {
            var err = Marshal.GetLastWin32Error();
            if (err != ErrorNotFound) throw new Win32Exception(err, "CredDelete failed.");
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListRefsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CredEnumerate(TargetPrefix + "*", 0, out var count, out var list))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound) return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            throw new Win32Exception(err, "CredEnumerate failed.");
        }
        try
        {
            var refs = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                var credPtr = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
                var target = Marshal.PtrToStringUni(cred.TargetName);
                if (target is not null && target.StartsWith(TargetPrefix, StringComparison.Ordinal))
                    refs.Add(target[TargetPrefix.Length..]);
            }
            refs.Sort(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<string>>(refs);
        }
        finally { CredFree(list); }
    }

    private static void ZeroAndFree(IntPtr ptr, int length)
    {
        for (var i = 0; i < length; i++) Marshal.WriteByte(ptr, i, 0);
        Marshal.FreeHGlobal(ptr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredEnumerate(string filter, uint flags, out int count, out IntPtr credentials);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);
}
