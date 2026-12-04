using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Engine;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;
using SkyNova.Security.Keys;
using SkyNova.Storage.Cloud;
using SkyNova.Storage.FileSystem;

namespace SkyNova.Backup.Service.Api;

/// <summary>Bridges the API to module-specific services (keys, USB, cloud, notification senders, configuration DR).</summary>
public sealed class ServiceIntegrations(
    EngineContext ctx, KeyVault vault, ICloudFolderBrowser cloudBrowser, IEnumerable<INotificationSender> senders,
    IUserRepository users, INotificationChannelRepository channels)
{
    public const string KeyExportMarkerSetting = "recovery-kit-exported";
    public const string ConfigBackupSetting = "config-backup";

    // ------------------------------------------------------------- keys

    public async Task<List<EncryptionKeyInfo>> GetKeysAsync()
    {
        var exported = await ctx.Settings.GetAsync<List<string>>(KeyExportMarkerSetting) ?? new();
        return (await vault.ListKeysAsync()).Select(k => new EncryptionKeyInfo
        {
            KeyId = k.Id, Name = k.Name, CreatedUtc = k.CreatedUtc, Fingerprint = k.Fingerprint, RecoveryKitExported = exported.Contains(k.Id),
        }).ToList();
    }

    public async Task<EncryptionKeyInfo> CreateKeyAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Key name is required.");
        var k = await vault.CreateKeyAsync(name.Trim());
        return new EncryptionKeyInfo { KeyId = k.Id, Name = k.Name, CreatedUtc = k.CreatedUtc, Fingerprint = k.Fingerprint };
    }

    public async Task ExportRecoveryKitAsync(string filePath, string passphrase)
    {
        ValidateExportPath(filePath);
        SkyNova.Security.Policy.PasswordPolicy.EnsureValid(passphrase);
        await vault.ExportRecoveryKitAsync(filePath, passphrase);
        var ids = (await vault.ListKeysAsync()).Select(k => k.Id).ToList();
        await ctx.Settings.SetAsync(KeyExportMarkerSetting, ids);
    }

    public async Task<int> ImportRecoveryKitAsync(string filePath, string passphrase)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("Recovery kit not found.", filePath);
        var r = await vault.ImportRecoveryKitAsync(filePath, passphrase);
        return r.Imported.Count;
    }

    private static void ValidateExportPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath)) throw new ArgumentException("Choose an absolute file path.");
        if (File.Exists(filePath)) throw new IOException("The file already exists. Choose a new file name (existing files are never overwritten).");
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    // ------------------------------------------------------------- USB / cloud

    public List<UsbVolume> GetUsbVolumes() =>
        UsbVolumeEnumerator.GetVolumes().Select(v => new UsbVolume
        {
            VolumeId = v.VolumeId, DriveLetter = v.DriveLetter, Label = v.Label, FileSystem = v.FileSystem,
            TotalBytes = v.TotalBytes, FreeBytes = v.FreeBytes, IsRemovable = v.IsRemovable,
        }).ToList();

    public async Task<List<CloudFolder>> BrowseCloudFoldersAsync(Guid accountId, string? parentId)
    {
        var account = await ctx.Destinations.GetCloudAccountAsync(accountId) ?? throw new InvalidOperationException("Cloud account not found.");
        var folders = await cloudBrowser.ListFoldersAsync(account, parentId, null, CancellationToken.None);
        return folders.Select(f => new CloudFolder { Id = f.Id, Name = f.Name, Path = f.Path }).ToList();
    }

    // ------------------------------------------------------------- notifications

    public async Task SendDirectAsync(NotificationChannel channel, NotificationMessage message)
    {
        var sender = senders.FirstOrDefault(s => s.Kind == channel.Kind) ?? throw new InvalidOperationException($"No sender for {channel.Kind}.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await sender.SendAsync(channel, message, cts.Token);
    }

    // ------------------------------------------------------------- configuration export / import

    /// <summary>
    /// Exported configuration: everything needed to rebuild a Backup Center on a new machine. Secrets (SQL logins, share
    /// credentials, OAuth refresh tokens, notification secrets) are included because the whole file is encrypted with the
    /// operator's passphrase (PBKDF2-SHA256 600k + AES-256-GCM). Archive encryption keys are NOT included – they travel only
    /// in the separate recovery kit, so one leaked file never exposes both access and data keys.
    /// </summary>
    public sealed class ConfigurationPackage
    {
        public int Version { get; set; } = 1;
        public string Product { get; set; } = "SkyNova Backup Center";
        public DateTimeOffset ExportedUtc { get; set; }
        public string ExportedFrom { get; set; } = "";
        public List<SqlServerRegistration> Servers { get; set; } = new();
        public List<DatabaseSettings> DatabaseSettings { get; set; } = new();
        public List<BackupPlan> Plans { get; set; } = new();
        public List<StorageDestination> Destinations { get; set; } = new();
        public List<CloudAccount> CloudAccounts { get; set; } = new();
        public List<NotificationChannel> NotificationChannels { get; set; } = new();
        public List<AppUser> Users { get; set; } = new();
        public EngineSettings? Engine { get; set; }
        public RestoreTestSettings? RestoreTest { get; set; }
        public Dictionary<string, string> Secrets { get; set; } = new();
    }

    private const string Magic = "SKYNOVA-CONFIG-1";
    private const int Iterations = 600_000;

    public async Task ExportConfigurationAsync(string filePath, string passphrase)
    {
        ValidateExportPath(filePath);
        SkyNova.Security.Policy.PasswordPolicy.EnsureValid(passphrase);
        var pkg = new ConfigurationPackage
        {
            ExportedUtc = DateTimeOffset.UtcNow, ExportedFrom = Environment.MachineName,
            Servers = (await ctx.Servers.GetAllAsync()).ToList(),
            DatabaseSettings = (await ctx.Servers.GetDatabaseSettingsAsync()).ToList(),
            Plans = (await ctx.Plans.GetAllAsync()).ToList(),
            Destinations = (await ctx.Destinations.GetAllAsync()).ToList(),
            CloudAccounts = (await ctx.Destinations.GetCloudAccountsAsync()).ToList(),
            NotificationChannels = (await channels.GetAllAsync()).ToList(),
            Users = (await users.GetAllAsync()).ToList(),
            Engine = await ctx.GetEngineSettingsAsync(),
            RestoreTest = await ctx.Settings.GetAsync<RestoreTestSettings>(RestoreTestSettings.Key),
        };
        foreach (var r in await ctx.Secrets.ListRefsAsync())
        {
            if (r.StartsWith(KeyVault.SecretRefPrefix, StringComparison.Ordinal) || r.StartsWith("temp:") || r.StartsWith("transfer:")) continue;
            if (await ctx.Secrets.GetAsync(r) is { } v) pkg.Secrets[r] = v;
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(pkg, IpcJson.Options);
        try
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, Iterations, HashAlgorithmName.SHA256, 32);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using (var gcm = new AesGcm(key, 16)) gcm.Encrypt(nonce, plain, cipher, tag, Encoding.ASCII.GetBytes(Magic));
            CryptographicOperations.ZeroMemory(key);
            var envelope = new { format = Magic, iterations = Iterations, salt = Convert.ToBase64String(salt), nonce = Convert.ToBase64String(nonce), tag = Convert.ToBase64String(tag), data = Convert.ToBase64String(cipher) };
            var tmp = filePath + ".part";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(envelope));
            File.Move(tmp, filePath, overwrite: false);
            await ctx.Settings.SetAsync(ConfigBackupSetting, DateTimeOffset.UtcNow);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>
    /// Imports a configuration package. Safety: existing items with the same id are updated, nothing is deleted, and every
    /// imported plan is DISABLED and its retention approval cleared, so nothing runs (or deletes) until an administrator
    /// reviews and enables it on this machine.
    /// </summary>
    public async Task ImportConfigurationAsync(string filePath, string passphrase)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("Configuration file not found.", filePath);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(filePath));
        var root = doc.RootElement;
        if (root.GetProperty("format").GetString() != Magic) throw new InvalidDataException("Not a SkyNova configuration export.");
        var iterations = root.GetProperty("iterations").GetInt32();
        if (iterations is < 100_000 or > 10_000_000) throw new InvalidDataException("Invalid key-derivation parameters.");
        var salt = Convert.FromBase64String(root.GetProperty("salt").GetString()!);
        var nonce = Convert.FromBase64String(root.GetProperty("nonce").GetString()!);
        var tag = Convert.FromBase64String(root.GetProperty("tag").GetString()!);
        var cipher = Convert.FromBase64String(root.GetProperty("data").GetString()!);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, 32);
        var plain = new byte[cipher.Length];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, cipher, tag, plain, Encoding.ASCII.GetBytes(Magic));
        }
        catch (CryptographicException) { throw new UnauthorizedAccessException("Wrong passphrase or the file was modified."); }
        finally { CryptographicOperations.ZeroMemory(key); }

        try
        {
            var pkg = JsonSerializer.Deserialize<ConfigurationPackage>(plain, IpcJson.Options) ?? throw new InvalidDataException("Empty package.");
            foreach (var (k, v) in pkg.Secrets) await ctx.Secrets.SetAsync(k, v);
            foreach (var s in pkg.Servers) await ctx.Servers.UpsertAsync(s);
            foreach (var s in pkg.DatabaseSettings) await ctx.Servers.UpsertDatabaseSettingsAsync(s);
            foreach (var a in pkg.CloudAccounts) await ctx.Destinations.UpsertCloudAccountAsync(a);
            foreach (var d in pkg.Destinations) await ctx.Destinations.UpsertAsync(d);
            foreach (var c in pkg.NotificationChannels) await channels.UpsertAsync(c);
            foreach (var u in pkg.Users) await users.UpsertAsync(u);
            foreach (var p in pkg.Plans)
            {
                p.Enabled = false;
                p.Retention.ApprovedUtc = null; p.Retention.ApprovedBy = null;
                p.LastEvaluatedUtc = DateTimeOffset.UtcNow;
                await ctx.Plans.UpsertAsync(p);
            }
            if (pkg.Engine is { } e)
            {
                // Paths of the old machine may not exist here: keep the local staging folder.
                e.StagingFolder = (await ctx.GetEngineSettingsAsync()).StagingFolder;
                await ctx.Settings.SetAsync(EngineSettings.Key, e);
                ctx.Limits.Apply(e);
            }
            if (pkg.RestoreTest is { } rt) { rt.Enabled = false; await ctx.Settings.SetAsync(RestoreTestSettings.Key, rt); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
