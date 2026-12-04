using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkyNova.Core.Abstractions;
using SkyNova.Storage.Cloud;
using SkyNova.Storage.Cloud.Google;
using SkyNova.Storage.Cloud.OneDrive;
using SkyNova.Storage.FileSystem;

namespace SkyNova.Storage;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers all storage providers, <see cref="IStorageProviderFactory"/>, token providers, <see cref="ICloudFolderBrowser"/>,
    /// <see cref="OAuthDesktopFlow"/> and the named HttpClient <see cref="StorageHttpClientNames.Cloud"/>.
    /// The host must register <see cref="ISecretStore"/> and either <see cref="IDestinationRepository"/> or its own <see cref="ICloudAccountResolver"/>.
    /// </summary>
    public static IServiceCollection AddSkyNovaStorage(this IServiceCollection services)
    {
        services.AddHttpClient(StorageHttpClientNames.Cloud, c =>
            {
                c.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts are applied by the providers
                c.DefaultRequestHeaders.UserAgent.ParseAdd("SkyNovaBackupCenter/1.0");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                ConnectTimeout = TimeSpan.FromSeconds(30),
            });

        services.TryAddSingleton<ICloudAccountResolver, RepositoryCloudAccountResolver>();
        services.TryAddSingleton<CloudTransferOptions>(CloudTransferOptions.Default);
        services.TryAddSingleton<INetworkShareConnector, WNetShareConnector>();
        services.TryAddSingleton<IUsbVolumeLocator>(UsbVolumeEnumerator.Instance);
        services.TryAddSingleton<GoogleTokenProvider>();
        services.TryAddSingleton<MicrosoftTokenProvider>();

        services.TryAddSingleton<LocalStorageProvider>();
        services.TryAddSingleton(sp => new NetworkStorageProvider(
            sp.GetRequiredService<ISecretStore>(), sp.GetRequiredService<INetworkShareConnector>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<NetworkStorageProvider>>()));
        services.TryAddSingleton(sp => new UsbStorageProvider(
            sp.GetRequiredService<IUsbVolumeLocator>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<UsbStorageProvider>>()));
        services.TryAddSingleton(sp => new GoogleDriveStorageProvider(
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<GoogleTokenProvider>(), sp.GetRequiredService<ICloudAccountResolver>(),
            sp.GetRequiredService<CloudTransferOptions>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<GoogleDriveStorageProvider>>()));
        services.TryAddSingleton(sp => new OneDriveStorageProvider(
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<MicrosoftTokenProvider>(), sp.GetRequiredService<ICloudAccountResolver>(),
            sp.GetRequiredService<CloudTransferOptions>(), sp.GetService<Microsoft.Extensions.Logging.ILogger<OneDriveStorageProvider>>()));

        services.AddSingleton<IStorageProvider>(sp => sp.GetRequiredService<LocalStorageProvider>());
        services.AddSingleton<IStorageProvider>(sp => sp.GetRequiredService<NetworkStorageProvider>());
        services.AddSingleton<IStorageProvider>(sp => sp.GetRequiredService<UsbStorageProvider>());
        services.AddSingleton<IStorageProvider>(sp => sp.GetRequiredService<GoogleDriveStorageProvider>());
        services.AddSingleton<IStorageProvider>(sp => sp.GetRequiredService<OneDriveStorageProvider>());
        services.TryAddSingleton<IStorageProviderFactory, StorageProviderFactory>();

        services.TryAddSingleton<ICloudFolderBrowser, CloudFolderBrowser>();
        services.TryAddSingleton<OAuthDesktopFlow>();
        return services;
    }
}
