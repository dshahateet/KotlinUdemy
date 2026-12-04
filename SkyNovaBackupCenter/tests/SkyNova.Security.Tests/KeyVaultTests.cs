using System.Security.Cryptography;
using System.Text.Json;
using SkyNova.Security.Keys;

namespace SkyNova.Security.Tests;

public class KeyVaultTests
{
    private const string Passphrase = "correct horse battery staple";

    [Fact]
    public async Task CreateKey_HasExpectedShape_AndPersistsInSecretStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new MemorySecretStore();
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var vault = new KeyVault(store, new FixedClock(now));
        var k = await vault.CreateKeyAsync("Primary", TestContext.Current.CancellationToken);
        Assert.Matches("^k-[0-9a-f]{12}$", k.Id);
        Assert.Matches("^[0-9a-f]{16}$", k.Fingerprint);
        Assert.Equal(now, k.CreatedUtc);
        var material = await vault.GetKeyMaterialAsync(k.Id, ct);
        Assert.NotNull(material);
        Assert.Equal(32, material!.Length);
        Assert.Equal(KeyVault.Fingerprint(material), k.Fingerprint);
        Assert.Single(store.Values);
        Assert.Equal(k, Assert.Single(await vault.ListKeysAsync(ct)));
        Assert.Null(await vault.GetKeyMaterialAsync("k-ffffffffffff", ct));
    }

    [Fact]
    public async Task RecoveryKit_RoundTrip_RestoresKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        var vault = new KeyVault(new MemorySecretStore());
        var a = await vault.CreateKeyAsync("A", TestContext.Current.CancellationToken);
        var b = await vault.CreateKeyAsync("B", TestContext.Current.CancellationToken);
        var aKey = await vault.GetKeyMaterialAsync(a.Id, ct);
        using var dir = new TempDir();
        var kit = dir.File("kit.json");
        await vault.ExportRecoveryKitAsync(kit, Passphrase, null, ct);

        var text = await File.ReadAllTextAsync(kit, ct);
        Assert.DoesNotContain(Convert.ToBase64String(aKey!), text);
        using (var doc = JsonDocument.Parse(text))
        {
            Assert.Equal(600_000, doc.RootElement.GetProperty("kdf").GetProperty("iterations").GetInt32());
            Assert.Equal(16, Convert.FromBase64String(doc.RootElement.GetProperty("kdf").GetProperty("salt").GetString()!).Length);
            Assert.Equal(2, doc.RootElement.GetProperty("keys").GetArrayLength());
            var first = doc.RootElement.GetProperty("keys")[0];
            foreach (var p in new[] { "id", "name", "fingerprint", "nonce", "ciphertext", "tag", "createdUtc" }) Assert.True(first.TryGetProperty(p, out _), p);
            Assert.False(first.TryGetProperty("key", out _));
        }

        var fresh = new KeyVault(new MemorySecretStore());
        var result = await fresh.ImportRecoveryKitAsync(kit, Passphrase, ct);
        Assert.Equal(2, result.Imported.Count);
        Assert.Empty(result.AlreadyPresent);
        Assert.Equal(aKey, await fresh.GetKeyMaterialAsync(a.Id, ct));
        Assert.Equal(b.Fingerprint, (await fresh.GetKeyInfoAsync(b.Id, ct))!.Fingerprint);

        // Re-import is idempotent.
        var again = await fresh.ImportRecoveryKitAsync(kit, Passphrase, ct);
        Assert.Empty(again.Imported);
        Assert.Equal(2, again.AlreadyPresent.Count);

        // Kit files are never overwritten.
        await Assert.ThrowsAsync<IOException>(() => vault.ExportRecoveryKitAsync(kit, Passphrase, null, ct));
    }

    [Fact]
    public async Task RecoveryKit_WrongPassphrase_IsRejected_AndNothingImported()
    {
        var ct = TestContext.Current.CancellationToken;
        var vault = new KeyVault(new MemorySecretStore());
        var k = await vault.CreateKeyAsync("A", TestContext.Current.CancellationToken);
        using var dir = new TempDir();
        var kit = dir.File("kit.json");
        await vault.ExportRecoveryKitAsync(kit, Passphrase, [k.Id], ct);

        var store = new MemorySecretStore();
        var fresh = new KeyVault(store);
        await Assert.ThrowsAsync<InvalidRecoveryPassphraseException>(() => fresh.ImportRecoveryKitAsync(kit, "wrong passphrase here", ct));
        Assert.Empty(store.Values);
    }

    [Fact]
    public async Task RecoveryKit_TamperedKey_IsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var vault = new KeyVault(new MemorySecretStore());
        var k = await vault.CreateKeyAsync("A", TestContext.Current.CancellationToken);
        using var dir = new TempDir();
        var kit = dir.File("kit.json");
        await vault.ExportRecoveryKitAsync(kit, Passphrase, null, ct);
        var text = await File.ReadAllTextAsync(kit, ct);
        var tampered = text.Replace(k.Fingerprint, "0000000000000000");
        await File.WriteAllTextAsync(kit, tampered, ct);
        await Assert.ThrowsAsync<InvalidRecoveryPassphraseException>(() => new KeyVault(new MemorySecretStore()).ImportRecoveryKitAsync(kit, Passphrase, ct));
    }

    [Fact]
    public async Task RecoveryKit_ConflictingKeyMaterial_IsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new MemorySecretStore();
        var vault = new KeyVault(store);
        var k = await vault.CreateKeyAsync("A", TestContext.Current.CancellationToken);
        using var dir = new TempDir();
        var kit = dir.File("kit.json");
        await vault.ExportRecoveryKitAsync(kit, Passphrase, null, ct);
        // Replace the stored key with different material under the same id.
        var record = JsonDocument.Parse(store.Values[KeyVault.SecretRefPrefix + k.Id]).RootElement;
        var other = RandomNumberGenerator.GetBytes(32);
        store.Values[KeyVault.SecretRefPrefix + k.Id] = JsonSerializer.Serialize(new
        {
            id = k.Id, name = "A", createdUtc = record.GetProperty("createdUtc").GetDateTimeOffset(),
            key = Convert.ToBase64String(other), fingerprint = KeyVault.Fingerprint(other),
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => vault.ImportRecoveryKitAsync(kit, Passphrase, ct));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("elevenchars")]
    [InlineData("aaaaaaaaaaaaaaaa")]
    [InlineData("            ")]
    public async Task RecoveryKit_WeakPassphrase_IsRejected(string passphrase)
    {
        var vault = new KeyVault(new MemorySecretStore());
        await vault.CreateKeyAsync("A", TestContext.Current.CancellationToken);
        using var dir = new TempDir();
        await Assert.ThrowsAsync<ArgumentException>(() => vault.ExportRecoveryKitAsync(dir.File("kit.json"), passphrase, null, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(dir.File("kit.json")));
    }
}
