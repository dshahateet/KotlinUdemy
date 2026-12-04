using System.Collections.Concurrent;
using System.Security.Cryptography;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Chain;
using SkyNova.Core.Model;

namespace SkyNova.Engine;

public sealed class RestoreSourceRequest
{
    public Guid? BackupId { get; init; }
    public Guid? ServerId { get; init; }
    public string? DatabaseName { get; init; }
    public DateTimeOffset? PointInTimeUtc { get; init; }
    public Guid? PreferredDestinationId { get; init; }
}

public sealed class RestoreExecution
{
    public required RestoreSourceRequest Source { get; init; }
    public required Guid TargetServerId { get; init; }
    public required string TargetDatabaseName { get; init; }
    public string? DataFolder { get; init; }
    public string? LogFolder { get; init; }
    public bool LeaveRestoring { get; init; }
    public bool OverwriteExisting { get; init; }
    public string? OverwriteConfirmationName { get; init; }
    public string? OverwriteApprovalToken { get; init; }
    public bool IsRestoreTest { get; init; }
    public string RequestedBy { get; init; } = "system";
}

public sealed class RestoreAnalysisResult
{
    public RestorePlan Plan { get; init; } = new();
    public long RequiredStagingBytes { get; init; }
    public long AvailableStagingBytes { get; init; }
    public long RequiredDataBytes { get; init; }
    public List<string> Warnings { get; init; } = new();
    public string? DefaultDataFolder { get; init; }
    public string? DefaultLogFolder { get; init; }
}

/// <summary>One-time, short-lived tokens an Administrator must obtain before a restore may overwrite an existing database.</summary>
public sealed class OverwriteApprovals(IClock clock)
{
    private readonly ConcurrentDictionary<string, (Guid Server, string Db, DateTimeOffset Expires, string User)> _tokens = new();

    public string Issue(Guid server, string database, string user)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _tokens[token] = (server, database, clock.UtcNow.AddMinutes(10), user);
        return token;
    }

    public bool Consume(string? token, Guid server, string database)
    {
        if (token is null || !_tokens.TryRemove(token, out var t)) return false;
        return t.Server == server && t.Db.Equals(database, StringComparison.OrdinalIgnoreCase) && t.Expires > clock.UtcNow;
    }
}

/// <summary>
/// Restore engine: analyzes the chain, fetches each artifact from the best location (local, network, USB or cloud),
/// verifies SHA-256, decrypts, decompresses, re-verifies the .bak hash, places the file where the target SQL Server
/// can read it and runs RESTORE. Existing databases are never overwritten without the separate approval flow.
/// </summary>
public sealed class RestoreService(EngineContext ctx, OverwriteApprovals approvals)
{
    private static readonly string[] SystemDatabases = { "master", "model", "msdb", "tempdb" };

