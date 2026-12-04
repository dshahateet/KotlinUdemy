using System.IO.Compression;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Compression.Engines;

/// <summary>
/// ZIP engine (System.IO.Compression). Writes a single entry named after the source file, streaming through
/// <see cref="ZipArchiveMode.Create"/> on a seekable <see cref="FileStream"/>; Zip64 records are emitted automatically
/// when the entry exceeds 4 GiB.
/// </summary>
public sealed class ZipCompressionEngine : ManagedCompressionEngineBase
{
    /// <inheritdoc />
    public override ArchiveFormat Format => ArchiveFormat.Zip;
    /// <inheritdoc />
    public override string Extension => ".zip";

    /// <inheritdoc />
    protected override CodecStream CreateCompressor(Stream output, string entryName, CompressionOptions options)
    {
        var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        try
        {
            var entry = archive.CreateEntry(entryName, GzipCompressionEngine.MapLevel(options.Level));
            entry.LastWriteTime = DateTimeOffset.Now;
            return new CodecStream(entry.Open(), archive);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    protected override CodecStream CreateDecompressor(Stream input)
    {
        ZipArchive? archive = null;
        try
        {
            archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: false);
            var files = archive.Entries.Where(e => !e.FullName.EndsWith('/')).ToList();
            if (files.Count != 1)
                throw new InvalidDataException($"Expected exactly one file in the ZIP archive, found {files.Count}.");
            return new CodecStream(files[0].Open(), archive);
        }
        catch
        {
            if (archive is not null) archive.Dispose(); else input.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    protected override string DescribeSettings(CompressionOptions options) => $"zip deflate {GzipCompressionEngine.MapLevel(options.Level)}";
}
