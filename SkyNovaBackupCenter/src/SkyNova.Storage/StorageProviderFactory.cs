using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Storage;

/// <summary>Resolves the <see cref="IStorageProvider"/> for a <see cref="DestinationKind"/>.</summary>
public sealed class StorageProviderFactory : IStorageProviderFactory
{
    private readonly Dictionary<DestinationKind, IStorageProvider> _providers;

    public StorageProviderFactory(IEnumerable<IStorageProvider> providers)
    {
        _providers = new Dictionary<DestinationKind, IStorageProvider>();
        foreach (var p in providers) _providers[p.Kind] = p; // last registration wins (allows overrides)
    }

    public IStorageProvider Get(DestinationKind kind)
        => _providers.TryGetValue(kind, out var p) ? p : throw new NotSupportedException($"No storage provider is registered for {kind}.");
}
