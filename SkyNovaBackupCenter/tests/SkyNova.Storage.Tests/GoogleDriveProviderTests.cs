using System.Net;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Storage.Cloud;
using SkyNova.Storage.Cloud.Google;

namespace SkyNova.Storage.Tests;

public sealed class GoogleDriveProviderTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly FakeGoogleDrive _drive = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly CloudAccount _account;
    private readonly StorageDestination _dest;
    private readonly GoogleDriveStorageProvider _provider;
    private readonly FakeGoogleDrive.Item _root;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public GoogleDriveProviderTests()
    {
        _account = new CloudAccount { Provider = DestinationKind.GoogleDrive, DisplayName = "Backup GDrive", ClientId = "cid", ClientSecretRef = "g-cs", TokenSecretRef = "g-rt" };
        _secrets.Values["g-rt"] = "google-refresh";
        _secrets.Values["g-cs"] = "client-secret";
        _root = _drive.AddFolder("SkyNova", "root");
        _dest = new StorageDestination { Kind = DestinationKind.GoogleDrive, Name = "gdrive", CloudAccountId = _account.Id, RemoteFolderId = _root.Id };
        var factory = new FakeHttpClientFactory(_drive);
        var tokens = new GoogleTokenProvider(factory, _secrets, retry: TestData.FastRetry);
        _provider = new GoogleDriveStorageProvider(factory, tokens, new FakeAccounts(_account), TestData.FastOptions);
    }

    public void Dispose() => _tmp.Dispose();

    private (string Path, byte[] Data) Source(int size = 700_000, int seed = 3)
    {
        var data = TestData.Bytes(size, seed);
        var path = _tmp.Combine($"src-{seed}.bak");
        File.WriteAllBytes(path, data);
        return (path, data);
    }

    [Fact]
    public async Task ResumableUpload_InChunks_CreatesFolderChain_AndVerifies()
    {
        var (src, data) = Source();
        var states = new List<string?>();
        var result = await _provider.UploadAsync(_dest, src, "srv/db's", "full.bak", null, TestData.Capture(states), null, Ct);

        var file = _drive.Items[result.Remote.Id!];
        Assert.Equal(data, file.Data);
        Assert.Equal("srv/db's/full.bak", result.Remote.Path);
        Assert.Equal("md5", result.ProviderChecksumAlgorithm);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data)), result.ProviderChecksum);
        Assert.Equal(3, _drive.ChunkRanges.Count); // 256 KiB chunks
        Assert.All(_drive.ChunkRanges.SkipLast(1), r => Assert.Equal(0, (r.To - r.From + 1) % (256 * 1024)));

        var dbFolder = _drive.Items[file.Parent];
        Assert.Equal("db's", dbFolder.Name);
        Assert.Equal("srv", _drive.Items[dbFolder.Parent].Name);
        Assert.Equal(_root.Id, _drive.Items[dbFolder.Parent].Parent);

        Assert.Contains("session", states[0]);
        Assert.Null(states[^1]);

        var verify = await _provider.VerifyAsync(_dest, result.Remote, data.Length, TestData.Sha256(data), false, Ct);
        Assert.True(verify.Success, verify.Detail);
        Assert.Equal("provider-sha256", verify.Method);

        // Second upload of the same name reuses the folders and does not overwrite.
        await Assert.ThrowsAsync<DestinationFileExistsException>(() =>
            _provider.UploadAsync(_dest, src, "srv/db's", "full.bak", null, _ => Task.CompletedTask, null, Ct));
        Assert.Single(_drive.Items.Values, i => i.Name == "srv");
    }

    [Fact]
    public async Task Transient503MidUpload_QueriesStatusAndResumes()
    {
        var (src, data) = Source();
        var failed = false;
        _drive.Intercept = (req, _) =>
        {
            if (!failed && req.Method == HttpMethod.Put && req.Content?.Headers.ContentRange?.From == 256 * 1024)
            {
                failed = true;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return null;
        };

        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);

        Assert.True(failed);
        Assert.Equal(data, _drive.Items[result.Remote.Id!].Data);
        Assert.Equal(1, _drive.StatusQueries); // "Content-Range: bytes */total" status query after the 503
        Assert.Single(_drive.CompletedSessions);
    }

    [Fact]
    public async Task CancelledUpload_ResumesFromSavedSession()
    {
        var (src, data) = Source(1_000_000);
        string? saved = null;
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p >= 256 * 1024) cts.Cancel(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _provider.UploadAsync(_dest, src, "a", "x.bak", null, s => { saved = s; return Task.CompletedTask; }, progress, cts.Token));
        Assert.NotNull(saved);
        var chunksBefore = _drive.ChunkRanges.Count;

        var result = await _provider.UploadAsync(_dest, src, "a", "x.bak", saved, s => { saved = s; return Task.CompletedTask; }, null, Ct);

        Assert.Equal(data, _drive.Items[result.Remote.Id!].Data);
        Assert.Equal(256 * 1024, _drive.ChunkRanges[chunksBefore].From); // continued, not restarted
        Assert.Equal(1, _drive.StatusQueries);
        Assert.Single(_drive.CompletedSessions);
        Assert.Null(saved);
    }

    [Fact]
    public async Task ExpiredSession404_RestartsWithNewSession()
    {
        var (src, data) = Source();
        _drive.Intercept = (req, _) =>
        {
            if (!_expiredOnce && req.Method == HttpMethod.Put && req.Content?.Headers.ContentRange?.From == 256 * 1024)
            {
                _expiredOnce = true;
                foreach (var s in _drive.Sessions.Values) s.Expired = true;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return null;
        };
        var states = new List<string?>();

        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, TestData.Capture(states), null, Ct);

        Assert.True(_expiredOnce);
        Assert.Equal(data, _drive.Items[result.Remote.Id!].Data);
        Assert.Equal(2, _drive.Log.Count(l => l.StartsWith("POST /upload/drive/v3/files?uploadType=resumable", StringComparison.Ordinal)));
        Assert.Equal(2, states.Count(s => s is not null && s.Contains("session")));
    }

    private bool _expiredOnce;

    [Fact]
    public async Task AccessToken_IsCached_AndRefreshedAfter401()
    {
        var space = await _provider.GetSpaceAsync(_dest, Ct);
        Assert.Equal(16106127360, space.TotalBytes);
        await _provider.GetSpaceAsync(_dest, Ct);
        Assert.Equal(1, _drive.TokenCalls); // cached

        _drive.ValidTokens.Clear(); // server-side revocation of the access token
        await _provider.GetSpaceAsync(_dest, Ct);
        Assert.Equal(2, _drive.TokenCalls);
    }

    [Fact]
    public async Task InvalidGrant_ThrowsCloudAuthExpired()
    {
        _drive.TokenError = "invalid_grant";
        var (src, _) = Source(1000);
        var ex = await Assert.ThrowsAsync<CloudAuthExpiredException>(() =>
            _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct));
        Assert.Equal(_account.Id, ex.AccountId);
        Assert.Contains("Re-authorize", ex.Message);
        Assert.DoesNotContain("google-refresh", ex.Message);
        var test = await _provider.TestAsync(_dest, Ct);
        Assert.False(test.Success);
    }

    [Fact]
    public async Task Verify_DetectsChecksumMismatch()
    {
        var (src, data) = Source(5000);
        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);
        _drive.Items[result.Remote.Id!].Sha256Override = new string('a', 64);

        var verify = await _provider.VerifyAsync(_dest, result.Remote, data.Length, TestData.Sha256(data), false, Ct);
        Assert.False(verify.Success);

        var sizeMismatch = await _provider.VerifyAsync(_dest, result.Remote, data.Length + 1, TestData.Sha256(data), false, Ct);
        Assert.False(sizeMismatch.Success);
    }

    [Fact]
    public async Task Verify_FallsBackToMd5_ThenDownload()
    {
        _drive.ReportSha256 = false;
        var (src, data) = Source(5000);
        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);
        var md5 = await _provider.VerifyAsync(_dest, result.Remote, data.Length, TestData.Sha256(data), false, Ct);
        Assert.True(md5.Success, md5.Detail);
        Assert.Equal("provider-md5", md5.Method);

        // A file not uploaded by this process: no recorded MD5 → download + SHA-256.
        var other = _drive.AddFile("other.bak", _root.Id, data.ToArray());
        var dl = await _provider.VerifyAsync(_dest, new RemoteRef("other.bak", other.Id), data.Length, TestData.Sha256(data), true, Ct);
        Assert.True(dl.Success, dl.Detail);
        Assert.Equal("download-sha256", dl.Method);
        other.Data[10] ^= 0xFF;
        var bad = await _provider.VerifyAsync(_dest, new RemoteRef("other.bak", other.Id), data.Length, TestData.Sha256(data), true, Ct);
        Assert.False(bad.Success);
    }

    [Fact]
    public async Task UploadTimeMd5Mismatch_DeletesCopy_AndThrows()
    {
        _drive.CorruptMd5 = true;
        _drive.ReportSha256 = false;
        var (src, _) = Source(5000);
        await Assert.ThrowsAsync<StorageIntegrityException>(() =>
            _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct));
        Assert.DoesNotContain(_drive.Items.Values, i => i.Name == "x.bak");
    }

    [Fact]
    public async Task Download_List_Delete()
    {
        var (src, data) = Source(600_000);
        var r = await _provider.UploadAsync(_dest, src, "a/b", "x.bak", null, _ => Task.CompletedTask, null, Ct);
        _drive.AddFile("note.txt", _root.Id, [1, 2, 3]);

        var listed = new List<RemoteFileInfo>();
        await foreach (var f in _provider.ListAsync(_dest, ".bak", Ct)) listed.Add(f);
        var single = Assert.Single(listed);
        Assert.Equal("a/b/x.bak", single.Ref.Path);
        Assert.Equal(r.Remote.Id, single.Ref.Id);

        var target = _tmp.Combine("dl.bak");
        await _provider.DownloadAsync(_dest, r.Remote, target, null, Ct);
        Assert.Equal(data, File.ReadAllBytes(target));

        await Assert.ThrowsAsync<ArgumentException>(() => _provider.DeleteAsync(_dest, new RemoteRef("a/b/x.bak"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.DeleteAsync(_dest, new RemoteRef("a", _root.Id), Ct));
        await _provider.DeleteAsync(_dest, r.Remote, Ct);
        Assert.False(_drive.Items.ContainsKey(r.Remote.Id!));
    }

    [Fact]
    public async Task FolderBrowser_ListsAndCreatesFolders()
    {
        var browser = new CloudFolderBrowser(_provider, null!);
        _drive.AddFolder("Zeta", _root.Id);
        _drive.AddFile("file.bak", _root.Id, [1]);
        var created = await browser.CreateFolderAsync(_account, _root.Id, "/SkyNova", "Alpha", Ct);
        Assert.Equal("/SkyNova/Alpha", created.Path);
        var again = await browser.CreateFolderAsync(_account, _root.Id, "/SkyNova", "Alpha", Ct);
        Assert.Equal(created.Id, again.Id);

        var folders = await browser.ListFoldersAsync(_account, _root.Id, "/SkyNova", Ct);
        Assert.Equal(["Alpha", "Zeta"], folders.Select(f => f.Name));
    }
}
