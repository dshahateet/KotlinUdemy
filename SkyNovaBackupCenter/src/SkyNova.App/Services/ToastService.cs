using System.Windows.Threading;

namespace SkyNova.App.Services;

/// <summary>Bottom-right toast stack with auto-dismiss.</summary>
public sealed class ToastService
{
    private const int MaxVisible = 5;
    public ObservableCollection<ToastViewModel> Toasts { get; } = new();

    public void Show(string title, string? message, Severity severity, TimeSpan? duration = null)
    {
        var toast = new ToastViewModel(this, title, message, severity);
        Toasts.Add(toast);
        while (Toasts.Count > MaxVisible) Toasts.RemoveAt(0);
        var timer = new DispatcherTimer { Interval = duration ?? (severity == Severity.Error ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(5)) };
        timer.Tick += (_, _) => { timer.Stop(); Close(toast); };
        timer.Start();
    }

    public void Success(string title, string? message = null) => Show(title, message, Severity.Success);
    public void Info(string title, string? message = null) => Show(title, message, Severity.Info);
    public void Warning(string title, string? message = null) => Show(title, message, Severity.Warning);
    public void Error(string title, string? message = null) => Show(title, message, Severity.Error);

    public void Error(Exception ex) => Show(ErrorText.Title(ex), ErrorText.From(ex), Severity.Error);

    internal void Close(ToastViewModel toast) => Toasts.Remove(toast);
}

public sealed partial class ToastViewModel(ToastService owner, string title, string? message, Severity severity) : ObservableObject
{
    public string Title { get; } = title;
    public string? Message { get; } = message;
    public Severity Severity { get; } = severity;
    public bool HasMessage => !string.IsNullOrWhiteSpace(Message);

    [RelayCommand]
    private void Close() => owner.Close(this);
}
