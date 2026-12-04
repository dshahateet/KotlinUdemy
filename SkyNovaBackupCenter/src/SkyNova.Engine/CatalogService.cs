using System.Text.Json;
using System.Text.Json.Serialization;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Engine;

/// <summary>Builds catalog records and self-describing manifests, and rebuilds the catalog from destinations.</summary>
public sealed class CatalogService(EngineContext ctx)
{
    public static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public BackupManifest BuildManifest(BackupJob job, SqlServerRegistration server)
    {
        var h = job.SqlHeaderJson is null ? null : JsonSerializer.Deserialize<BackupHeader>(job.SqlHeaderJson);
        var files = job.FileListJson is null ? new List<BackupFileEntry>() : JsonSerializer.Deserialize<List<BackupFileEntry>>(job.FileListJson) ?? new();
        return new BackupManifest
        {
            BackupId = job.CatalogBackupId ??= Guid.NewGuid(),
            ServerName = server.DisplayName,
            InstanceName = server.InstanceLabel,
            DatabaseName = job.DatabaseName,
            BackupType = job.BackupType,
            CopyOnly = job.CopyOnly,
            StartUtc = job.SqlStartUtc ?? (h is null ? job.StartedUtc ?? ctx.Clock.UtcNow : AsUtc(h.BackupStartDate)),
            EndUtc = job.SqlEndUtc ?? (h is null ? ctx.Clock.UtcNow : AsUtc(h.BackupFinishDate)),
            FirstLsn = h?.FirstLsn, LastLsn = h?.LastLsn, CheckpointLsn = h?.CheckpointLsn, DatabaseBackupLsn = h?.DatabaseBackupLsn,
            DifferentialBaseLsn = h?.DifferentialBaseLsn, DifferentialBaseGuid = h?.DifferentialBaseGuid, FamilyGuid = h?.FamilyGuid,
            SqlServerVersion = h?.SoftwareVersionMajor.ToString(), RecoveryModel = h?.RecoveryModel,
            ServerUtcOffsetMinutes = h is not null && job.SqlStartUtc is { } su
                ? (int)(Math.Round((h.BackupStartDate - su.UtcDateTime).TotalMinutes / 15.0) * 15) : null,
            DatabaseFiles = files,
            BackupFileName = Path.GetFileName(job.CenterSideBackupPath ?? ""),
            BackupSizeBytes = job.BackupSizeBytes ?? 0,
            BackupSha256 = job.BackupSha256 ?? "",
            ArtifactFileName = job.ArtifactFileName ?? "",
            ArtifactSizeBytes = job.ArtifactSizeBytes ?? 0,
            ArtifactSha256 = job.ArtifactSha256 ?? "",
            ArchiveFormat = job.ArchiveFormatUsed ?? ArchiveFormat.None,
            NativeCompressed = job.NativeCompressionUsed,
            Encrypted = job.Encrypted,
            EncryptionKeyId = job.EncryptionKeyId, // id only – never key material
            DatabaseSizeBytes = job.DatabaseSizeBytes ?? 0,
            Verification = job.Verification,
        };
    }

