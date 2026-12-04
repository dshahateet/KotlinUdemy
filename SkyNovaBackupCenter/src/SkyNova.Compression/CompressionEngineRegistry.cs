using SkyNova.Compression.Engines;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Compression;

/// <summary>Holds the registered <see cref="ICompressionEngine"/>s keyed by <see cref="ArchiveFormat"/>.</summary>
public sealed class CompressionEngineRegistry
{
    private readonly Dictionary<ArchiveFormat, ICompressionEngine> _engines = new();

    /// <summary>Creates a registry from the given engines (the last engine registered for a format wins).</summary>
    public CompressionEngineRegistry(IEnumerable<ICompressionEngine> engines)
    {
        ArgumentNullException.ThrowIfNull(engines);
        foreach (var e in engines) _engines[e.Format] = e;
    }

    /// <summary>Registry with the four built-in engines (zstd, gzip, zip, 7-Zip).</summary>
    public static CompressionEngineRegistry CreateDefault(SevenZipEngineOptions? sevenZip = null) => new(
    [
        new ZstdCompressionEngine(),
        new GzipCompressionEngine(),
        new ZipCompressionEngine(),
        new SevenZipCompressionEngine(sevenZip),
    ]);

    /// <summary>All registered engines, including unavailable ones.</summary>
    public IReadOnlyList<ICompressionEngine> All => _engines.Values.ToList();

    /// <summary>Engines whose <see cref="ICompressionEngine.IsAvailable"/> is true.</summary>
    public IReadOnlyList<ICompressionEngine> Available => _engines.Values.Where(e => e.IsAvailable).ToList();

    /// <summary>Returns the engine for <paramref name="format"/>, or throws if missing or unavailable.</summary>
    /// <exception cref="NotSupportedException">No engine is registered for the format.</exception>
    /// <exception cref="InvalidOperationException">The engine exists but is not available on this machine.</exception>
    public ICompressionEngine Get(ArchiveFormat format)
    {
        if (!_engines.TryGetValue(format, out var engine))
            throw new NotSupportedException($"No compression engine is registered for {format}.");
        if (!engine.IsAvailable)
            throw new InvalidOperationException($"{format} compression is not available: {engine.UnavailableReason}");
        return engine;
    }

    /// <summary>Returns the engine for <paramref name="format"/> if registered and available.</summary>
    public bool TryGet(ArchiveFormat format, out ICompressionEngine? engine)
    {
        if (_engines.TryGetValue(format, out var e) && e.IsAvailable) { engine = e; return true; }
        engine = null;
        return false;
    }

    /// <summary>Finds the engine whose extension matches the file name (e.g. "db.bak.zst"), or null.</summary>
    public ICompressionEngine? FindByFileName(string fileName)
        => _engines.Values.FirstOrDefault(e => fileName.EndsWith(e.Extension, StringComparison.OrdinalIgnoreCase));
}
