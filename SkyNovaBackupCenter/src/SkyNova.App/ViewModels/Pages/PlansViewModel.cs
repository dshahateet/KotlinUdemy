using Microsoft.Extensions.DependencyInjection;
using SkyNova.App.ViewModels.Dialogs;
using SkyNova.App.ViewModels.Wizards;

namespace SkyNova.App.ViewModels.Pages;

public sealed class PlanItem(BackupPlan plan, IReadOnlyDictionary<Guid, string> serverNames, IReadOnlyDictionary<Guid, string> destinationNames, DateTimeOffset? nextRun)
{
    public BackupPlan Plan { get; } = plan;
    public Guid Id => Plan.Id;
    public string Name => Plan.Name;
    public string? Description => Plan.Description;
    public bool Enabled => Plan.Enabled;
    public bool Paused => Plan.Paused;
    public object StateTone => !Plan.Enabled ? Tone.Neutral : Plan.Paused ? Tone.Warning : Tone.Success;
    public string StateText => Loc.T(!Plan.Enabled ? "Plans.StateDisabled" : Plan.Paused ? "Plans.StatePaused" : "Plans.StateActive");
    public string Servers => Plan.Targets.Count == 0 ? Format.Dash
        : string.Join(", ", Plan.Targets.Select(t => serverNames.TryGetValue(t.ServerId, out var n) ? n : Loc.T("Common.UnknownServer")));
    public string Databases => string.Join(" · ", Plan.Targets.Select(t => t.AllUserDatabases
        ? Loc.T(t.IncludeSystemDatabases ? "Plans.AllDatabasesSystem" : "Plans.AllUserDatabases")
        : Loc.F("Plans.NDatabases", t.IncludedDatabases.Count)));
    public string Schedules => Plan.Schedules.Count == 0 ? Loc.T("Plans.NoSchedule") : string.Join("\n", Plan.Schedules.Select(ScheduleText.Describe));
    public string FirstSchedule => Plan.Schedules.Count == 0 ? Loc.T("Plans.NoSchedule") : ScheduleText.Describe(Plan.Schedules[0])
        + (Plan.Schedules.Count > 1 ? " " + Loc.F("Plans.MoreRules", Plan.Schedules.Count - 1) : "");
    public string Destinations => Plan.Destinations.Count == 0 ? Format.Dash
        : string.Join(", ", Plan.Destinations.Select(d => destinationNames.TryGetValue(d.DestinationId, out var n) ? n : Loc.T("Common.Unknown")));
    public string Compression => $"{Loc.Enum(Plan.Compression.Format)} · {Loc.Enum(Plan.Compression.Level)}";
    public bool Encrypted => Plan.Encryption.EncryptArchive;
    public string Retention => !Plan.Retention.Enabled ? Loc.T("Retention.KeepAll")
        : Plan.Retention.ApprovedUtc is null ? Loc.T("Retention.AwaitingApproval") : Loc.T("Retention.Active");
    public bool RetentionNeedsApproval => Plan.Retention.Enabled && Plan.Retention.ApprovedUtc is null;
    public DateTimeOffset? NextRun { get; } = nextRun;
    public DateTimeOffset? SkipUntil => Plan.SkipNextRunUntilUtc;
    public int Priority => Plan.Priority;
    public DateTimeOffset Modified => Plan.ModifiedUtc;
}

public sealed partial class PlansViewModel : PageViewModel
{
    private List<PlanItem> _all = new();

    public PlansViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Plans";
    public override string Glyph => IconGlyph.Plan;
    public override bool SupportsSearch => true;
    public override IRelayCommand? NewItemCommand => NewPlanCommand;

