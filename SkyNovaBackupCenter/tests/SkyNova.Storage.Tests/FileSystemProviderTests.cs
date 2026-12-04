using System.Diagnostics;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Storage.FileSystem;

namespace SkyNova.Storage.Tests;

public sealed class LocalStorageProviderTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly LocalStorageProvider _provider = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private StorageDestination Dest(int kbps = 0) => new()
    {
        Name = "local", Kind = DestinationKind.Local, RootPath = _tmp.Combine("dest"), MinimumFreeBytes = 0, MaxBandwidthKBps = kbps,
    };

    public void Dispose() => _tmp.Dispose();

    [Fact]
    public async Task Upload_Verify_List_Delete_RoundTrip()
    {
        var src = TestData.WriteFile(_tmp.Combine("db.bak"), 3 * 1024 * 1024 + 123);
        var states = new List<string?>();
        var dest = Dest();

        var result = await _provider.UploadAsync(dest, src, "Server1/Db1", "db_full.bak", null, TestData.Capture(states), null, Ct);

        Assert.Equal("Server1/Db1/db_full.bak", result.Remote.Path);
        Assert.Equal(new FileInfo(src).Length, result.Size);
        Assert.Equal(TestData.Sha256File(src), result.ProviderChecksum);
        Assert.Equal("sha256", result.ProviderChecksumAlgorithm);
        Assert.NotNull(states[0]);
        Assert.Null(states[^1]);
        var final = _tmp.Combine("dest", "Server1", "Db1", "db_full.bak");
        Assert.True(File.Exists(final));
        Assert.False(File.Exists(final + ".part"));

        var verify = await _provider.VerifyAsync(dest, result.Remote, result.Size, TestData.Sha256File(src), false, Ct);
        Assert.True(verify.Success, verify.Detail);
        Assert.Equal("sha256", verify.Method);

        var bad = await _provider.VerifyAsync(dest, result.Remote, result.Size, new string('0', 64), false, Ct);
        Assert.False(bad.Success);
        var wrongSize = await _provider.VerifyAsync(dest, result.Remote, result.Size + 1, TestData.Sha256File(src), false, Ct);
        Assert.False(wrongSize.Success);

        var listed = new List<RemoteFileInfo>();
        await foreach (var f in _provider.ListAsync(dest, ".bak", Ct)) listed.Add(f);
        Assert.Single(listed);
        Assert.Equal("Server1/Db1/db_full.bak", listed[0].Ref.Path);

        var download = _tmp.Combine("restored.bak");
        await _provider.DownloadAsync(dest, result.Remote, download, null, Ct);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(download));

        await _provider.DeleteAsync(dest, result.Remote, Ct);
        Assert.False(File.Exists(final));
        Assert.True(Directory.Exists(_tmp.Combine("dest", "Server1", "Db1")));
    }

    [Fact]
    public async Task Upload_NeverOverwritesExistingFile()
    {
        var src = TestData.WriteFile(_tmp.Combine("a.bak"), 10_000, seed: 1);
        var src2 = TestData.WriteFile(_tmp.Combine("b.bak"), 10_000, seed: 2);
        var dest = Dest();
        await _provider.UploadAsync(dest, src, "x", "f.bak", null, _ => Task.CompletedTask, null, Ct);

        await Assert.ThrowsAsync<DestinationFileExistsException>(() =>
            _provider.UploadAsync(dest, src2, "x", "f.bak", null, _ => Task.CompletedTask, null, Ct));
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(_tmp.Combine("dest", "x", "f.bak")));
    }

    [Fact]
    public async Task Upload_ResumesFromExistingPartialFile()
    {
        var data = TestData.Bytes(3 * 1024 * 1024 + 7);
        var src = _tmp.Combine("src.bak");
        File.WriteAllBytes(src, data);
        var dest = Dest();
        Directory.CreateDirectory(_tmp.Combine("dest", "f"));
        var part = _tmp.Combine("dest", "f", "x.bak.part");
        File.WriteAllBytes(part, data[..(1024 * 1024 + 5)]);
        var state = ResumeState.For("file", "f/x.bak", new FileInfo(src)).Serialize();

        var progress = new SyncProgress(_ => { });
        var result = await _provider.UploadAsync(dest, src, "f", "x.bak", state, _ => Task.CompletedTask, progress, Ct);

        Assert.Equal(1024 * 1024 + 5, progress.Reports[0]); // continued from the partial length
        Assert.Equal(data, File.ReadAllBytes(_tmp.Combine("dest", "f", "x.bak")));
        Assert.Equal(TestData.Sha256(data), result.ProviderChecksum);
    }

    [Fact]
    public async Task Upload_RestartsWhenPartialDoesNotMatchSource()
    {
        var data = TestData.Bytes(2 * 1024 * 1024);
        var src = _tmp.Combine("src.bak");
        File.WriteAllBytes(src, data);
        Directory.CreateDirectory(_tmp.Combine("dest", "f"));
        File.WriteAllBytes(_tmp.Combine("dest", "f", "x.bak.part"), TestData.Bytes(500_000, seed: 99));
        var state = ResumeState.For("file", "f/x.bak", new FileInfo(src)).Serialize();

        var progress = new SyncProgress(_ => { });
        var result = await _provider.UploadAsync(Dest(), src, "f", "x.bak", state, _ => Task.CompletedTask, progress, Ct);

        Assert.Equal(0, progress.Reports[0]);
        Assert.Equal(data, File.ReadAllBytes(_tmp.Combine("dest", "f", "x.bak")));
        Assert.Equal(TestData.Sha256(data), result.ProviderChecksum);
    }

    [Fact]
    public async Task Cancellation_LeavesPartFile_AndResumeCompletes()
    {
        var data = TestData.Bytes(6 * 1024 * 1024 + 1);
        var src = _tmp.Combine("src.bak");
        File.WriteAllBytes(src, data);
        var dest = Dest();
        string? saved = null;
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p >= 2 * 1024 * 1024) cts.Cancel(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _provider.UploadAsync(dest, src, "", "x.bak", null, s => { saved = s; return Task.CompletedTask; }, progress, cts.Token));

        var part = _tmp.Combine("dest", "x.bak.part");
        Assert.True(File.Exists(part));
        Assert.False(File.Exists(_tmp.Combine("dest", "x.bak")));
        Assert.NotNull(saved);
        var partLength = new FileInfo(part).Length;
        Assert.InRange(partLength, 1, data.Length - 1);

        var progress2 = new SyncProgress(_ => { });
        await _provider.UploadAsync(dest, src, "", "x.bak", saved, s => { saved = s; return Task.CompletedTask; }, progress2, Ct);
        Assert.Equal(partLength, progress2.Reports[0]);
        Assert.Null(saved);
        Assert.False(File.Exists(part));
        Assert.Equal(data, File.ReadAllBytes(_tmp.Combine("dest", "x.bak")));
    }

    [Fact]
    public async Task Throttling_IsRoughlyRespected()
    {
        var src = TestData.WriteFile(_tmp.Combine("src.bak"), 1024 * 1024);
        var sw = Stopwatch.StartNew();
        await _provider.UploadAsync(Dest(kbps: 512), src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);
        sw.Stop();
        // 1 MiB at 512 KiB/s ≈ 2 s minus a 0.2 s burst allowance.
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.5, 15);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/../../b")]
    [InlineData("/rooted")]
    [InlineData("\\rooted")]
    [InlineData("C:\\temp")]
    [InlineData("a/./b")]
    [InlineData("a/b:c")]
    [InlineData("a/CON")]
    public async Task PathTraversal_IsRejected(string relativeFolder)
    {
        var src = TestData.WriteFile(_tmp.Combine("src.bak"), 100);
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _provider.UploadAsync(Dest(), src, relativeFolder, "x.bak", null, _ => Task.CompletedTask, null, Ct));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b.bak")]
    [InlineData("..\\b.bak")]
    public async Task InvalidFileName_IsRejected(string fileName)
    {
        var src = TestData.WriteFile(_tmp.Combine("src.bak"), 100);
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            _provider.UploadAsync(Dest(), src, "", fileName, null, _ => Task.CompletedTask, null, Ct));
    }

    [Fact]
    public async Task RemoteRefOutsideRoot_IsRejected()
    {
        var dest = Dest();
        Directory.CreateDirectory(dest.RootPath!);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _provider.DeleteAsync(dest, new RemoteRef("../../etc/passwd"), Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _provider.DeleteAsync(dest, new RemoteRef(_tmp.Combine("src.bak")), Ct));
    }

    [Fact]
    public async Task Delete_RefusesDirectories()
    {
        var dest = Dest();
        Directory.CreateDirectory(_tmp.Combine("dest", "folder"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.DeleteAsync(dest, new RemoteRef("folder"), Ct));
        Assert.True(Directory.Exists(_tmp.Combine("dest", "folder")));
    }

    [Fact]
    public async Task List_SkipsPartFiles_AndFiltersBySuffix()
    {
        var dest = Dest();
        Directory.CreateDirectory(_tmp.Combine("dest", "a", "b"));
        File.WriteAllText(_tmp.Combine("dest", "a", "one.bak"), "1");
        File.WriteAllText(_tmp.Combine("dest", "a", "b", "two.BAK"), "2");
        File.WriteAllText(_tmp.Combine("dest", "a", "b", "three.bak.part"), "3");
        File.WriteAllText(_tmp.Combine("dest", "a", "four.txt"), "4");
        var names = new List<string>();
        await foreach (var f in _provider.ListAsync(dest, ".bak", Ct)) names.Add(f.Ref.Path);
        names.Sort(StringComparer.Ordinal);
        Assert.Equal(["a/b/two.BAK", "a/one.bak"], names);
    }

    [Fact]
    public async Task TestAsync_ReportsWritableAndSpace()
    {
        var result = await _provider.TestAsync(Dest(), Ct);
        Assert.True(result.Success, result.Summary);
        Assert.NotNull(result.Space);
        Assert.True(result.Space!.Available);
        Assert.True(result.Space.FreeBytes > 0);
        Assert.Empty(Directory.GetFiles(_tmp.Combine("dest")));
    }

    [Fact]
    public async Task TestAsync_WarnsWhenBelowMinimumFreeSpace()
    {
        var dest = Dest();
        dest.MinimumFreeBytes = long.MaxValue;
        var result = await _provider.TestAsync(dest, Ct);
        Assert.Contains("below the configured minimum", result.Summary);
    }

    [Fact]
    public async Task GetSpace_ReturnsFreeSpace()
    {
        var space = await _provider.GetSpaceAsync(Dest(), Ct);
        Assert.True(space.Available);
        Assert.True(space.TotalBytes > 0);
    }
}