    /// <summary>Fallback only: header dates are server-local wall clock; interpreted with the Backup Center's zone when the server offset is unknown.</summary>
    private static DateTimeOffset AsUtc(DateTime d) => d.Kind == DateTimeKind.Utc ? new DateTimeOffset(d) : new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Local)).ToUniversalTime();

    public async Task WriteManifestAsync(BackupJob job, SqlServerRegistration server, CancellationToken ct)
    {
        var manifest = BuildManifest(job, server);
        await ctx.SaveJobAsync(job).ConfigureAwait(false); // persists CatalogBackupId
        var path = job.StagedArtifactPath + BackupManifest.Extension;
        var tmp = path + ".part";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(manifest, ManifestJson), ct).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true); // our own sidecar; regenerated deterministically on retry
    }

    public async Task<BackupRecord> UpsertFromJobAsync(BackupJob job, SqlServerRegistration server, BackupPlan? plan, CancellationToken ct)
    {
        var m = BuildManifest(job, server);
        var transfers = await ctx.Jobs.GetTransfersAsync(job.Id, ct).ConfigureAwait(false);
        var existing = await ctx.Catalog.GetAsync(m.BackupId, ct).ConfigureAwait(false);
        var record = existing ?? new BackupRecord
        {
            Id = m.BackupId, JobId = job.Id, PlanId = job.PlanId, ServerId = server.Id, ServerName = server.DisplayName,
            InstanceName = server.InstanceLabel, DatabaseName = job.DatabaseName,
        };
        record.BackupType = m.BackupType; record.CopyOnly = m.CopyOnly; record.StartUtc = m.StartUtc; record.EndUtc = m.EndUtc;
        record.FirstLsn = m.FirstLsn; record.LastLsn = m.LastLsn; record.CheckpointLsn = m.CheckpointLsn; record.DatabaseBackupLsn = m.DatabaseBackupLsn;
        record.DifferentialBaseLsn = m.DifferentialBaseLsn; record.DifferentialBaseGuid = m.DifferentialBaseGuid; record.FamilyGuid = m.FamilyGuid;
        var h = job.SqlHeaderJson is null ? null : JsonSerializer.Deserialize<BackupHeader>(job.SqlHeaderJson);
        record.BackupSetGuid = h?.BackupSetGuid;
        record.SqlServerVersion = m.SqlServerVersion; record.DatabaseVersion = h?.DatabaseVersion; record.Collation = h?.Collation;
        record.RecoveryModel = m.RecoveryModel; record.ServerUtcOffsetMinutes = m.ServerUtcOffsetMinutes; record.NativeCompressed = m.NativeCompressed; record.SqlEncrypted = h?.IsEncrypted ?? false;
        record.HasChecksum = h?.HasBackupChecksums ?? false; record.DatabaseFiles = m.DatabaseFiles;
        record.DatabaseSizeBytes = m.DatabaseSizeBytes; record.BackupSizeBytes = m.BackupSizeBytes; record.FinalSizeBytes = m.ArtifactSizeBytes;
        record.UncompressedBackupBytes = job.SqlUncompressedBytes;
        record.ArchiveFormat = m.ArchiveFormat; record.CompressionLevel = job.CompressionLevelUsed;
        record.CompressionSeconds = job.CompressionSeconds; record.CompressionCpuPercent = job.CompressionCpuPercent; record.CompressionPeakMemoryBytes = job.CompressionPeakMemoryBytes;
        record.ArchiveEncrypted = m.Encrypted; record.EncryptionKeyId = m.EncryptionKeyId;
        record.BackupSha256 = m.BackupSha256; record.FinalSha256 = m.ArtifactSha256;
        record.FileName = m.ArtifactFileName; record.BackupFileName = m.BackupFileName;
        record.Verification = job.Verification;

        var destinations = await ctx.Destinations.GetAllAsync(ct).ConfigureAwait(false);
        foreach (var t in transfers.Where(TransferService.IsSucceeded))
        {
            var loc = record.Locations.FirstOrDefault(l => l.DestinationId == t.DestinationId && l.DeletedUtc is null)
                      ?? new BackupLocation { BackupId = record.Id, DestinationId = t.DestinationId };
            loc.Kind = destinations.FirstOrDefault(d => d.Id == t.DestinationId)?.Kind ?? loc.Kind;
            loc.Path = t.RemotePath ?? ""; loc.RemoteId = t.RemoteId; loc.Status = t.Status;
            loc.VerifiedUtc = t.Status == TransferStatus.Verified ? t.FinishedUtc : null;
            loc.VerificationMethod = t.VerificationDetail; loc.SizeBytes = m.ArtifactSizeBytes;
            loc.ManifestPath = t.ManifestRemotePath; loc.ManifestRemoteId = t.ManifestRemoteId;
            if (!record.Locations.Contains(loc)) record.Locations.Add(loc);
        }

        if (existing is null) await ctx.Catalog.InsertAsync(record, ct).ConfigureAwait(false);
        else
        {
            await ctx.Catalog.UpdateAsync(record, ct).ConfigureAwait(false);
            foreach (var l in record.Locations) await ctx.Catalog.UpsertLocationAsync(l, ct).ConfigureAwait(false);
        }
        job.CatalogBackupId = record.Id;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
        return record;
    }

    /// <summary>
    /// Scans destinations for "*.skynova.json" manifests and re-creates missing catalog records and locations.
    /// Used after losing the local database (new machine / disaster recovery).
    /// </summary>
    public async Task<(int Found, int Added, int Known, int LocationsAdded, List<string> Errors)> RebuildAsync(IReadOnlyCollection<Guid> destinationIds, CancellationToken ct)
    {
        int found = 0, added = 0, known = 0, locs = 0;
        var errors = new List<string>();
        var servers = await ctx.Servers.GetAllAsync(ct).ConfigureAwait(false);
        var temp = Path.Combine(Path.GetTempPath(), "SkyNovaRebuild_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(temp);
        try
        {
            foreach (var destId in destinationIds)
            {
                var dest = await ctx.Destinations.GetAsync(destId, ct).ConfigureAwait(false);
                if (dest is null) { errors.Add($"Destination {destId} not found."); continue; }
                var provider = ctx.Storage.Get(dest.Kind);
                var all = new List<RemoteFileInfo>();
                try
                {
                    await foreach (var f in provider.ListAsync(dest, BackupManifest.Extension, ct).ConfigureAwait(false)) all.Add(f);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add($"{dest.Name}: {ex.Message}"); continue; }

                foreach (var f in all)
                {
                    found++;
                    var local = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".json");
                    try
                    {
                        await provider.DownloadAsync(dest, f.Ref, local, null, ct).ConfigureAwait(false);
                        var m = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(local, ct).ConfigureAwait(false), ManifestJson);
                        if (m is null || m.BackupId == Guid.Empty) { errors.Add($"{f.Name}: not a SkyNova manifest."); continue; }
                        var artifactPath = f.Ref.Path.EndsWith(BackupManifest.Extension, StringComparison.OrdinalIgnoreCase)
                            ? f.Ref.Path[..^BackupManifest.Extension.Length] : f.Ref.Path;
                        // For cloud providers the artifact id is resolved by listing the artifact name.
                        RemoteRef? artifactRef = null;
                        if (dest.Kind is DestinationKind.GoogleDrive or DestinationKind.OneDrive)
                        {
                            await foreach (var a in provider.ListAsync(dest, m.ArtifactFileName, ct).ConfigureAwait(false))
                                if (a.Name == m.ArtifactFileName) { artifactRef = a.Ref; break; }
                            if (artifactRef is null) { errors.Add($"{m.ArtifactFileName}: manifest found but the artifact is missing on {dest.Name}."); continue; }
                        }
                        else
                        {
                            artifactRef = new RemoteRef(artifactPath);
                        }

                        var record = await ctx.Catalog.GetAsync(m.BackupId, ct).ConfigureAwait(false);
                        if (record is null)
                        {
                            var server = servers.FirstOrDefault(s => s.DisplayName.Equals(m.ServerName, StringComparison.OrdinalIgnoreCase));
                            record = FromManifest(m, server?.Id ?? DeterministicGuid(m.ServerName + "|" + m.InstanceName));
                            await ctx.Catalog.InsertAsync(record, ct).ConfigureAwait(false);
                            added++;
                        }
                        else known++;

                        if (record.Locations.All(l => l.DestinationId != dest.Id || l.DeletedUtc is not null))
                        {
                            await ctx.Catalog.UpsertLocationAsync(new BackupLocation
                            {
                                BackupId = record.Id, DestinationId = dest.Id, Kind = dest.Kind, Path = artifactRef.Path, RemoteId = artifactRef.Id,
                                Status = TransferStatus.Completed, SizeBytes = m.ArtifactSizeBytes, ManifestPath = f.Ref.Path, ManifestRemoteId = f.Ref.Id,
                                VerificationMethod = "Rebuilt from manifest (not re-verified)",
                            }, ct).ConfigureAwait(false);
                            locs++;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add($"{f.Name}: {ex.Message}"); }
                    finally { FileOps.TryDelete(local); }
                }
            }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { /* ignore */ }
        }
        await ctx.Audit.WriteAsync("system", "CatalogRebuild", string.Join(",", destinationIds), $"found={found} added={added} known={known} locations={locs} errors={errors.Count}").ConfigureAwait(false);
        return (found, added, known, locs, errors);
    }

    public static BackupRecord FromManifest(BackupManifest m, Guid serverId) => new()
    {
        Id = m.BackupId, ServerId = serverId, ServerName = m.ServerName, InstanceName = m.InstanceName, DatabaseName = m.DatabaseName,
        BackupType = m.BackupType, CopyOnly = m.CopyOnly, StartUtc = m.StartUtc, EndUtc = m.EndUtc,
        FirstLsn = m.FirstLsn, LastLsn = m.LastLsn, CheckpointLsn = m.CheckpointLsn, DatabaseBackupLsn = m.DatabaseBackupLsn,
        DifferentialBaseLsn = m.DifferentialBaseLsn, DifferentialBaseGuid = m.DifferentialBaseGuid, FamilyGuid = m.FamilyGuid,
        SqlServerVersion = m.SqlServerVersion, RecoveryModel = m.RecoveryModel, ServerUtcOffsetMinutes = m.ServerUtcOffsetMinutes, DatabaseFiles = m.DatabaseFiles,
        DatabaseSizeBytes = m.DatabaseSizeBytes, BackupSizeBytes = m.BackupSizeBytes, FinalSizeBytes = m.ArtifactSizeBytes,
        ArchiveFormat = m.ArchiveFormat, NativeCompressed = m.NativeCompressed, ArchiveEncrypted = m.Encrypted, EncryptionKeyId = m.EncryptionKeyId,
        BackupSha256 = m.BackupSha256, FinalSha256 = m.ArtifactSha256, FileName = m.ArtifactFileName, BackupFileName = m.BackupFileName,
        Verification = m.Verification,
    };

    private static Guid DeterministicGuid(string s)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s));
        return new Guid(hash.AsSpan(0, 16));
    }
}
