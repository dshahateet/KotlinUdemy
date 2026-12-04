using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using SkyNova.App.ViewModels;
using SkyNova.App.ViewModels.Pages;
using SkyNova.App.ViewModels.Wizards;

namespace SkyNova.App;

public partial class App : Application
{
    private SingleInstance? _singleInstance;
    private ServiceProvider? _services;

    public static IServiceProvider Services => ((App)Current)._services!;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstance = new SingleInstance();
        if (!_singleInstance.IsFirstInstance)
        {
            _singleInstance.SignalFirstInstance();
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => UiLog.Error("Unhandled exception (AppDomain)", args.ExceptionObject as Exception);

        base.OnStartup(e);
        UiLog.Info("SkyNova Backup Center UI starting.");
        UiWatchdog.Start(Dispatcher);

        var preferences = new PreferencesService();
        var prefs = preferences.Load();

        _services = ConfigureServices(preferences);
        _services.GetRequiredService<ThemeService>().Apply(prefs.Theme);
        _services.GetRequiredService<LocalizationService>().Apply(prefs.Language);

        var shell = _services.GetRequiredService<ShellViewModel>();
        var window = new MainWindow(shell, preferences);
        MainWindow = window;
        window.Show();

        _singleInstance.ListenForActivation(() => Dispatcher.BeginInvoke(window.BringToFront));

        _services.GetRequiredService<ServiceGateway>().Start();
        shell.Start(showFirstRun: !prefs.FirstRunCompleted);
    }

    private static ServiceProvider ConfigureServices(PreferencesService preferences)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton(preferences);
        sc.AddSingleton<ServiceGateway>();
        sc.AddSingleton<NavigationService>();
        sc.AddSingleton<DialogService>();
        sc.AddSingleton<ToastService>();
        sc.AddSingleton<LocalizationService>();
        sc.AddSingleton<ThemeService>();
        sc.AddSingleton<AppServices>();
        sc.AddSingleton<OAuthService>();
        sc.AddSingleton<ReportExportService>();
        sc.AddSingleton<WindowsServiceManager>();
        sc.AddSingleton<ShellViewModel>();

        foreach (var nav in ShellViewModel.NavDefinitions)
            sc.AddSingleton(nav.PageType);
        sc.AddTransient<PlanWizardViewModel>();
        sc.AddTransient<FirstRunWizardViewModel>();
        return sc.BuildServiceProvider();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        UiLog.Error("Unhandled UI exception", e.Exception);
        e.Handled = true;
        try
        {
            var dialogs = _services?.GetService<DialogService>();
            if (dialogs is not null && MainWindow?.IsLoaded == true)
                _ = dialogs.AlertAsync(Loc.T("Error.UnexpectedTitle"), Loc.F("Error.UnexpectedBody", ErrorText.From(e.Exception), UiLog.Folder), Tone.Danger);
            else
                MessageBox.Show(e.Exception.Message, "SkyNova Backup Center", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // never throw from the last-chance handler
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        UiLog.Error("Unobserved task exception", e.Exception);
        e.SetObserved();
        Dispatcher.BeginInvoke(() =>
        {
            var toasts = _services?.GetService<ToastService>();
            toasts?.Error(Loc.T("Error.BackgroundTitle"), ErrorText.From(e.Exception));
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_services is not null)
            {
                _services.GetService<ThemeService>()?.Dispose();
                _services.GetService<ServiceGateway>()?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            UiLog.Warn("Shutdown cleanup failed: " + ex.Message);
        }
        _singleInstance?.Dispose();
        UiLog.Info("SkyNova Backup Center UI exited.");
        base.OnExit(e);
    }
}
