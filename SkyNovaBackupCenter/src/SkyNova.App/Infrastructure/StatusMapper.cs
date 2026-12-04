namespace SkyNova.App.Infrastructure;

public enum Tone { Neutral, Success, Danger, Warning, Info, Accent }

/// <summary>Maps every status-like value to a tone (color), a glyph and localized text: status is never color alone.</summary>
public static class StatusMapper
{
    public static Tone ToneOf(object? status) => status switch
    {
        null => Tone.Neutral,
        Tone t => t,
        bool b => b ? Tone.Success : Tone.Danger,
        JobStatus s => s switch
        {
            JobStatus.Completed => Tone.Success,
            JobStatus.PartialSuccess => Tone.Warning,
            JobStatus.Failed => Tone.Danger,
            JobStatus.Running => Tone.Info,
            JobStatus.WaitingForRetry or JobStatus.WaitingForDevice => Tone.Warning,
            _ => Tone.Neutral,
        },
        ServerStatus s => s switch
        {
            ServerStatus.Online => Tone.Success,
            ServerStatus.Offline => Tone.Danger,
            ServerStatus.Degraded => Tone.Warning,
            _ => Tone.Neutral,
        },
        ProtectionStatus p => p switch
        {
            ProtectionStatus.Protected => Tone.Success,
            ProtectionStatus.AtRisk => Tone.Warning,
            ProtectionStatus.Unprotected or ProtectionStatus.Failing => Tone.Danger,
            _ => Tone.Neutral,
        },
        Severity s => s switch
        {
            Severity.Success => Tone.Success,
            Severity.Warning => Tone.Warning,
            Severity.Error => Tone.Danger,
            _ => Tone.Info,
        },
        TransferStatus s => s switch
        {
            TransferStatus.Completed or TransferStatus.Verified => Tone.Success,
            TransferStatus.InProgress => Tone.Info,
            TransferStatus.Failed => Tone.Danger,
            TransferStatus.WaitingForDevice or TransferStatus.WaitingForRetry => Tone.Warning,
            _ => Tone.Neutral,
        },
        RestoreTestResult r => r switch
        {
            RestoreTestResult.Passed => Tone.Success,
            RestoreTestResult.Failed => Tone.Danger,
            _ => Tone.Neutral,
        },
        BackupType => Tone.Info,
        _ => Tone.Neutral,
    };

    public static string GlyphOf(object? status)
    {
        if (status is JobStatus.Running || status is TransferStatus.InProgress) return IconGlyph.Sync;
        if (status is JobStatus.Queued or TransferStatus.Pending) return IconGlyph.Clock;
        if (status is JobStatus.Cancelled) return IconGlyph.Cancel;
        if (status is ServerStatus.Disabled or ProtectionStatus.Excluded) return IconGlyph.Pause;
        if (status is RestoreTestResult.NotTested) return IconGlyph.Unknown;
        return ToneOf(status) switch
        {
            Tone.Success => IconGlyph.Completed,
            Tone.Danger => IconGlyph.Error,
            Tone.Warning => IconGlyph.Warning,
            Tone.Info => IconGlyph.Info,
            _ => IconGlyph.Unknown,
        };
    }

    public static string TextOf(object? status) => status switch
    {
        null => Format.Dash,
        bool b => Loc.T(b ? "Common.Passed" : "Common.Failed"),
        Enum e => Loc.Enum(e),
        _ => status.ToString() ?? "",
    };

    public static string ForegroundKey(Tone tone) => tone switch
    {
        Tone.Success => "Brush.Success",
        Tone.Danger => "Brush.Danger",
        Tone.Warning => "Brush.Warning",
        Tone.Info => "Brush.Info",
        Tone.Accent => "Brush.Accent",
        _ => "Brush.Neutral",
    };

    public static string BackgroundKey(Tone tone) => tone switch
    {
        Tone.Success => "Brush.SuccessBg",
        Tone.Danger => "Brush.DangerBg",
        Tone.Warning => "Brush.WarningBg",
        Tone.Info => "Brush.InfoBg",
        Tone.Accent => "Brush.AccentSubtle",
        _ => "Brush.NeutralBg",
    };
}