public sealed class UsbStorageProviderTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() => _tmp.Dispose();

    [Fact]
    public async Task UnknownVolume_ThrowsDeviceNotAvailable()
    {
        var provider = new UsbStorageProvider();
        var dest = new StorageDestination
        {
            Kind = DestinationKind.Usb, Name = "Offsite", VolumeLabel = "OFFSITE-1",
            VolumeId = @"\\?\Volume{00000000-0000-0000-0000-000000000000}\", RootPath = "Backups",
        };
        var src = TestData.WriteFile(_tmp.Combine("src.bak"), 100);

        var ex = await Assert.ThrowsAsync<DeviceNotAvailableException>(() =>
            provider.UploadAsync(dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct));
        Assert.Equal("USB disk 'OFFSITE-1' is not connected", ex.Message);
        await Assert.ThrowsAsync<DeviceNotAvailableException>(() => provider.GetSpaceAsync(dest, Ct));
        var test = await provider.TestAsync(dest, Ct);
        Assert.False(test.Success);
    }

    [Fact]
    public async Task PathVolumeId_UploadsRelativeToVolumeRoot()
    {
        var mount = _tmp.Combine("usb");
        Directory.CreateDirectory(mount);
        var provider = new UsbStorageProvider();
        var dest = new StorageDestination { Kind = DestinationKind.Usb, VolumeId = "path:" + mount, RootPath = "SkyNova", MinimumFreeBytes = 0 };
        var src = TestData.WriteFile(_tmp.Combine("src.bak"), 50_000);

        var r = await provider.UploadAsync(dest, src, "srv/db", "x.bak", null, _ => Task.CompletedTask, null, Ct);

        Assert.Equal("srv/db/x.bak", r.Remote.Path);
        Assert.True(File.Exists(Path.Combine(mount, "SkyNova", "srv", "db", "x.bak")));
        Assert.True((await provider.VerifyAsync(dest, r.Remote, r.Size, TestData.Sha256File(src), false, Ct)).Success);
    }

    [Fact]
    public async Task VolumeDisappearingMidTransfer_ThrowsDeviceNotAvailable()
    {
        var mount = _tmp.Combine("usb");
        Directory.CreateDirectory(mount);
        var locator = new SwitchableLocator(mount);
        var provider = new UsbStorageProvider(locator);
        var dest = new StorageDestination { Kind = DestinationKind.Usb, VolumeId = "fake", VolumeLabel = "USB1" };
        var src = TestData.WriteFile(_tmp.Combine("src.bak"), 3 * 1024 * 1024);
        var progress = new SyncProgress(p =>
        {
            if (p > 0 && locator.Present)
            {
                locator.Present = false;
                Directory.Delete(mount, recursive: true); // simulate the disk being pulled
            }
        });

        await Assert.ThrowsAsync<DeviceNotAvailableException>(() =>
            provider.UploadAsync(dest, src, "a", "x.bak", null, _ => Task.CompletedTask, progress, Ct));
    }

    [Fact]
    public void Enumerator_ReturnsVolumesWithIds()
    {
        var volumes = UsbVolumeEnumerator.GetVolumes();
        Assert.All(volumes, v => Assert.False(string.IsNullOrEmpty(v.VolumeId)));
        if (!OperatingSystem.IsWindows())
            Assert.All(volumes, v => Assert.StartsWith("path:", v.VolumeId));
        foreach (var v in volumes.Take(3))
            Assert.NotNull(UsbVolumeEnumerator.Instance.TryGetMountRoot(v.VolumeId));
    }

    private sealed class SwitchableLocator(string mount) : IUsbVolumeLocator
    {
        public bool Present { get; set; } = true;
        public string? TryGetMountRoot(string volumeId) => Present ? mount : null;
    }
}

