using System.Text.Json;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;
using SkyNova.Ipc.Contracts;
using SkyNova.Ipc.Transport;

namespace SkyNova.Ipc.Tests;

public class IpcJsonTests
{
    [Fact]
    public void Enums_are_serialized_as_strings()
    {
        var row = new DatabaseRow { Protection = ProtectionStatus.AtRisk, Info = new DatabaseInfo { Name = "Sales" } };
        var json = JsonSerializer.Serialize(row, IpcJson.Options);
        Assert.Contains("\"protection\":\"AtRisk\"", json);

        var req = new BackupNowRequest { BackupType = BackupType.Differential };
        Assert.Contains("\"backupType\":\"Differential\"", JsonSerializer.Serialize(req, IpcJson.Options));

        var caller = new CallerInfo { AccountName = @"CORP\bob", Role = UserRole.RestoreOperator };
        Assert.Contains("\"role\":\"RestoreOperator\"", JsonSerializer.Serialize(caller, IpcJson.Options));
    }

    [Fact]
    public void Flags_enums_are_serialized_as_names()
    {
        var job = new BackupJob { Verification = BackupVerificationState.BackupCreated | BackupVerificationState.ArchiveVerified };
        var json = JsonSerializer.Serialize(job, IpcJson.Options);
        Assert.Contains("\"verification\":\"BackupCreated, ArchiveVerified\"", json);
        Assert.Equal(job.Verification, JsonSerializer.Deserialize<BackupJob>(json, IpcJson.Options)!.Verification);
    }

    [Fact]
    public void Enum_strings_and_numbers_are_both_accepted_on_input()
    {
        Assert.Equal(UserRole.Administrator, JsonSerializer.Deserialize<CallerInfo>("{\"role\":\"Administrator\"}", IpcJson.Options)!.Role);
        Assert.Equal(UserRole.Administrator, JsonSerializer.Deserialize<CallerInfo>("{\"role\":\"administrator\"}", IpcJson.Options)!.Role);
        Assert.Equal(UserRole.BackupOperator, JsonSerializer.Deserialize<CallerInfo>("{\"role\":2}", IpcJson.Options)!.Role);
    }

    [Fact]
    public void Plan_round_trips_with_all_enum_fields()
    {
        var plan = new BackupPlan
        {
            Name = "P",
            Schedules = { new ScheduleRule { Kind = ScheduleKind.EveryHours, BackupType = BackupType.Log, DaysOfWeek = { DayOfWeek.Monday } } },
            Compression = { Format = ArchiveFormat.SevenZip, Level = CompressionLevel.Ultra },
            TransferMode = TransferMode.Sequential,
            MissedRunPolicy = MissedRunPolicy.Skip,
        };
        var json = JsonSerializer.Serialize(plan, IpcJson.Options);
        Assert.Contains("\"kind\":\"EveryHours\"", json);
        Assert.Contains("\"format\":\"SevenZip\"", json);
        Assert.Contains("\"Monday\"", json);
        Assert.Contains("\"transferMode\":\"Sequential\"", json);

        var back = JsonSerializer.Deserialize<BackupPlan>(json, IpcJson.Options)!;
        Assert.Equal(ScheduleKind.EveryHours, back.Schedules.Single().Kind);
        Assert.Equal(BackupType.Log, back.Schedules.Single().BackupType);
        Assert.Equal(new[] { DayOfWeek.Monday }, back.Schedules.Single().DaysOfWeek);
        Assert.Equal(CompressionLevel.Ultra, back.Compression.Level);
        Assert.Equal(TransferMode.Sequential, back.TransferMode);
        Assert.Equal(MissedRunPolicy.Skip, back.MissedRunPolicy);
    }

    [Fact]
    public void Service_event_round_trips_records_and_nested_enums()
    {
        var ev = new ServiceEvent
        {
            Kind = "progress",
            Progress = new JobProgress(Guid.NewGuid(), Guid.NewGuid(), "Sales", "Nightly", BackupType.Full, JobStage.Compressing, JobStatus.Running,
                42.5, 1e6, 100, 50, TimeSpan.FromSeconds(90), null, "NAS", "working"),
        };
        var json = JsonSerializer.Serialize(ev, IpcJson.Options);
        Assert.Contains("\"stage\":\"Compressing\"", json);
        Assert.Contains("\"status\":\"Running\"", json);
        var back = JsonSerializer.Deserialize<ServiceEvent>(json, IpcJson.Options)!;
        Assert.Equal(ev.Progress, back.Progress);
    }

    [Fact]
    public void Nulls_are_written_and_numbers_may_arrive_as_strings()
    {
        var json = JsonSerializer.Serialize(new CatalogQuery(), IpcJson.Options);
        Assert.Contains("\"serverId\":null", json);   // DefaultIgnoreCondition.Never
        var q = JsonSerializer.Deserialize<CatalogQuery>("{\"take\":\"25\",\"backupType\":\"Log\"}", IpcJson.Options)!;
        Assert.Equal(25, q.Take);
        Assert.Equal(BackupType.Log, q.BackupType);
    }
}