    public async Task<IReadOnlyList<BackupRecord>> RecordsForAsync(RestoreSourceRequest req, CancellationToken ct)
    {
        Guid serverId; string db;
        if (req.BackupId is { } id)
        {
            var r = await ctx.Catalog.GetAsync(id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("Backup not found in the catalog.");
            serverId = r.ServerId; db = r.DatabaseName;
        }
        else
        {
            serverId = req.ServerId ?? throw new ArgumentException("Specify a backup or a server and database.");
            db = req.DatabaseName ?? throw new ArgumentException("Specify a database.");
        }
        return await ctx.Catalog.QueryAsync(new CatalogQuery { ServerId = serverId, DatabaseName = db, Take = 100_000 }, ct).ConfigureAwait(false);
    }

    public async Task<RestoreAnalysisResult> AnalyzeAsync(RestoreSourceRequest req, Guid? targetServerId, CancellationToken ct)
    {
        var records = await RecordsForAsync(req, ct).ConfigureAwait(false);
        RestorePlan plan;
        var warnings = new List<string>();
        if (req.BackupId is { } id && records.FirstOrDefault(r => r.Id == id) is { } selected)
        {
            plan = selected.BackupType == BackupType.Full && req.PointInTimeUtc is null
                ? new RestorePlan { Sequence = new[] { selected }, RecoverableToUtc = selected.EndUtc }
                : BackupChainAnalyzer.BuildRestorePlan(records, req.PointInTimeUtc ?? selected.EndUtc,
                    selected.BackupType == BackupType.Full ? selected.Id : null);
        }
        else plan = BackupChainAnalyzer.BuildRestorePlan(records, req.PointInTimeUtc);

        warnings.AddRange(plan.Warnings);
        var gaps = BackupChainAnalyzer.FindLogGaps(records);
        if (gaps.Count > 0) warnings.Add($"{gaps.Count} gap(s) found in the log chain; point-in-time recovery is limited around them.");
        foreach (var r in plan.Sequence)
        {
            if (r.RestoreTest == RestoreTestResult.Failed) warnings.Add($"{r.FileName} failed an earlier restore test.");
            if (!r.Verification.HasFlag(BackupVerificationState.BackupVerified)) warnings.Add($"{r.FileName} was not verified with RESTORE VERIFYONLY.");
            if (r.ArchiveEncrypted && r.EncryptionKeyId is not null) warnings.Add($"{r.FileName} is encrypted with key {r.EncryptionKeyId}; the key must be present in this Backup Center (import the recovery kit on a new machine).");
        }

        var settings = await ctx.GetEngineSettingsAsync(ct).ConfigureAwait(false);
        // Worst case per file: downloaded artifact + decrypted + decompressed .bak at the same time.
        var staging = plan.Sequence.Sum(r => r.FinalSizeBytes + (r.ArchiveEncrypted ? r.FinalSizeBytes : 0) + r.BackupSizeBytes);
        var (free, _) = DiskSpace.Get(settings.StagingFolder);
        var dataBytes = plan.Sequence.FirstOrDefault()?.DatabaseFiles.Sum(f => f.SizeBytes) ?? 0;
        string? dataFolder = null, logFolder = null;
        if (targetServerId is { } ts && await ctx.Servers.GetAsync(ts, ct).ConfigureAwait(false) is { } target)
        {
            try { (dataFolder, logFolder, _) = await ctx.Sql.GetDefaultPathsAsync(target, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { warnings.Add("Could not read the target server's default file paths: " + ex.Message); }
        }
        if (free is { } f && f < staging) warnings.Add($"Not enough staging space: {Format.Bytes(staging)} needed, {Format.Bytes(f)} free.");
        return new RestoreAnalysisResult
        {
            Plan = plan, RequiredStagingBytes = staging, AvailableStagingBytes = free ?? 0, RequiredDataBytes = dataBytes, Warnings = warnings,
            DefaultDataFolder = dataFolder, DefaultLogFolder = logFolder,
        };
    }

    public async Task<RestoreOperation> ExecuteAsync(RestoreExecution req, CancellationToken ct)
    {
        var target = await ctx.Servers.GetAsync(req.TargetServerId, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("Target server not found.");
        var name = req.TargetDatabaseName.Trim();
        if (name.Length == 0 || name.Length > 128) throw new ArgumentException("Invalid target database name.");
        if (SystemDatabases.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new PlanViolationException("Restoring over a system database is not supported.");
        if (req.IsRestoreTest && !target.IsRestoreTestServer) throw new PlanViolationException("Restore tests may only run on servers flagged as restore-test servers – never on production.");

        var exists = await ctx.Sql.DatabaseExistsAsync(target, name, ct).ConfigureAwait(false);
        var allowReplace = false;
        if (exists)
        {
            if (!req.OverwriteExisting) throw new PlanViolationException($"Database '{name}' already exists on {target.DisplayName}. Restore under a new name, or use the overwrite approval procedure.");
            if (!string.Equals(req.OverwriteConfirmationName, name, StringComparison.Ordinal))
                throw new PlanViolationException("Overwrite refused: the confirmation name does not match the target database name exactly.");
            if (!approvals.Consume(req.OverwriteApprovalToken, target.Id, name))
                throw new PlanViolationException("Overwrite refused: a valid, unexpired administrator approval token is required.");
            allowReplace = true;
            await ctx.Audit.WriteAsync(req.RequestedBy, "RestoreOverwriteApproved", $"{target.DisplayName}/{name}", null, true, ct).ConfigureAwait(false);
        }

        var analysis = await AnalyzeAsync(req.Source, target.Id, ct).ConfigureAwait(false);
        if (!analysis.Plan.IsValid) throw new PlanViolationException(analysis.Plan.Error!);
        if (analysis.AvailableStagingBytes > 0 && analysis.AvailableStagingBytes < analysis.RequiredStagingBytes)
            throw new InsufficientSpaceException($"Not enough staging space to prepare the restore: {Format.Bytes(analysis.RequiredStagingBytes)} needed, {Format.Bytes(analysis.AvailableStagingBytes)} free.");

        var op = new RestoreOperation
        {
            BackupId = analysis.Plan.Sequence[0].Id, TargetServerId = target.Id, TargetDatabaseName = name, IsRestoreTest = req.IsRestoreTest,
            Status = JobStatus.Running, Stage = "Preparing", RequestedBy = req.RequestedBy, StartedUtc = ctx.Clock.UtcNow,
        };
        await SaveOp(op).ConfigureAwait(false);
        await ctx.Audit.WriteAsync(req.RequestedBy, req.IsRestoreTest ? "RestoreTestStarted" : "RestoreStarted", $"{target.DisplayName}/{name}",
            $"sequence: {string.Join(", ", analysis.Plan.Sequence.Select(s => s.FileName))}; point in time: {req.Source.PointInTimeUtc:u}", true, ct).ConfigureAwait(false);

        var settings = await ctx.GetEngineSettingsAsync(ct).ConfigureAwait(false);
        var work = Path.Combine(settings.StagingFolder, "restore-" + op.Id.ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var placed = new List<string>();
        try
        {
            var serverPaths = new List<string>();
            var i = 0;
            foreach (var record in analysis.Plan.Sequence)
            {
                i++;
                op.Stage = $"Preparing {i}/{analysis.Plan.Sequence.Count}: {record.FileName}";
                await SaveOp(op).ConfigureAwait(false);
                var bak = await PrepareBakAsync(record, req.Source.PreferredDestinationId, work, ct).ConfigureAwait(false);
                // Place it where the target SQL Server can read it.
                var fileName = $"SkyNovaRestore_{op.Id.ToString("N")[..8]}_{i:00}_{Path.GetFileName(bak)}";
                var centerPath = PathMapper.CenterPathFor(target, fileName);
                if (target.StagingMode == StagingMode.SameMachine && Path.GetFullPath(PathMapper.CenterFolder(target)) == Path.GetFullPath(work)) centerPath = bak;
                else await FileOps.CopyWithHashAsync(bak, centerPath, null, ct).ConfigureAwait(false);
                placed.Add(centerPath);
                serverPaths.Add(PathMapper.ServerPathFor(target, fileName));
                FileOps.TryDelete(bak);
            }

            op.Stage = "Restoring";
            await SaveOp(op).ConfigureAwait(false);
            var full = analysis.Plan.Sequence[0];
            DateTime? stopAt = null;
            if (analysis.Plan.StopAt is not null && req.Source.PointInTimeUtc is { } pit)
            {
                var offset = TimeSpan.FromMinutes(full.ServerUtcOffsetMinutes ?? (int)TimeZoneInfo.Local.GetUtcOffset(pit).TotalMinutes);
                stopAt = pit.ToOffset(offset).DateTime;
            }
            var started = ctx.Clock.UtcNow;
            await ctx.Sql.RestoreAsync(target, new SqlRestoreRequest
            {
                TargetDatabaseName = name, ServerSidePaths = serverPaths, // physical names are derived from the TARGET name (never the source files)
                DataFolder = req.DataFolder ?? analysis.DefaultDataFolder, LogFolder = req.LogFolder ?? analysis.DefaultLogFolder,
                StopAt = stopAt, LeaveRestoring = req.LeaveRestoring, AllowReplaceExisting = allowReplace, Checksum = full.HasChecksum,
            }, new Progress<SqlProgress>(p => { op.Stage = $"Restoring {p.Percent:0}%"; ctx.Events.RestoreChanged(op); }), ct).ConfigureAwait(false);

            op.DurationSeconds = (ctx.Clock.UtcNow - started).TotalSeconds;
            op.Status = JobStatus.Completed;
            op.Stage = "Completed";
            await ctx.Audit.WriteAsync(req.RequestedBy, req.IsRestoreTest ? "RestoreTestRestored" : "RestoreCompleted", $"{target.DisplayName}/{name}", $"{op.DurationSeconds:0}s", true, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            op.Status = ex is OperationCanceledException ? JobStatus.Cancelled : JobStatus.Failed;
            op.ErrorMessage = ex.Message;
            op.Stage = "Failed";
            await ctx.Audit.WriteAsync(req.RequestedBy, "RestoreFailed", $"{target.DisplayName}/{name}", ex.Message, false, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            op.FinishedUtc = ctx.Clock.UtcNow;
            await SaveOp(op).ConfigureAwait(false);
            foreach (var p in placed) FileOps.TryDelete(p);
            try { Directory.Delete(work, true); } catch { /* ignore */ }
        }
        return op;
    }

    private async Task SaveOp(RestoreOperation op)
    {
        await ctx.Catalog.UpsertRestoreOperationAsync(op, CancellationToken.None).ConfigureAwait(false);
        ctx.Events.RestoreChanged(op);
    }

    /// <summary>Location preference: explicit choice, then local, network, USB, cloud (fastest/cheapest first).</summary>
    public async Task<(BackupLocation Location, StorageDestination Destination)> ChooseLocationAsync(BackupRecord record, Guid? preferred, CancellationToken ct)
    {
        var candidates = new List<(BackupLocation, StorageDestination)>();
        foreach (var l in record.Locations.Where(l => l.DeletedUtc is null && l.Status is TransferStatus.Completed or TransferStatus.Verified))
            if (await ctx.Destinations.GetAsync(l.DestinationId, ct).ConfigureAwait(false) is { Enabled: true } d) candidates.Add((l, d));
        if (candidates.Count == 0) throw new InvalidOperationException($"No available copy of {record.FileName} (all locations deleted or disabled).");
        return candidates.OrderBy(c => c.Item2.Id == preferred ? -1 : Math.Min(3, (int)c.Item2.Kind)).First();
    }

    /// <summary>Fetches + verifies + decrypts + decompresses one backup; returns the local .bak/.trn path with a verified hash.</summary>
    public async Task<string> PrepareBakAsync(BackupRecord record, Guid? preferredDestination, string workFolder, CancellationToken ct)
    {
        Exception? last = null;
        var tried = new HashSet<Guid>();
        // Try every location until one yields a verified file (a corrupt copy on one medium must not block the restore).
        while (true)
        {
            BackupLocation loc; StorageDestination dest;
            try
            {
                var copy = new BackupRecord { Locations = record.Locations.Where(l => !tried.Contains(l.Id)).ToList(), FileName = record.FileName };
                (loc, dest) = await ChooseLocationAsync(copy, preferredDestination, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (last is not null) { throw new IntegrityException($"Every copy of {record.FileName} failed verification. Last error: {last.Message}"); }
            tried.Add(loc.Id);
            var artifact = Path.Combine(workFolder, record.FileName);
            try
            {
                FileOps.TryDelete(artifact);
                await ctx.Storage.Get(dest.Kind).DownloadAsync(dest, new RemoteRef(loc.Path, loc.RemoteId), artifact, null, ct).ConfigureAwait(false);
                var hash = await FileOps.Sha256Async(artifact, null, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(record.FinalSha256) && !hash.Equals(record.FinalSha256, StringComparison.OrdinalIgnoreCase))
                    throw new IntegrityException($"SHA-256 mismatch for the copy on {dest.Name}: the file is corrupted or was modified.");

                var current = artifact;
                if (record.ArchiveEncrypted)
                {
                    var decrypted = current[..^ctx.Encryptor.Extension.Length];
                    FileOps.TryDelete(decrypted);
                    await ctx.Encryptor.DecryptAsync(current, decrypted, null, ct).ConfigureAwait(false);
                    FileOps.TryDelete(current);
                    current = decrypted;
                }
                if (record.ArchiveFormat is not (ArchiveFormat.None or ArchiveFormat.NativeOnly))
                {
                    var engine = ctx.Engine(record.ArchiveFormat) ?? throw new PlanViolationException($"No {record.ArchiveFormat} engine is installed to decompress {record.FileName}.");
                    var bak = current[..^engine.Extension.Length];
                    FileOps.TryDelete(bak);
                    var (free, _) = DiskSpace.Get(workFolder);
                    if (free is { } fr && fr < record.BackupSizeBytes) throw new InsufficientSpaceException($"Not enough space to decompress {record.FileName}: {Format.Bytes(record.BackupSizeBytes)} needed, {Format.Bytes(fr)} free.");
                    await engine.DecompressAsync(current, bak, null, ct).ConfigureAwait(false);
                    FileOps.TryDelete(current);
                    current = bak;
                }
                if (!string.IsNullOrEmpty(record.BackupSha256))
                {
                    var bakHash = await FileOps.Sha256Async(current, null, ct).ConfigureAwait(false);
                    if (!bakHash.Equals(record.BackupSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IntegrityException($"The extracted backup's SHA-256 does not match the catalog ({record.FileName}).");
                }
                return current;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not PlanViolationException)
            {
                last = ex;
                foreach (var f in Directory.EnumerateFiles(workFolder, Path.GetFileNameWithoutExtension(record.BackupFileName) + "*")) FileOps.TryDelete(f);
            }
        }
    }
}