public sealed class NetworkStorageProviderTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;
    public void Dispose() => _tmp.Dispose();

    [Theory]
    [InlineData(@"Z:\Backups")]
    [InlineData("z:/backups")]
    public void MappedDriveLetters_AreRejected(string path)
    {
        var ex = Assert.Throws<ArgumentException>(() => NetworkPath.GetShareRoot(path));
        Assert.Contains("drive letter", ex.Message);
    }

    [Theory]
    [InlineData(@"\\fs01\backups\sql", @"\\fs01\backups")]
    [InlineData(@"\\fs01.corp.local\b$", @"\\fs01.corp.local\b$")]
    [InlineData("//fs01/backups/a/b", @"\\fs01\backups")]
    [InlineData(@"\\?\UNC\fs01\share\x", @"\\fs01\share")]
    public void UncPaths_YieldShareRoot(string path, string expected) => Assert.Equal(expected, NetworkPath.GetShareRoot(path));

    [Theory]
    [InlineData(@"\\fs01")]
    [InlineData("backups")]
    [InlineData(@"\\fs01\share\..\other")]
    [InlineData(@"\\?\C:\x")]
    public void InvalidNetworkPaths_AreRejected(string path) => Assert.Throws<ArgumentException>(() => NetworkPath.GetShareRoot(path));

    [Fact]
    public void ErrorCodes_MapToActionableMessages()
    {
        Assert.Contains("only one set of credentials", NetworkPath.DescribeError(1219, @"\\fs\s", "CORP\\svc"));
        Assert.Contains("bad password", NetworkPath.DescribeError(1326, @"\\fs\s", "CORP\\svc"));
        Assert.Contains("not found", NetworkPath.DescribeError(53, @"\\fs\s", null));
        Assert.Contains("1311", "1311 " + NetworkPath.DescribeError(1311, @"\\fs\s", null));
    }

    [Fact]
    public async Task Credentials_AreUsedToConnect_AndPasswordNeverLeaksIntoErrors()
    {
        var secrets = new FakeSecretStore();
        await secrets.SetAsync("net-pw", "S3cret!", Ct);
        var connector = new RecordingConnector();
        var provider = new NetworkStorageProvider(secrets, connector, null, TestData.FastRetry, allowNonUncForTests: true);
        var dest = new StorageDestination
        {
            Kind = DestinationKind.Network, RootPath = _tmp.Combine("share"), NetworkUsername = "CORP\\svc", CredentialSecretRef = "net-pw", MinimumFreeBytes = 0,
        };
        var src = TestData.WriteFile(_tmp.Combine("src.bak"), 10_000);

        await provider.UploadAsync(dest, src, "d", "x.bak", null, _ => Task.CompletedTask, null, Ct);
        Assert.Contains(connector.Calls, c => c is { User: "CORP\\svc", Password: "S3cret!", Force: false });

        connector.FailWith = new NetworkShareException(NetworkPath.DescribeError(1326, @"\\fs\s", "CORP\\svc"), 1326);
        var test = await provider.TestAsync(dest, Ct);
        Assert.False(test.Success);
        Assert.DoesNotContain("S3cret!", test.Summary);
    }

    private sealed class RecordingConnector : INetworkShareConnector
    {
        public List<(string Share, string? User, string? Password, bool Force)> Calls { get; } = new();
        public Exception? FailWith { get; set; }
        public Task ConnectAsync(string shareRoot, string? userName, string? password, bool force, CancellationToken ct)
        {
            Calls.Add((shareRoot, userName, password, force));
            return FailWith is null ? Task.CompletedTask : Task.FromException(FailWith);
        }
    }
}
