using System.Security.Cryptography;
using SkyNova.Security.DataProtection;
using SkyNova.Security.Secrets;

namespace SkyNova.Security.Tests;

public class SecretStoreTests
{
    [Fact]
    public async Task FileSecretStore_PersistsAcrossInstances_AndProtectsValues()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var protector = DataProtectorFactory.CreateDefault(dir.Path);
        var r1 = SecretRefs.For("server", Guid.NewGuid(), "password");
        using (var store = new FileSecretStore(dir.Path, protector))
        {
            await store.SetAsync(r1, "P@ssw0rd-ÄÖÜ-😀", ct);
            await store.SetAsync("cloud:onedrive:refresh_token", "rt-123", ct);
            await store.SetAsync("cloud:onedrive:refresh_token", "rt-456", ct); // overwrite
        }

        var raw = await File.ReadAllTextAsync(Path.Combine(dir.Path, FileSecretStore.FileName), ct);
        Assert.DoesNotContain("P@ssw0rd", raw);
        Assert.DoesNotContain("rt-456", raw);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir.Path, FileSecretStore.FileName)));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir.Path, DataProtectorFactory.KeyFileName)));
        }

        using var reopened = new FileSecretStore(dir.Path, DataProtectorFactory.CreateDefault(dir.Path));
        Assert.Equal("P@ssw0rd-ÄÖÜ-😀", await reopened.GetAsync(r1, ct));
        Assert.Equal("rt-456", await reopened.GetAsync("cloud:onedrive:refresh_token", ct));
        Assert.Null(await reopened.GetAsync("missing", ct));
        Assert.Equal(2, (await reopened.ListRefsAsync(ct)).Count);

        await reopened.DeleteAsync(r1, ct);
        await reopened.DeleteAsync("missing", ct);
        Assert.Null(await reopened.GetAsync(r1, ct));
        Assert.Equal(["cloud:onedrive:refresh_token"], await reopened.ListRefsAsync(ct));
    }

    [Fact]
    public async Task FileSecretStore_EmptyStore_ListsNothing()
    {
        using var dir = new TempDir();
        using var store = new FileSecretStore(dir.Path, new AesKeyFileDataProtector(dir.File("k.key")));
        Assert.Empty(await store.ListRefsAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync("", "x", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FileSecretStore_ConcurrentWriters_DoNotLoseUpdates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        using var store = new FileSecretStore(dir.Path, new AesKeyFileDataProtector(dir.File("k.key")));
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => store.SetAsync($"s:{i}", $"v{i}", ct)));
        Assert.Equal(40, (await store.ListRefsAsync(ct)).Count);
        Assert.Equal("v17", await store.GetAsync("s:17", ct));
    }

    [Fact]
    public async Task FileSecretStore_SwappedEntries_AreRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        using var dir = new TempDir();
        var protector = new AesKeyFileDataProtector(dir.File("k.key"));
        using (var store = new FileSecretStore(dir.Path, protector))
        {
            await store.SetAsync("a", "alpha", ct);
            await store.SetAsync("b", "bravo", ct);
        }
        var path = Path.Combine(dir.Path, FileSecretStore.FileName);
        var doc = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
        var entries = doc["entries"]!;
        var a = entries["a"]!.GetValue<string>();
        entries["a"] = entries["b"]!.GetValue<string>();
        entries["b"] = a;
        await File.WriteAllTextAsync(path, doc.ToJsonString(), ct);
        using var reopened = new FileSecretStore(dir.Path, protector);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => reopened.GetAsync("a", ct));
    }

    [Fact]
    public void AesKeyFileProtector_RoundTrip_TamperAndWrongKey()
    {
        using var dir = new TempDir();
        var p1 = new AesKeyFileDataProtector(dir.File("one.key"));
        var data = Bytes.Random(1000);
        var blob = p1.Protect(data);
        Assert.Equal(data, p1.Unprotect(blob));
        Assert.Equal(data, new AesKeyFileDataProtector(dir.File("one.key")).Unprotect(blob)); // same key file
        Assert.Empty(p1.Unprotect(p1.Protect(ReadOnlySpan<byte>.Empty)));

        blob[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => p1.Unprotect(blob));
        var p2 = new AesKeyFileDataProtector(dir.File("two.key"));
        Assert.ThrowsAny<CryptographicException>(() => p2.Unprotect(p1.Protect(data)));
        Assert.ThrowsAny<CryptographicException>(() => p1.Unprotect(new byte[5]));
    }

    [Fact]
    public void DataProtectorFactory_PicksPlatformDefault()
    {
        using var dir = new TempDir();
        var p = DataProtectorFactory.CreateDefault(dir.Path);
        if (OperatingSystem.IsWindows()) Assert.IsType<DpapiDataProtector>(p);
        else Assert.IsType<AesKeyFileDataProtector>(p);
        var data = Bytes.Random(64);
        Assert.Equal(data, p.Unprotect(p.Protect(data)));
    }
}
