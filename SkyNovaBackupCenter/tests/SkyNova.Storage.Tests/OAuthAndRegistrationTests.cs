using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Microsoft.Extensions.DependencyInjection;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Storage.Cloud;
using SkyNova.Storage.Cloud.Google;
using SkyNova.Storage.Cloud.OneDrive;
using SkyNova.Storage.FileSystem;

namespace SkyNova.Storage.Tests;

public sealed class OAuthDesktopFlowTests
{
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Token endpoint fake that validates the PKCE verifier against the challenge sent in the authorization URL.</summary>
    private sealed class TokenEndpoint : HttpMessageHandler
    {
        public Uri? AuthorizationUri { get; set; }
        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!.ToString());
            if (request.RequestUri!.Host == "graph.microsoft.com")
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, new JsonObject { ["userPrincipalName"] = "admin@contoso.com" });

            var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            var auth = HttpUtility.ParseQueryString(AuthorizationUri!.Query);
            if (form["grant_type"] != "authorization_code" || form["code"] != "the-code" || form["redirect_uri"] != auth["redirect_uri"] ||
                OAuthDesktopFlow.PkceChallenge(form["code_verifier"]!) != auth["code_challenge"])
                return FakeGoogleDrive.JsonResponse(HttpStatusCode.BadRequest, new JsonObject { ["error"] = "invalid_grant" });

            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"email\":\"owner@gmail.com\",\"sub\":\"1\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return FakeGoogleDrive.JsonResponse(HttpStatusCode.OK, new JsonObject
            {
                ["access_token"] = "at", ["refresh_token"] = "rt-new", ["expires_in"] = 3600, ["scope"] = "drive.file",
                ["id_token"] = $"eyJhbGciOiJub25lIn0.{payload}.",
            });
        }
    }

    private static async Task<HttpStatusCode> SimulateBrowserAsync(Uri authUri, string? stateOverride = null)
    {
        var q = HttpUtility.ParseQueryString(authUri.Query);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var redirect = q["redirect_uri"]!;
        (await client.GetAsync(redirect + "favicon.ico")).Dispose(); // noise must be ignored
        using var r = await client.GetAsync($"{redirect}?code=the-code&state={Uri.EscapeDataString(stateOverride ?? q["state"]!)}");
        return r.StatusCode;
    }

    [Fact]
    public async Task Google_AuthorizationCodeWithPkce_ReturnsRefreshTokenAndEmail()
    {
        var endpoint = new TokenEndpoint();
        var flow = new OAuthDesktopFlow(new FakeHttpClientFactory(endpoint));
        Task<HttpStatusCode>? browser = null;

        var result = await flow.AuthorizeGoogleAsync("cid.apps.googleusercontent.com", "secret", uri =>
        {
            endpoint.AuthorizationUri = uri;
            browser = Task.Run(() => SimulateBrowserAsync(uri));
        }, TimeSpan.FromSeconds(30), Ct);

        Assert.Equal("rt-new", result.RefreshToken);
        Assert.Equal("owner@gmail.com", result.AccountEmail);
        Assert.Equal(HttpStatusCode.OK, await browser!);

        var q = HttpUtility.ParseQueryString(endpoint.AuthorizationUri!.Query);
        Assert.StartsWith("https://accounts.google.com/o/oauth2/v2/auth", endpoint.AuthorizationUri.ToString());
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal("offline", q["access_type"]);
        Assert.Equal("consent", q["prompt"]);
        Assert.Equal("https://www.googleapis.com/auth/drive.file openid email", q["scope"]);
        Assert.Matches(@"^http://127\.0\.0\.1:\d+/$", q["redirect_uri"]);
    }

    [Fact]
    public async Task Microsoft_Flow_ReturnsUserPrincipalName()
    {
        var endpoint = new TokenEndpoint();
        var flow = new OAuthDesktopFlow(new FakeHttpClientFactory(endpoint));
        var result = await flow.AuthorizeMicrosoftAsync("app-id", "consumers", uri =>
        {
            endpoint.AuthorizationUri = uri;
            _ = Task.Run(() => SimulateBrowserAsync(uri));
        }, TimeSpan.FromSeconds(30), Ct);

        Assert.Equal("rt-new", result.RefreshToken);
        Assert.Equal("admin@contoso.com", result.AccountEmail);
        Assert.StartsWith("https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize", endpoint.AuthorizationUri!.ToString());
        Assert.Contains(endpoint.Requests, r => r.StartsWith("https://login.microsoftonline.com/consumers/oauth2/v2.0/token", StringComparison.Ordinal));
        Assert.Equal("offline_access Files.ReadWrite User.Read", HttpUtility.ParseQueryString(endpoint.AuthorizationUri.Query)["scope"]);
    }

    [Fact]
    public async Task StateMismatch_IsRejected()
    {
        var endpoint = new TokenEndpoint();
        var flow = new OAuthDesktopFlow(new FakeHttpClientFactory(endpoint));
        Task<HttpStatusCode>? browser = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => flow.AuthorizeGoogleAsync("cid", null, uri =>
        {
            endpoint.AuthorizationUri = uri;
            browser = Task.Run(() => SimulateBrowserAsync(uri, stateOverride: "forged"));
        }, TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(HttpStatusCode.BadRequest, await browser!);
        Assert.DoesNotContain(endpoint.Requests, r => r.Contains("token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Timeout_IsReported()
    {
        var flow = new OAuthDesktopFlow(new FakeHttpClientFactory(new TokenEndpoint()));
        await Assert.ThrowsAsync<TimeoutException>(() => flow.AuthorizeGoogleAsync("cid", null, _ => { }, TimeSpan.FromMilliseconds(300), Ct));
    }
}

public sealed class RegistrationTests
{
    [Fact]
    public void AddSkyNovaStorage_ResolvesEveryProviderKind()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISecretStore, FakeSecretStore>();
        services.AddSingleton<ICloudAccountResolver>(new FakeAccounts());
        services.AddSkyNovaStorage();
        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var factory = sp.GetRequiredService<IStorageProviderFactory>();
        Assert.IsType<LocalStorageProvider>(factory.Get(DestinationKind.Local));
        Assert.IsType<NetworkStorageProvider>(factory.Get(DestinationKind.Network));
        Assert.IsType<UsbStorageProvider>(factory.Get(DestinationKind.Usb));
        Assert.IsType<GoogleDriveStorageProvider>(factory.Get(DestinationKind.GoogleDrive));
        Assert.IsType<OneDriveStorageProvider>(factory.Get(DestinationKind.OneDrive));
        Assert.NotNull(sp.GetRequiredService<ICloudFolderBrowser>());
        Assert.NotNull(sp.GetRequiredService<OAuthDesktopFlow>());
        Assert.NotNull(sp.GetRequiredService<IHttpClientFactory>().CreateClient(StorageHttpClientNames.Cloud));
    }
}
