namespace SkyNova.Core.Model;

/// <summary>Global engine/performance settings (stored as JSON under key "engine").</summary>
public sealed class EngineSettings
{
    public const string Key = "engine";

    public string StagingFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SkyNova", "Staging");
    public long StagingLimitBytes { get; set; }               // 0 = no limit
    public long StagingMinimumFreeBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    /// <summary>How many times the database size the staging volume must have free before a backup starts (before compression).</summary>
    public double StagingSpaceFactor { get; set; } = 1.1;

    public int MaxConcurrentBackups { get; set; } = 2;
    public int MaxConcurrentBackupsPerServer { get; set; } = 1;
    public int MaxConcurrentCompressions { get; set; } = 1;
    public int MaxConcurrentTransfers { get; set; } = 3;
    public int CompressionThreads { get; set; }               // 0 = auto
    public int CompressionMaxMemoryMb { get; set; }           // 0 = auto
    public bool LowPriorityCompression { get; set; } = true;
    public int GlobalBandwidthKBps { get; set; }              // 0 = unlimited

    public TimeSpan SchedulerTick { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan HealthProbeInterval { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan DatabaseDiscoveryInterval { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>Recovery point objective used for "databases at risk".</summary>
    public TimeSpan DefaultRpo { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan DefaultRto { get; set; } = TimeSpan.FromHours(4);
    public int KeepJobHistoryDays { get; set; } = 365;
    public bool DeleteStagedArtifactsAfterSuccess { get; set; } = true;
    public bool KeepLocalBakAfterArchive { get; set; }
}

public sealed class UiPreferences
{
    public string Language { get; set; } = "en";        // "en" | "ar"
    public string Theme { get; set; } = "System";       // "Light" | "Dark" | "System"
    public bool SidebarCollapsed { get; set; }
    public bool FirstRunCompleted { get; set; }
    public double WindowWidth { get; set; } = 1440;
    public double WindowHeight { get; set; } = 900;
}
