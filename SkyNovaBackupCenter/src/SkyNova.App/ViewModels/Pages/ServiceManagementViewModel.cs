using Microsoft.Extensions.DependencyInjection;

namespace SkyNova.App.ViewModels.Pages;

/// <summary>Works without a service connection: manages the Windows service itself.</summary>
public sealed partial class ServiceManagementViewModel : PageViewModel
{
    private readonly WindowsServiceManager _manager;

    public ServiceManagementViewModel(AppServices services) : base(services)
    {
        _manager = services.Provider.GetRequiredService<WindowsServiceManager>();
        Gateway.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ServiceGateway.IsConnected) && IsActive) _ = RefreshAsync();
        };
    }

    public override string TitleKey => "Nav.Service";
    public override string Glyph => IconGlyph.System;
    public override bool RequiresConnection => false;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText), nameof(StateTone), nameof(IsRunning), nameof(IsStopped), nameof(StartTypeText))]
    private WindowsServiceState? _state;
    [ObservableProperty] private ServiceStatusInfo? _status;
    [ObservableProperty] private string? _statusError;

    public bool IsRunning => State?.Status == System.ServiceProcess.ServiceControllerStatus.Running;
    public bool IsStopped => State is { Installed: true } && State.Status == System.ServiceProcess.ServiceControllerStatus.Stopped;
    public string StateText => State is null ? Format.Dash : !State.Installed ? Loc.T("ServiceMgmt.NotInstalled") : Loc.T($"ServiceMgmt.State.{State.Status}");
    public Tone StateTone => State is null || !State.Installed ? Tone.Danger : IsRunning ? Tone.Success : IsStopped ? Tone.Danger : Tone.Warning;
    public string StartTypeText => State?.StartType is { } st ? Loc.T($"ServiceMgmt.StartType.{st}") : Format.Dash;
    public string ServiceName => WindowsServiceManager.ServiceName;
    public string PipeName => SkyNova.Ipc.Transport.IpcConstants.PipeName;

    protected override async Task LoadAsync()
    {
        State = await Task.Run(_manager.Query);
        StatusError = null;
        if (Gateway.IsConnected)
        {
            try { Status = await Api.GetServiceStatusAsync(); }
            catch (Exception ex) { Status = null; StatusError = ErrorText.From(ErrorText.Unwrap(ex)); }
        }
        else
        {
            Status = null;
            StatusError = Gateway.LastConnectionError ?? Loc.T("Service.NotConnectedTitle");
        }
        IsEmpty = false;
    }

    private async Task ControlAsync(string action, string successKey)
    {
        if (action != "start" && !await ConfirmAsync($"ServiceMgmt.Confirm.{action}", Loc.T($"ServiceMgmt.ConfirmBody.{action}"), danger: true, confirmKey: $"ServiceMgmt.{action}"))
            return;
        IsBusy = true;
        try
        {
            var ok = await _manager.TryControlAsync(action);
            if (!ok)
            {
                if (!await S.Dialogs.ConfirmAsync(Loc.T("ServiceMgmt.ElevateTitle"), Loc.T("ServiceMgmt.ElevateBody"), Loc.T("ServiceMgmt.Elevate"))) return;
                await _manager.RunElevatedAsync(action);
            }
            S.Toasts.Success(Loc.T(successKey));
            if (action != "stop") _ = Gateway.ConnectAsync();
        }
        catch (OperationCanceledException ex) { S.Toasts.Warning(Loc.T("ServiceMgmt.Cancelled"), ex.Message); }
        catch (Exception ex) { await S.Dialogs.ErrorAsync(ex, Loc.T("ServiceMgmt.Failed")); }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    [RelayCommand] private Task StartAsync() => ControlAsync("start", "ServiceMgmt.Started");
    [RelayCommand] private Task StopAsync() => ControlAsync("stop", "ServiceMgmt.Stopped");
    [RelayCommand] private Task RestartAsync() => ControlAsync("restart", "ServiceMgmt.Restarted");

    [RelayCommand]
    private async Task ReconnectAsync()
    {
        if (await Gateway.ConnectAsync()) S.Toasts.Success(Loc.T("Service.ConnectedToast"));
        else S.Toasts.Warning(Loc.T("Service.NotConnectedTitle"), Gateway.LastConnectionError);
        await RefreshAsync();
    }

    [RelayCommand]
    private void OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true }); }
        catch (Exception ex) { _ = S.Dialogs.ErrorAsync(ex); }
    }

    [RelayCommand]
    private void OpenServicesConsole()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "services.msc", UseShellExecute = true }); }
        catch (Exception ex) { _ = S.Dialogs.ErrorAsync(ex); }
    }
}
