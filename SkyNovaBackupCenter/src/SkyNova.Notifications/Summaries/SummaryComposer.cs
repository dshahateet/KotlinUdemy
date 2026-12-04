using System.Globalization;
using System.Text;
using SkyNova.Core.Abstractions;
using SkyNova.Core.Model;

namespace SkyNova.Notifications.Summaries;

public enum SummaryPeriod { Daily, Weekly }

/// <summary>A failed run to list in a summary. <see cref="Reason"/> is the real error reported by the engine.</summary>
public sealed record SummaryFailure(string? ServerName, string? DatabaseName, string Reason, DateTimeOffset? WhenUtc = null);

public sealed record SummaryInput
{
    public required DateTimeOffset PeriodStartUtc { get; init; }
    public required DateTimeOffset PeriodEndUtc { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public int Partial { get; init; }
    /// <summary>Bytes saved by compression during the period.</summary>
    public long SavedBytes { get; init; }
    public IReadOnlyList<string> DatabasesAtRisk { get; init; } = [];
    public IReadOnlyList<SummaryFailure> Failures { get; init; } = [];
    /// <summary>Optional machine / installation label shown in the title.</summary>
    public string? ScopeName { get; init; }
}

/// <summary>Builds daily/weekly summary messages. Pure: same input, same output.</summary>
public static class SummaryComposer
{
    public const int MaxListedItems = 20;

    public static NotificationMessage ComposeDaily(SummaryInput input) => Compose(SummaryPeriod.Daily, input);
    public static NotificationMessage ComposeWeekly(SummaryInput input) => Compose(SummaryPeriod.Weekly, input);

    public static NotificationMessage Compose(SummaryPeriod period, SummaryInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var total = input.Succeeded + input.Failed + input.Partial;
        var severity = input.Failed > 0 ? Severity.Error
            : input.Partial > 0 || input.DatabasesAtRisk.Count > 0 ? Severity.Warning
            : total == 0 ? Severity.Info
            : Severity.Success;

        var inv = CultureInfo.InvariantCulture;
        var periodText = period == SummaryPeriod.Daily
            ? input.PeriodStartUtc.ToUniversalTime().ToString("yyyy-MM-dd", inv)
            : $"{input.PeriodStartUtc.ToUniversalTime().ToString("yyyy-MM-dd", inv)} to {input.PeriodEndUtc.ToUniversalTime().ToString("yyyy-MM-dd", inv)}";
        var kind = period == SummaryPeriod.Daily ? "Daily" : "Weekly";
        var title = $"{kind} backup summary {periodText}";
        if (!string.IsNullOrWhiteSpace(input.ScopeName)) title += $" ({input.ScopeName})";

        var successRate = total == 0 ? (double?)null : (double)input.Succeeded / total;
        var sb = new StringBuilder();
        sb.AppendLine($"Period: {NotificationText.FormatUtc(input.PeriodStartUtc)} - {NotificationText.FormatUtc(input.PeriodEndUtc)}");
        sb.AppendLine($"Backups run: {total}");
        sb.AppendLine($"  Succeeded: {input.Succeeded}");
        sb.AppendLine($"  Failed: {input.Failed}");
        sb.AppendLine($"  Partial success: {input.Partial}");
        sb.AppendLine($"Success rate: {(successRate is null ? "n/a" : successRate.Value.ToString("0.0%", inv))}");
        sb.AppendLine($"Space saved by compression: {NotificationText.FormatBytes(input.SavedBytes)}");

        sb.AppendLine();
        if (input.DatabasesAtRisk.Count == 0)
            sb.AppendLine("Databases at risk: none");
        else
        {
            sb.AppendLine($"Databases at risk ({input.DatabasesAtRisk.Count}):");
            foreach (var db in input.DatabasesAtRisk.Take(MaxListedItems)) sb.AppendLine($"  - {db}");
            if (input.DatabasesAtRisk.Count > MaxListedItems) sb.AppendLine($"  ... and {input.DatabasesAtRisk.Count - MaxListedItems} more");
        }

        if (input.Failures.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Failures ({input.Failures.Count}):");
            foreach (var f in input.Failures.OrderByDescending(f => f.WhenUtc ?? DateTimeOffset.MinValue).Take(MaxListedItems))
            {
                var target = string.Join(" / ", new[] { f.ServerName, f.DatabaseName }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (target.Length == 0) target = "(unknown target)";
                var when = f.WhenUtc is { } w ? w.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", inv) + " " : "";
                sb.AppendLine($"  - {when}{target}: {f.Reason}");
            }
            if (input.Failures.Count > MaxListedItems) sb.AppendLine($"  ... and {input.Failures.Count - MaxListedItems} more");
        }

        return new NotificationMessage(
            period == SummaryPeriod.Daily ? NotificationEvent.DailySummary : NotificationEvent.WeeklySummary,
            severity, title, sb.ToString().TrimEnd(), WhenUtc: input.PeriodEndUtc);
    }
}