    public ObservableCollection<PlanItem> Items { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection))] private PlanItem? _selected;
    public bool HasSelection => Selected is not null;
    public ObservableCollection<ScheduleOccurrence> Upcoming { get; } = new();
    [ObservableProperty] private bool _isLoadingUpcoming;

    partial void OnSelectedChanged(PlanItem? value) => _ = LoadUpcomingAsync(value);

    protected override async Task LoadAsync()
    {
        var plansT = Api.GetPlansAsync();
        var serversT = Api.GetServersAsync();
        var destT = Api.GetDestinationsAsync();
        var calT = Api.GetCalendarAsync(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(35), null);
        await Task.WhenAll(plansT, serversT, destT, calT);
        var servers = serversT.Result.ToDictionary(s => s.Server.Id, s => Options.ServerName(s.Server));
        var dests = destT.Result.ToDictionary(d => d.Id, d => d.Name);
        var next = calT.Result.GroupBy(o => o.PlanId).ToDictionary(g => g.Key, g => (DateTimeOffset?)g.Min(o => o.WhenUtc));
        var selectedId = Selected?.Id;
        _all = plansT.Result.Select(p => new PlanItem(p, servers, dests, next.GetValueOrDefault(p.Id)))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        ApplyFilter();
        Selected = Items.FirstOrDefault(i => i.Id == selectedId) ?? Items.FirstOrDefault();
    }

    protected override void ApplyFilter()
    {
        var q = SearchText.Trim();
        Items.Clear();
        foreach (var p in _all.Where(p => q.Length == 0 || p.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                          || p.Servers.Contains(q, StringComparison.CurrentCultureIgnoreCase)
                                          || (p.Description ?? "").Contains(q, StringComparison.CurrentCultureIgnoreCase)))
            Items.Add(p);
        IsEmpty = _all.Count == 0;
    }

    private async Task LoadUpcomingAsync(PlanItem? plan)
    {
        Upcoming.Clear();
        if (plan is null || !Gateway.IsConnected) return;
        IsLoadingUpcoming = true;
        try
        {
            var list = await Api.PreviewScheduleAsync(plan.Plan, 10);
            if (Selected != plan) return;
            foreach (var o in list) Upcoming.Add(o);
        }
        catch (Exception ex) { UiLog.Warn($"Schedule preview failed: {ex.Message}"); }
        finally { IsLoadingUpcoming = false; }
    }

    private async Task OpenWizardAsync(BackupPlan? plan, bool clone)
    {
        var wizard = S.Provider.GetRequiredService<PlanWizardViewModel>();
        var init = wizard.InitializeAsync(plan, clone);
        var show = S.Dialogs.ShowAsync(wizard);
        await init;
        if (await show) await RefreshAsync();
    }

    [RelayCommand]
    private Task NewPlanAsync() => OpenWizardAsync(null, false);

    [RelayCommand]
    private async Task EditAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is not null) await OpenWizardAsync(item.Plan, false);
    }

    [RelayCommand]
    private async Task CloneAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        var dlg = new TextInputDialogViewModel(Loc.T("Plans.CloneTitle"), Loc.T("Plans.Name"), Loc.F("Plans.CopyOf", item.Name), null);
        if (!await S.Dialogs.ShowAsync(dlg) || string.IsNullOrWhiteSpace(dlg.Text)) return;
        if (await RunAsync(() => Api.ClonePlanAsync(item.Id, dlg.Text.Trim()), "Plans.Cloned")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (!await ConfirmAsync("Plans.DeleteTitle", Loc.F("Plans.DeleteBody", item.Name), danger: true, typed: item.Name, confirmKey: "Common.Delete")) return;
        if (await RunAsync(() => Api.DeletePlanAsync(item.Id), "Plans.Deleted")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task RunNowAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (!await ConfirmAsync("Plans.RunNowTitle", Loc.F("Plans.RunNowBody", item.Name), confirmKey: "Plans.RunNow")) return;
        List<Guid>? jobs = null;
        if (await RunAsync(async () => jobs = await Api.RunPlanNowAsync(item.Id, null)))
            S.Toasts.Success(Loc.T("Plans.RunStarted"), Loc.F("Plans.JobsQueued", jobs?.Count ?? 0));
    }

    [RelayCommand]
    private async Task TogglePauseAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (await RunAsync(() => Api.SetPlanStateAsync(item.Id, item.Enabled, !item.Paused), item.Paused ? "Plans.Resumed" : "Plans.PausedToast"))
            await RefreshAsync();
    }

    [RelayCommand]
    private async Task ToggleEnabledAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (item.Enabled && !await ConfirmAsync("Plans.DisableTitle", Loc.F("Plans.DisableBody", item.Name), confirmKey: "Common.Disable")) return;
        if (await RunAsync(() => Api.SetPlanStateAsync(item.Id, !item.Enabled, item.Paused), item.Enabled ? "Plans.Disabled" : "Plans.Enabled"))
            await RefreshAsync();
    }

    [RelayCommand]
    private async Task SkipNextAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        if (!await ConfirmAsync("Plans.SkipTitle", Loc.F("Plans.SkipBody", item.Name), confirmKey: "Plans.SkipNext")) return;
        if (await RunAsync(() => Api.SkipNextRunAsync(item.Id), "Plans.Skipped")) await RefreshAsync();
    }

    [RelayCommand]
    private async Task TestAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        List<PlanCheck>? checks = null;
        await RunAsync(async () => checks = await Api.TestPlanAsync(item.Plan));
        if (checks is not null) await S.Dialogs.ShowAsync(ChecksDialogViewModel.FromChecks(Loc.F("Plans.TestTitle", item.Name), checks));
    }

    [RelayCommand]
    private async Task ApproveRetentionAsync(PlanItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        List<RetentionPreviewRow>? rows = null;
        if (!await RunAsync(async () => rows = await Api.PreviewRetentionAsync(item.Plan)) || rows is null) return;
        var del = rows.Where(r => !r.Keep).ToList();
        var details = del.Take(15).Select(r => $"{r.DatabaseName} · {r.FileName} · {Format.DateTime(r.EndUtc)} · {Format.Bytes(r.SizeBytes)}").ToList();
        if (del.Count > 15) details.Add(Loc.F("Retention.AndMore", del.Count - 15));
        var ok = await S.Dialogs.ConfirmAsync(Loc.T("Retention.ApproveTitle"),
            Loc.F("Retention.ApproveBody", item.Name, del.Count, Format.Bytes(del.Sum(r => r.SizeBytes))),
            Loc.T("Retention.Approve"), danger: del.Count > 0, typedConfirmation: del.Count > 0 ? item.Name : null, details: details);
        if (!ok) return;
        if (await RunAsync(() => Api.ApproveRetentionAsync(item.Id), "Retention.Approved")) await RefreshAsync();
    }

    [RelayCommand]
    private void OpenCalendar(PlanItem? item)
    {
        item ??= Selected;
        var page = S.Navigation.NavigateTo<CalendarViewModel>();
        if (item is not null) page.FocusPlan(item.Id);
    }
}
