using System.Text.Json;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Compression;
using SkyNova.Core.Model;
using SkyNova.Core.Naming;
using SkyNova.Core.Scheduling;
using CompressionLevel = SkyNova.Core.Model.CompressionLevel;

namespace SkyNova.Engine;

/// <summary>
/// Executes one backup job through the lifecycle:
/// connect → validate → pre-check → BACKUP → VERIFYONLY/HEADERONLY → stage to the Backup Center → SHA-256 →
/// analyze → compress → verify archive (decompress + hash) → encrypt → transfer → verify destinations → catalog →
/// retention → notify. Each stage is persisted before it runs so a crash or reboot resumes from the same stage
/// without re-running completed work, and without duplicating a backup (see <see cref="BackupStageAsync"/>).
/// </summary>
public sealed class BackupPipeline(EngineContext ctx, TransferService transfers, CatalogService catalogService, RetentionService retention, NotificationService notify)
{
    public sealed record JobOutcome(JobStatus Status, string? Message);

    public async Task<JobOutcome> RunAsync(BackupJob job, CancellationToken ct)
    {
        var server = await ctx.Servers.GetAsync(job.ServerId, ct).ConfigureAwait(false)
                     ?? throw new PlanViolationException("The SQL Server registration no longer exists.");
        if (!server.Enabled) throw new PlanViolationException($"Server '{server.DisplayName}' is disabled.");
        var plan = await ResolvePlanAsync(job, ct).ConfigureAwait(false);
        var settings = await ctx.GetEngineSettingsAsync(ct).ConfigureAwait(false);
        var tz = ScheduleCalculator.ResolveTimeZone(plan.TimeZoneId);

        job.StartedUtc ??= ctx.Clock.UtcNow;
        job.BackupTimestampLocal ??= TimeZoneInfo.ConvertTime(ctx.Clock.UtcNow, tz);
        job.PlanName ??= plan.Name;
        ctx.Progress.Begin(job, server.DisplayName);

        var stagingDir = Path.Combine(settings.StagingFolder, job.ShortId);
        Directory.CreateDirectory(stagingDir);

        if (job.Stage <= JobStage.PreChecking)
        {
            var skip = await PreCheckAsync(job, server, plan, settings, ct).ConfigureAwait(false);
            if (skip is not null) return new JobOutcome(JobStatus.Skipped, skip);
        }
        if (job.Stage <= JobStage.BackingUp) await BackupStageAsync(job, server, plan, ct).ConfigureAwait(false);
        if (job.Stage <= JobStage.VerifyingSqlBackup) await VerifySqlStageAsync(job, server, plan, ct).ConfigureAwait(false);
        if (job.Stage <= JobStage.Hashing) await StageToCenterAsync(job, server, stagingDir, ct).ConfigureAwait(false);
        if (job.Stage <= JobStage.Compressing) await CompressStageAsync(job, server, plan, settings, ct).ConfigureAwait(false);
        if (job.Stage <= JobStage.Encrypting) await EncryptStageAsync(job, plan, settings, ct).ConfigureAwait(false);

        if (job.Stage <= JobStage.VerifyingDestinations)
        {
            await SetStageAsync(job, JobStage.Transferring, "Distributing to destinations").ConfigureAwait(false);
            await catalogService.WriteManifestAsync(job, server, ct).ConfigureAwait(false);
            await transfers.RunForJobAsync(job, plan, server, ct).ConfigureAwait(false);
        }

        await SetStageAsync(job, JobStage.Cataloging, "Updating backup catalog").ConfigureAwait(false);
        var state = await transfers.EvaluateAsync(job, plan, ct).ConfigureAwait(false);
        if (state.AnySucceeded) await catalogService.UpsertFromJobAsync(job, server, plan, ct).ConfigureAwait(false);

        if (state.AllRequiredSucceeded)
        {
            await SetStageAsync(job, JobStage.Retention, "Applying retention policy").ConfigureAwait(false);
            try { await retention.ApplyForDatabaseAsync(plan, server, job.DatabaseName, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ctx.LogAsync(job, Severity.Warning, "Retention could not be applied: " + ex.Message, ct).ConfigureAwait(false);
            }
            if (state.AllTerminal) await CleanupAsync(job, server, settings).ConfigureAwait(false);
        }

        await SetStageAsync(job, JobStage.Notifying).ConfigureAwait(false);
        JobOutcome outcome;
        if (state.AllRequiredSucceeded && state.AllSucceeded) outcome = new JobOutcome(JobStatus.Completed, null);
        else if (state.AnySucceeded) outcome = new JobOutcome(JobStatus.PartialSuccess, state.Summary);
        else outcome = new JobOutcome(JobStatus.Failed, state.Summary);
        await SetStageAsync(job, JobStage.Done).ConfigureAwait(false);
        return outcome;
    }

    private async Task<BackupPlan> ResolvePlanAsync(BackupJob job, CancellationToken ct)
    {
        if (job.PlanId is { } pid && await ctx.Plans.GetAsync(pid, ct).ConfigureAwait(false) is { } p) return p;
        throw new PlanViolationException("The job's backup plan no longer exists; destinations and compression settings are unknown.");
    }

    private async Task SetStageAsync(BackupJob job, JobStage stage, string? message = null)
    {
        job.Stage = stage;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
        ctx.Progress.Stage(job.Id, stage, message);
        if (message is not null) await ctx.LogAsync(job, Severity.Info, message).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ pre-check

    private async Task<string?> PreCheckAsync(BackupJob job, SqlServerRegistration server, BackupPlan plan, EngineSettings settings, CancellationToken ct)
    {
        await SetStageAsync(job, JobStage.Connecting, $"Connecting to {server.DisplayName} ({server.DataSource})").ConfigureAwait(false);
        var db = await ctx.Sql.GetDatabaseAsync(server, job.DatabaseName, ct).ConfigureAwait(false)
                 ?? throw new PlanViolationException($"Database '{job.DatabaseName}' was not found on {server.DisplayName} (it may have been dropped or renamed).");

        await SetStageAsync(job, JobStage.PreChecking, "Validating database, permissions and storage").ConfigureAwait(false);
        if (!string.Equals(db.State, "ONLINE", StringComparison.OrdinalIgnoreCase))
            throw new PlanViolationException($"Database '{db.Name}' is {db.State}; only ONLINE databases can be backed up.");
        if (db.Name.Equals("tempdb", StringComparison.OrdinalIgnoreCase))
            throw new PlanViolationException("tempdb cannot be backed up.");

        var consent = plan.ChainImpactAcknowledged || job.IsManual && job.OperatorConfirmed;
        if (job.BackupType == BackupType.Log)
        {
            if (string.Equals(db.RecoveryModel, "SIMPLE", StringComparison.OrdinalIgnoreCase))
            {
                await ctx.LogAsync(job, Severity.Warning, $"Skipped: '{db.Name}' uses the SIMPLE recovery model, so transaction log backups are not possible. SkyNova never changes recovery models.", ct).ConfigureAwait(false);
                return "Database uses the SIMPLE recovery model (log backup not applicable).";
            }
            if (!consent) throw new PlanViolationException("Transaction log backups affect the existing log chain. Acknowledge the chain impact in the plan before enabling them.");
            if (db.LastFullBackupUtc is null)
                throw new PlanViolationException($"'{db.Name}' has never had a full backup; a log backup is impossible until a full backup exists.");
        }
        if (job.BackupType == BackupType.Differential)
        {
            if (!consent) throw new PlanViolationException("Differential backups depend on a non-copy-only full backup. Acknowledge the chain impact in the plan first.");
            var baseFull = await ctx.Sql.GetLastNonCopyOnlyFullAsync(server, db.Name, ct).ConfigureAwait(false);
            if (baseFull is null)
                throw new PlanViolationException($"'{db.Name}' has no non-copy-only full backup to serve as differential base. Schedule a full (non copy-only) backup in this plan first.");
        }
        if (job.BackupType == BackupType.Full && !job.CopyOnly && !consent)
            throw new PlanViolationException("A non-copy-only full backup resets the differential base used by other backup tools. Use copy-only or acknowledge the chain impact in the plan.");
        if (db.IsInAvailabilityGroup && job.BackupType == BackupType.Full && !job.CopyOnly)
            await ctx.LogAsync(job, Severity.Warning, "Database is in an availability group: non-copy-only fulls are only allowed on the primary replica.", ct).ConfigureAwait(false);

        job.DatabaseSizeBytes = db.TotalSizeBytes;

        // Space pre-checks (conservative: used data size, never less than 64 MB).
        var expected = Math.Max(64L * 1024 * 1024, db.UsedDataBytes > 0 ? db.UsedDataBytes : db.DataSizeBytes);
        if (job.BackupType == BackupType.Log) expected = Math.Max(64L * 1024 * 1024, db.LogSizeBytes);
        var centerFolder = PathMapper.CenterFolder(server);
        var (shareFree, _) = DiskSpace.Get(centerFolder);
        if (shareFree is { } sf && sf < expected)
            throw new InsufficientSpaceException($"The backup staging share {centerFolder} has {Fmt(sf)} free; about {Fmt(expected)} is needed.");
        Directory.CreateDirectory(settings.StagingFolder);
        var (stageFree, _) = DiskSpace.Get(settings.StagingFolder);
        var stageNeed = (long)(expected * settings.StagingSpaceFactor) + settings.StagingMinimumFreeBytes;
        if (stageFree is { } st && st < stageNeed)
            throw new InsufficientSpaceException($"The local staging folder {settings.StagingFolder} has {Fmt(st)} free; {Fmt(stageNeed)} is required (backup + safety margin).");
        if (settings.StagingLimitBytes > 0)
        {
            var used = Directory.Exists(settings.StagingFolder)
                ? new DirectoryInfo(settings.StagingFolder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
            if (used + expected > settings.StagingLimitBytes)
                throw new InsufficientSpaceException($"Staging limit reached ({Fmt(used)} used of {Fmt(settings.StagingLimitBytes)}).");
        }
        return null;
    }

    // ------------------------------------------------------------------ BACKUP

    private async Task BackupStageAsync(BackupJob job, SqlServerRegistration server, BackupPlan plan, CancellationToken ct)
    {
        var snapshot = await ctx.Servers.GetSnapshotAsync(server.Id, ct).ConfigureAwait(false);
        if (job.BaseFileName is null)
        {
            var naming = new NamingContext(server.DisplayName, server.InstanceLabel, job.DatabaseName, job.BackupTimestampLocal!.Value,
                job.BackupType, job.CopyOnly, plan.Compression.UseNativeCompression && snapshot?.SupportsNativeCompression != false, job.ShortId);
            var baseName = FileNameTemplate.RenderBaseName(plan.FileNameTemplate, naming);
            var ext = FileNameTemplate.ExtensionFor(job.BackupType);
            // A name must be unique on the staging share AND among this database's existing backups (catalog + other jobs),
            // otherwise two backups taken in the same second would collide on the destinations (which never overwrite).
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in await ctx.Catalog.QueryAsync(new CatalogQuery { ServerId = job.ServerId, DatabaseName = job.DatabaseName, FromUtc = ctx.Clock.UtcNow.AddDays(-2), IncludeDeleted = true, Take = 10_000 }, ct).ConfigureAwait(false))
                taken.Add(r.BackupFileName);
            foreach (var j in await ctx.Jobs.QueryAsync(new JobQuery { ServerId = job.ServerId, DatabaseName = job.DatabaseName, FromUtc = ctx.Clock.UtcNow.AddDays(-2), Take = 10_000 }, ct).ConfigureAwait(false))
                if (j.Id != job.Id && j.BaseFileName is not null) taken.Add(j.BaseFileName + FileNameTemplate.ExtensionFor(j.BackupType));
            var unique = PathSanitizer.MakeUnique(baseName, ext, f => taken.Contains(f) ||
                File.Exists(PathMapper.CenterPathFor(server, f)) || File.Exists(PathMapper.CenterPathFor(server, f + FileNameTemplate.PartialSuffix)));
            job.BaseFileName = unique[..^ext.Length];
            job.ServerSideBackupPath = PathMapper.ServerPathFor(server, unique);
            job.CenterSideBackupPath = PathMapper.CenterPathFor(server, unique);
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
        }

        var serverPart = job.ServerSideBackupPath + FileNameTemplate.PartialSuffix;
        var centerPart = job.CenterSideBackupPath + FileNameTemplate.PartialSuffix;

        if (File.Exists(job.CenterSideBackupPath))
        {
            // A previous attempt already completed and renamed the file.
            job.Stage = JobStage.VerifyingSqlBackup;
            return;
        }

        if (job.Stage == JobStage.BackingUp && File.Exists(centerPart))
        {
            // Resuming after a crash during BACKUP. If SQL Server actually finished (the connection died afterwards), the
            // file is a complete backup – re-running it would, for LOG backups, silently break the log chain. Check first.
            try
            {
                var headers = await ctx.Sql.ReadHeaderAsync(server, serverPart, ct).ConfigureAwait(false);
                if (headers.Count > 0 && headers[0].DatabaseName.Equals(job.DatabaseName, StringComparison.OrdinalIgnoreCase))
                {
                    await ctx.LogAsync(job, Severity.Info, "Found a completed backup from the interrupted attempt; it will be verified instead of taking a new backup.", ct).ConfigureAwait(false);
                    job.Stage = JobStage.VerifyingSqlBackup;
                    await ctx.SaveJobAsync(job).ConfigureAwait(false);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await ctx.LogAsync(job, Severity.Warning, "The partial backup file from the interrupted attempt is incomplete and will be replaced.", ct).ConfigureAwait(false);
            }
            FileOps.TryDelete(centerPart);
        }

        var native = plan.Compression.UseNativeCompression && snapshot?.SupportsNativeCompression != false;
        var typeText = job.BackupType switch { BackupType.Full => job.CopyOnly ? "copy-only FULL" : "FULL", BackupType.Differential => "DIFFERENTIAL", _ => "LOG" };
        await SetStageAsync(job, JobStage.BackingUp, $"BACKUP {typeText} of [{job.DatabaseName}] → {job.ServerSideBackupPath} (native compression: {(native ? "on" : "off")}, checksum: {(plan.Verification.BackupWithChecksum ? "on" : "off")})").ConfigureAwait(false);
        var started = ctx.Clock.UtcNow;
        var result = await ctx.Sql.BackupAsync(server, new SqlBackupRequest
        {
            DatabaseName = job.DatabaseName,
            BackupType = job.BackupType,
            CopyOnly = job.BackupType == BackupType.Full && job.CopyOnly,
            ServerSidePath = serverPart,
            Compression = native,
            Checksum = plan.Verification.BackupWithChecksum,
            EncryptionCertificate = string.IsNullOrWhiteSpace(plan.Encryption.SqlServerCertificateName) ? null : plan.Encryption.SqlServerCertificateName,
            EncryptionAlgorithm = plan.Encryption.SqlServerAlgorithm,
            MaxTransferSize = plan.Compression.MaxTransferSize,
            Description = $"SkyNova Backup Center job {job.ShortId}",
        }, new Progress<SqlProgress>(p => ctx.Progress.Percent(job.Id, p.Percent, p.Message)), ct).ConfigureAwait(false);

        job.NativeCompressionUsed = result.Compressed;
        job.SqlUncompressedBytes = result.UncompressedSize;
        job.SqlStartUtc = result.StartUtc == default ? started : result.StartUtc;
        job.SqlEndUtc = result.EndUtc == default ? ctx.Clock.UtcNow : result.EndUtc;
        job.Verification |= BackupVerificationState.BackupCreated;
        await ctx.LogAsync(job, Severity.Success,
            $"SQL backup finished in {(ctx.Clock.UtcNow - started):hh\\:mm\\:ss}: {Fmt(result.UncompressedSize ?? 0)} data → {Fmt(result.CompressedSize ?? result.UncompressedSize ?? 0)} file.", ct).ConfigureAwait(false);
        job.Stage = JobStage.VerifyingSqlBackup;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
    }

    private async Task VerifySqlStageAsync(BackupJob job, SqlServerRegistration server, BackupPlan plan, CancellationToken ct)
    {
        var serverPart = job.ServerSideBackupPath + FileNameTemplate.PartialSuffix;
        var centerPart = job.CenterSideBackupPath + FileNameTemplate.PartialSuffix;
        var renamed = File.Exists(job.CenterSideBackupPath) && !File.Exists(centerPart);
        var serverPath = renamed ? job.ServerSideBackupPath! : serverPart;

        await SetStageAsync(job, JobStage.VerifyingSqlBackup, plan.Verification.RestoreVerifyOnly ? "RESTORE VERIFYONLY WITH CHECKSUM" : "Reading backup header").ConfigureAwait(false);
        if (plan.Verification.RestoreVerifyOnly)
        {
            await ctx.Sql.VerifyBackupAsync(server, serverPath, plan.Verification.BackupWithChecksum,
                new Progress<SqlProgress>(p => ctx.Progress.Percent(job.Id, p.Percent, p.Message)), ct).ConfigureAwait(false);
            job.Verification |= BackupVerificationState.BackupVerified;
        }
        var headers = await ctx.Sql.ReadHeaderAsync(server, serverPath, ct).ConfigureAwait(false);
        if (headers.Count == 0) throw new IntegrityException("RESTORE HEADERONLY returned no backup sets.");
        var h = headers[^1];
        if (!h.DatabaseName.Equals(job.DatabaseName, StringComparison.OrdinalIgnoreCase))
            throw new IntegrityException($"Backup header names database '{h.DatabaseName}', expected '{job.DatabaseName}'.");
        var files = await ctx.Sql.ReadFileListAsync(server, serverPath, ct).ConfigureAwait(false);
        job.SqlHeaderJson = JsonSerializer.Serialize(h);
        job.FileListJson = JsonSerializer.Serialize(files);
        job.NativeCompressionUsed = h.CompressedBackupSize is { } cbs && cbs < h.BackupSize;
        job.SqlUncompressedBytes ??= h.BackupSize;
        job.Verification |= BackupVerificationState.BackupCreated;
        if (h.IsEncrypted) job.DecisionLog = AppendLine(job.DecisionLog, "Backup is encrypted by SQL Server (certificate).");

        if (!renamed)
        {
            // Atomic commit of the finished .bak: only now does the file get its final name.
            File.Move(centerPart, job.CenterSideBackupPath!, overwrite: false);
        }
        job.BackupSizeBytes = new FileInfo(job.CenterSideBackupPath!).Length;
        job.Stage = JobStage.Staging;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ staging + hash

    private async Task StageToCenterAsync(BackupJob job, SqlServerRegistration server, string stagingDir, CancellationToken ct)
    {
        var fileName = Path.GetFileName(job.CenterSideBackupPath!);
        var staged = Path.Combine(stagingDir, fileName);
        if (job.StagedArtifactPath is null || job.Stage <= JobStage.Staging)
        {
            var size = job.BackupSizeBytes ?? FileOps.SizeOrZero(job.CenterSideBackupPath);
            if (File.Exists(staged)) File.Delete(staged); // a previous attempt may have left an unverified copy
            ctx.Progress.Stage(job.Id, JobStage.Staging, $"Copying {Fmt(size)} to the Backup Center staging folder", size);
            job.Stage = JobStage.Staging;
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            await ctx.LogAsync(job, Severity.Info, $"Transferring backup from {server.DisplayName} staging share to {staged}", ct).ConfigureAwait(false);
            var (sha, len) = await FileOps.CopyWithHashAsync(job.CenterSideBackupPath!, staged, new Progress<long>(b => ctx.Progress.Bytes(job.Id, b)), ct).ConfigureAwait(false);
            if (len != size) throw new IntegrityException($"Copied {len} bytes but the source has {size} bytes.");

            // Re-read the written copy from disk to prove the staged file is identical to what was read.
            job.Stage = JobStage.Hashing;
            ctx.Progress.Stage(job.Id, JobStage.Hashing, "Verifying SHA-256 of the staged copy", len);
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            var check = await FileOps.Sha256Async(staged, new Progress<long>(b => ctx.Progress.Bytes(job.Id, b)), ct).ConfigureAwait(false);
            if (!string.Equals(sha, check, StringComparison.Ordinal))
            {
                FileOps.TryDelete(staged);
                throw new IntegrityException("SHA-256 of the staged copy does not match the bytes read from the source share.");
            }
            job.BackupSha256 = sha;
            job.BackupSizeBytes = len;
            job.StagedArtifactPath = staged;
            job.ArtifactFileName = fileName;
            job.ArchiveFormatUsed = ArchiveFormat.None;
            await ctx.LogAsync(job, Severity.Success, $"Staged and hashed: SHA-256 {sha[..16]}…, {Fmt(len)}", ct).ConfigureAwait(false);
        }
        job.Stage = JobStage.AnalyzingCompression;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ compression

    private async Task CompressStageAsync(BackupJob job, SqlServerRegistration server, BackupPlan plan, EngineSettings settings, CancellationToken ct)
    {
        var bakPath = Path.Combine(Path.GetDirectoryName(job.StagedArtifactPath!)!, Path.GetFileName(job.CenterSideBackupPath!));
        if (!File.Exists(bakPath)) throw new IntegrityException("The staged .bak file is missing; the job must restart from the backup stage.");

        // Resuming after the archive was already verified: nothing to do.
        if (job.Stage > JobStage.VerifyingArchive) return;

        await SetStageAsync(job, JobStage.AnalyzingCompression, "Analyzing compression options").ConfigureAwait(false);
        var header = job.SqlHeaderJson is null ? null : JsonSerializer.Deserialize<BackupHeader>(job.SqlHeaderJson);
        var history = (await ctx.Catalog.QueryAsync(new CatalogQuery { ServerId = server.Id, DatabaseName = job.DatabaseName, Take = 20 }, ct).ConfigureAwait(false))
            .Where(r => r.ArchiveFormat is not ArchiveFormat.None and not ArchiveFormat.NativeOnly && r.CompressionSeconds is > 0)
            .Select(r => new CompressionHistoryEntry(r.ArchiveFormat, r.CompressionLevel ?? CompressionLevel.Balanced, r.BackupSizeBytes,
                r.FinalSizeBytes, r.CompressionSeconds ?? 0, r.NativeCompressed))
            .ToList();
        double? sample = null;
        if (plan.Compression.Format is not (ArchiveFormat.None or ArchiveFormat.NativeOnly) && history.Count == 0)
        {
            try { sample = await ctx.Sampler.EstimateSavingsPercentAsync(bakPath, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { await ctx.LogAsync(job, Severity.Warning, "Sampling failed: " + ex.Message, ct).ConfigureAwait(false); }
        }
        var (free, _) = DiskSpace.Get(settings.StagingFolder);
        var next = NextRunForSameDatabase(plan, job);
        var effective = new CompressionSettings
        {
            UseNativeCompression = plan.Compression.UseNativeCompression, Format = plan.Compression.Format, Level = plan.Compression.Level,
            MinimumAdditionalSavingsPercent = plan.Compression.MinimumAdditionalSavingsPercent,
            MaxThreads = plan.Compression.MaxThreads > 0 ? plan.Compression.MaxThreads : settings.CompressionThreads,
            MaxMemoryMb = plan.Compression.MaxMemoryMb > 0 ? plan.Compression.MaxMemoryMb : settings.CompressionMaxMemoryMb,
            LowPriority = plan.Compression.LowPriority || settings.LowPriorityCompression,
        };
        var decision = SmartCompressionAdvisor.Decide(effective, new CompressionContext
        {
            BackupFileBytes = job.BackupSizeBytes ?? FileOps.SizeOrZero(bakPath),
            DatabaseBytes = job.DatabaseSizeBytes ?? 0,
            NativeCompressed = job.NativeCompressionUsed,
            SqlEncrypted = header?.IsEncrypted == true,
            AvailableMemoryBytes = ResourceProbe.AvailableMemoryBytes(),
            StagingFreeBytes = free ?? 0,
            SampleSavingsPercent = sample,
            History = history,
            TimeBudget = next is null ? null : next - ctx.Clock.UtcNow,
        });
        foreach (var r in decision.Reasons) job.DecisionLog = AppendLine(job.DecisionLog, r);
        await ctx.LogAsync(job, Severity.Info, "Compression decision: " + string.Join(" ", decision.Reasons), ct).ConfigureAwait(false);

        if (!decision.Compress)
        {
            job.ArchiveFormatUsed = plan.Compression.Format == ArchiveFormat.NativeOnly ? ArchiveFormat.NativeOnly : ArchiveFormat.None;
            job.StagedArtifactPath = bakPath;
            job.ArtifactFileName = Path.GetFileName(bakPath);
            job.Stage = JobStage.Encrypting;
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            return;
        }

        var engine = ctx.Engine(decision.Format);
        var format = decision.Format;
        if (engine is null || !engine.IsAvailable)
        {
            var fallback = ctx.Engine(ArchiveFormat.Zstd);
            if (fallback is null || !fallback.IsAvailable) throw new PlanViolationException($"Compression engine {decision.Format} is not available: {engine?.UnavailableReason ?? "not installed"}.");
            await ctx.LogAsync(job, Severity.Warning, $"{decision.Format} engine unavailable ({engine?.UnavailableReason ?? "not installed"}); using Zstandard instead.", ct).ConfigureAwait(false);
            engine = fallback; format = ArchiveFormat.Zstd;
        }

        var archivePath = bakPath + engine.Extension;
        FileOps.TryDelete(archivePath); // an archive left by a crash was never verified – rebuild it
        await ctx.Limits.Compression.EnterAsync(ct).ConfigureAwait(false);
        CompressionResult result;
        try
        {
            ctx.Progress.Stage(job.Id, JobStage.Compressing, $"Compressing with {format} / {decision.Level}", job.BackupSizeBytes ?? 0);
            job.Stage = JobStage.Compressing;
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            result = await engine.CompressAsync(bakPath, archivePath, new CompressionOptions
            {
                Level = decision.Level, Threads = effective.MaxThreads, MaxMemoryMb = effective.MaxMemoryMb, LowPriority = effective.LowPriority,
            }, new Progress<long>(b => ctx.Progress.Bytes(job.Id, b)), ct).ConfigureAwait(false);
        }
        finally { ctx.Limits.Compression.Exit(); }

        job.CompressionSeconds = result.Duration.TotalSeconds;
        job.CompressionCpuPercent = result.CpuPercent;
        job.CompressionPeakMemoryBytes = result.PeakMemoryBytes;
        job.Verification |= BackupVerificationState.BackupCompressed;

        // Verify: decompress into a hashing sink and compare with the .bak SHA-256.
        job.Stage = JobStage.VerifyingArchive;
        ctx.Progress.Stage(job.Id, JobStage.VerifyingArchive, "Testing archive: decompressing and comparing SHA-256", job.BackupSizeBytes ?? 0);
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
        var (hash, length) = await engine.HashDecompressedAsync(archivePath, new Progress<long>(b => ctx.Progress.Bytes(job.Id, b)), ct).ConfigureAwait(false);
        if (!string.Equals(hash, job.BackupSha256, StringComparison.OrdinalIgnoreCase) || length != job.BackupSizeBytes)
        {
            FileOps.TryDelete(archivePath);
            throw new IntegrityException($"Archive verification failed: the decompressed data does not match the original backup (SHA-256 {hash[..12]}… vs {job.BackupSha256![..12]}…).");
        }
        job.Verification |= BackupVerificationState.ArchiveVerified;

        var saving = 100.0 * (1 - (double)result.OutputBytes / Math.Max(1, result.InputBytes));
        if (!SmartCompressionAdvisor.IsWorthKeeping(result.InputBytes, result.OutputBytes, effective.MinimumAdditionalSavingsPercent))
        {
            await ctx.LogAsync(job, Severity.Info, $"Archive saved only {saving:0.0}% (< {effective.MinimumAdditionalSavingsPercent:0.#}% threshold); keeping the native .bak.", ct).ConfigureAwait(false);
            FileOps.TryDelete(archivePath);
            job.Verification &= ~(BackupVerificationState.BackupCompressed | BackupVerificationState.ArchiveVerified);
            job.ArchiveFormatUsed = plan.Compression.UseNativeCompression ? ArchiveFormat.NativeOnly : ArchiveFormat.None;
            job.StagedArtifactPath = bakPath;
            job.ArtifactFileName = Path.GetFileName(bakPath);
        }
        else
        {
            await ctx.LogAsync(job, Severity.Success,
                $"Archive verified: {Fmt(result.InputBytes)} → {Fmt(result.OutputBytes)} ({saving:0.0}% extra saving) in {result.Duration:hh\\:mm\\:ss}, {result.InputBytes / 1048576.0 / Math.Max(0.001, result.Duration.TotalSeconds):0.0} MB/s.", ct).ConfigureAwait(false);
            job.ArchiveFormatUsed = format;
            job.CompressionLevelUsed = decision.Level;
            job.StagedArtifactPath = archivePath;
            job.ArtifactFileName = Path.GetFileName(archivePath);
        }
        job.Stage = JobStage.Encrypting;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
        // Only after the new state is durable: the archive was verified byte-for-byte, so the staged .bak is redundant.
        if (job.StagedArtifactPath != bakPath && !settings.KeepLocalBakAfterArchive) FileOps.TryDelete(bakPath);
    }

    private static DateTimeOffset? NextRunForSameDatabase(BackupPlan plan, BackupJob job)
    {
        var tz = ScheduleCalculator.ResolveTimeZone(plan.TimeZoneId);
        var from = job.ScheduledForUtc ?? DateTimeOffset.UtcNow;
        return plan.Schedules.Where(r => r.Enabled && r.BackupType == job.BackupType)
            .Select(r => ScheduleCalculator.GetNextOccurrence(r, from, tz)).Where(t => t is not null).Min();
    }

    // ------------------------------------------------------------------ encryption

    private async Task EncryptStageAsync(BackupJob job, BackupPlan plan, EngineSettings settings, CancellationToken ct)
    {
        if (!File.Exists(job.StagedArtifactPath))
            throw new IntegrityException("The staged artifact is missing; the job must restart.");
        if (plan.Encryption.EncryptArchive && !job.Encrypted)
        {
            if (string.IsNullOrWhiteSpace(plan.Encryption.KeyId)) throw new PlanViolationException("Archive encryption is enabled but no encryption key is selected in the plan.");
            var source = job.StagedArtifactPath!;
            var encrypted = source + ctx.Encryptor.Extension;
            FileOps.TryDelete(encrypted);
            ctx.Progress.Stage(job.Id, JobStage.Encrypting, "Encrypting with AES-256-GCM", FileOps.SizeOrZero(source));
            job.Stage = JobStage.Encrypting;
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            await ctx.Encryptor.EncryptAsync(source, encrypted, plan.Encryption.KeyId!, new Progress<long>(b => ctx.Progress.Bytes(job.Id, b)), ct).ConfigureAwait(false);
            await ctx.Encryptor.VerifyAsync(encrypted, ct).ConfigureAwait(false);
            job.Encrypted = true;
            job.EncryptionKeyId = plan.Encryption.KeyId;
            job.Verification |= BackupVerificationState.BackupEncrypted;
            job.StagedArtifactPath = encrypted;
            job.ArtifactFileName = Path.GetFileName(encrypted);
            await ctx.SaveJobAsync(job).ConfigureAwait(false);
            // The encrypted copy was fully authenticated; the plaintext is no longer needed (unless the user keeps the local .bak).
            var isBak = Path.GetFileName(source) == Path.GetFileName(job.CenterSideBackupPath!);
            if (!(isBak && settings.KeepLocalBakAfterArchive)) FileOps.TryDelete(source);
            await ctx.LogAsync(job, Severity.Success, $"Encrypted and authenticated (key {plan.Encryption.KeyId}).", ct).ConfigureAwait(false);
        }
        ctx.Progress.Stage(job.Id, JobStage.Hashing, "Computing SHA-256 of the final artifact", FileOps.SizeOrZero(job.StagedArtifactPath));
        job.ArtifactSha256 = job.ArchiveFormatUsed is ArchiveFormat.None or ArchiveFormat.NativeOnly && !job.Encrypted
            ? job.BackupSha256
            : await FileOps.Sha256Async(job.StagedArtifactPath!, new Progress<long>(b => ctx.Progress.Bytes(job.Id, b)), ct).ConfigureAwait(false);
        job.ArtifactSizeBytes = FileOps.SizeOrZero(job.StagedArtifactPath);
        job.Stage = JobStage.Transferring;
        await ctx.SaveJobAsync(job).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ cleanup

    /// <summary>Removes temporary copies once every required destination is verified. Never touches destination files.</summary>
    public async Task CleanupAsync(BackupJob job, SqlServerRegistration server, EngineSettings settings)
    {
        if (!settings.DeleteStagedArtifactsAfterSuccess) return;
        var dir = job.StagedArtifactPath is null ? null : Path.GetDirectoryName(job.StagedArtifactPath);
        FileOps.TryDelete(job.StagedArtifactPath);
        if (job.StagedArtifactPath is not null) FileOps.TryDelete(job.StagedArtifactPath + BackupManifest.Extension);
        if (!settings.KeepLocalBakAfterArchive && dir is not null && job.CenterSideBackupPath is not null)
            FileOps.TryDelete(Path.Combine(dir, Path.GetFileName(job.CenterSideBackupPath)));
        // The copy on the SQL Server staging share was created by us and is now redundant.
        FileOps.TryDelete(job.CenterSideBackupPath);
        if (dir is not null && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
        {
            try { Directory.Delete(dir); } catch { /* ignore */ }
        }
        await ctx.LogAsync(job, Severity.Info, "Temporary staging files removed.").ConfigureAwait(false);
    }

    private static string AppendLine(string? s, string line) => string.IsNullOrEmpty(s) ? line : s + "\n" + line;
    internal static string Fmt(long bytes) => Format.Bytes(bytes);
}

public static class Format
{
    public static string Bytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        double v = bytes;
        var u = 0;
        while (Math.Abs(v) >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} B" : $"{v:0.##} {units[u]}";
    }
}
