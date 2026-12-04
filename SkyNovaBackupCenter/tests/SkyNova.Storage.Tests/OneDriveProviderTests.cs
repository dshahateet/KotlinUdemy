using System.Net;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Storage.Cloud;
using SkyNova.Storage.Cloud.Google;
using SkyNova.Storage.Cloud.OneDrive;

namespace SkyNova.Storage.Tests;

public sealed class OneDriveProviderTests : IDisposable
{
    private readonly TempDir _tmp = new();
    private readonly FakeOneDrive _graph = new();
    private readonly FakeSecretStore _secrets = new();
    private readonly CloudAccount _account;
    private readonly StorageDestination _dest;
    private readonly OneDriveStorageProvider _provider;
    private readonly FakeOneDrive.Item _root;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public OneDriveProviderTests()
    {
        _account = new CloudAccount { Provider = DestinationKind.OneDrive, DisplayName = "Contoso OneDrive", ClientId = "app", Tenant = "organizations", TokenSecretRef = "ms-rt" };
        _secrets.Values["ms-rt"] = "ms-refresh-1";
        _root = _graph.AddFolder("SkyNova", "root");
        _dest = new StorageDestination { Kind = DestinationKind.OneDrive, Name = "od", CloudAccountId = _account.Id, RemoteFolderId = _root.Id };
        var factory = new FakeHttpClientFactory(_graph);
        var tokens = new MicrosoftTokenProvider(factory, _secrets, retry: TestData.FastRetry);
        _provider = new OneDriveStorageProvider(factory, tokens, new FakeAccounts(_account), TestData.FastOptions);
    }

    public void Dispose() => _tmp.Dispose();

    private (string Path, byte[] Data) Source(int size = 1_000_000, int seed = 4)
    {
        var data = TestData.Bytes(size, seed);
        var path = _tmp.Combine($"src-{seed}.bak");
        File.WriteAllBytes(path, data);
        return (path, data);
    }

    [Fact]
    public async Task UploadSession_InFragments_WithoutAuthHeader_AndQuickXorVerified()
    {
        var (src, data) = Source();
        var states = new List<string?>();
        var result = await _provider.UploadAsync(_dest, src, "srv/db 1", "full.bak", null, TestData.Capture(states), null, Ct);

        var item = _graph.Items[result.Remote.Id!];
        Assert.Equal(data, item.Data);
        Assert.Equal("srv/db 1/full.bak", result.Remote.Path);
        Assert.Equal("quickXorHash", result.ProviderChecksumAlgorithm);
        Assert.Equal(QuickXorHash.HashToBase64(data), result.ProviderChecksum);
        Assert.Equal(4, _graph.FragmentRanges.Count); // 320 KiB fragments
        Assert.All(_graph.FragmentRanges.SkipLast(1), r => Assert.Equal(320 * 1024, r.To - r.From + 1));
        Assert.Empty(_graph.AuthViolations);
        Assert.Equal("db 1", _graph.Items[item.Parent].Name);
        Assert.Contains("upload.fake", states[0]);
        Assert.Null(states[^1]);

        var verify = await _provider.VerifyAsync(_dest, result.Remote, data.Length, TestData.Sha256(data), false, Ct);
        Assert.True(verify.Success, verify.Detail);
        Assert.Equal("provider-quickXorHash", verify.Method);

        await Assert.ThrowsAsync<DestinationFileExistsException>(() =>
            _provider.UploadAsync(_dest, src, "srv/db 1", "full.bak", null, _ => Task.CompletedTask, null, Ct));
    }

    [Fact]
    public async Task Transient503_ResumesFromNextExpectedRanges_HonoringRetryAfter()
    {
        var (src, data) = Source();
        var failed = false;
        _graph.Intercept = (req, _) =>
        {
            if (!failed && req.RequestUri!.Host == "upload.fake" && req.Method == HttpMethod.Put && req.Content!.Headers.ContentRange!.From == 640 * 1024)
            {
                failed = true;
                var r = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                r.Headers.TryAddWithoutValidation("Retry-After", "0");
                return r;
            }
            return null;
        };

        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);

        Assert.True(failed);
        Assert.Equal(1, _graph.StatusQueries);
        Assert.Equal(data, _graph.Items[result.Remote.Id!].Data);
        Assert.Equal(1, _graph.SessionsCreated);
    }

    [Fact]
    public async Task CancelledUpload_ResumesWithSavedUploadUrl()
    {
        var (src, data) = Source();
        string? saved = null;
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p >= 320 * 1024) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _provider.UploadAsync(_dest, src, "", "x.bak", null, s => { saved = s; return Task.CompletedTask; }, progress, cts.Token));
        Assert.NotNull(saved);
        var before = _graph.FragmentRanges.Count;

        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", saved, s => { saved = s; return Task.CompletedTask; }, null, Ct);

        Assert.Equal(data, _graph.Items[result.Remote.Id!].Data);
        Assert.Equal(320 * 1024, _graph.FragmentRanges[before].From);
        Assert.Equal(1, _graph.SessionsCreated);
        Assert.Null(saved);
    }

    [Fact]
    public async Task ExpiredSession404_RestartsUploadSession()
    {
        var (src, data) = Source();
        var expired = false;
        _graph.Intercept = (req, _) =>
        {
            if (!expired && req.RequestUri!.Host == "upload.fake" && req.Content?.Headers.ContentRange?.From == 320 * 1024)
            {
                expired = true;
                foreach (var s in _graph.Sessions.Values) s.Expired = true;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return null;
        };

        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);

        Assert.Equal(2, _graph.SessionsCreated);
        Assert.Equal(data, _graph.Items[result.Remote.Id!].Data);
    }

    [Fact]
    public async Task RefreshTokenRotation_IsPersisted()
    {
        await _provider.GetSpaceAsync(_dest, Ct);
        Assert.Equal("ms-refresh-2", _secrets.Values["ms-rt"]);

        _graph.ValidTokens.Clear(); // force a 401 → refresh with the rotated token
        var space = await _provider.GetSpaceAsync(_dest, Ct);
        Assert.Equal(5368709120L, space.TotalBytes);
        Assert.Equal(2, _graph.TokenCalls);
        Assert.Equal("ms-refresh-3", _secrets.Values["ms-rt"]);
    }

    [Theory]
    [InlineData("invalid_grant")]
    [InlineData("interaction_required")]
    public async Task ExpiredGrant_ThrowsCloudAuthExpired(string error)
    {
        _graph.TokenError = error;
        var ex = await Assert.ThrowsAsync<CloudAuthExpiredException>(() => _provider.GetSpaceAsync(_dest, Ct));
        Assert.Equal(DestinationKind.OneDrive, ex.Provider);
        Assert.DoesNotContain("ms-refresh", ex.Message);
    }

    [Fact]
    public async Task Verify_DetectsSha256Mismatch_Business()
    {
        _graph.Business = true;
        var (src, data) = Source(50_000);
        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);
        var ok = await _provider.VerifyAsync(_dest, result.Remote, data.Length, TestData.Sha256(data), false, Ct);
        Assert.True(ok.Success, ok.Detail);
        Assert.Equal("provider-sha256", ok.Method);

        _graph.Items[result.Remote.Id!].Sha256Override = new string('B', 64);
        var bad = await _provider.VerifyAsync(_dest, result.Remote, data.Length, TestData.Sha256(data), false, Ct);
        Assert.False(bad.Success);
    }

    [Fact]
    public async Task Verify_QuickXorMismatch_FromRemoteCorruption()
    {
        var (src, data) = Source(50_000);
        var result = await _provider.UploadAsync(_dest, src, "", "x.bak", null, _ => Task.CompletedTask, null, Ct);
        _graph.Items[result.Remote.Id!].Data[100] ^= 0x01; // the remote hash changes, size stays the same
        var bad = await _provider.VerifyAsync(_dest, result.Remote, data.Length, TestData.Sha256(data), false, Ct);
        Assert.False(bad.Success);
        Assert.Equal("provider-quickXorHash", bad.Method);
    }

    [Fact]
    public async Task Download_FollowsRedirectWithoutCredentials_AndVerifiesByDownload()
    {
        _graph.OmitHashes = true;
        var data = TestData.Bytes(400_000);
        var item = _graph.AddFile("old.bak", _root.Id, data);
        var target = _tmp.Combine("dl.bak");

        await _provider.DownloadAsync(_dest, new RemoteRef("old.bak", item.Id), target, null, Ct);
        Assert.Equal(data, File.ReadAllBytes(target));
        Assert.Empty(_graph.AuthViolations);

        var v = await _provider.VerifyAsync(_dest, new RemoteRef("old.bak", item.Id), data.Length, TestData.Sha256(data), true, Ct);
        Assert.True(v.Success, v.Detail);
        Assert.Equal("download-sha256", v.Method);
        var sizeOnly = await _provider.VerifyAsync(_dest, new RemoteRef("old.bak", item.Id), data.Length, TestData.Sha256(data), false, Ct);
        Assert.Equal("size-only", sizeOnly.Method);
    }

    [Fact]
    public async Task List_PagesRecursively_AndDeleteById()
    {
        var a = _graph.AddFolder("a", _root.Id);
        _graph.AddFile("1.bak", _root.Id, [1]);
        _graph.AddFile("2.bak", a.Id, [2, 2]);
        _graph.AddFile("3.bak", a.Id, [3]);
        _graph.AddFile("skip.txt", a.Id, [4]);
        var x = _graph.AddFile("4.bak", a.Id, [5]);

        var listed = new List<RemoteFileInfo>();
        await foreach (var f in _provider.ListAsync(_dest, ".bak", Ct)) listed.Add(f);
        Assert.Equal(["1.bak", "a/2.bak", "a/3.bak", "a/4.bak"], listed.Select(l => l.Ref.Path).Order(StringComparer.Ordinal));

        await _provider.DeleteAsync(_dest, new RemoteRef("a/4.bak", x.Id), Ct);
        Assert.False(_graph.Items.ContainsKey(x.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.DeleteAsync(_dest, new RemoteRef("a", a.Id), Ct));
    }

    [Fact]
    public async Task TestAsync_ChecksTokenQuotaFolderAndProbe()
    {
        var r = await _provider.TestAsync(_dest, Ct);
        Assert.True(r.Success, r.Summary);
        Assert.Contains(r.Details, d => d.Contains("backup@contoso.com"));
        Assert.DoesNotContain(_graph.Items.Values, i => i.Name.StartsWith(".skynova-probe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FolderBrowser_ListsAndCreates()
    {
        var browser = new CloudFolderBrowser(null!, _provider);
        _graph.AddFolder("Beta", _root.Id);
        _graph.AddFile("f.bak", _root.Id, [1]);
        var created = await browser.CreateFolderAsync(_account, _root.Id, "/SkyNova", "Alpha", Ct);
        var again = await browser.CreateFolderAsync(_account, _root.Id, "/SkyNova", "Alpha", Ct);
        Assert.Equal(created.Id, again.Id);
        var folders = await browser.ListFoldersAsync(_account, _root.Id, "/SkyNova", Ct);
        Assert.Equal(["/SkyNova/Alpha", "/SkyNova/Beta"], folders.Select(f => f.Path));
    }
}
