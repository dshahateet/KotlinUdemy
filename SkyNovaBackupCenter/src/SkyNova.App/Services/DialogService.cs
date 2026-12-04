using SkyNova.App.ViewModels.Dialogs;

namespace SkyNova.App.Services;

/// <summary>
/// In-window modal dialogs (ContentDialog-like overlay). Dialogs are view-models rendered through DataTemplates;
/// several can be stacked (e.g. a confirmation on top of an editor).
/// </summary>
public sealed partial class DialogService : ObservableObject
{
    public ObservableCollection<DialogViewModel> Dialogs { get; } = new();

    public bool HasDialog => Dialogs.Count > 0;
    public DialogViewModel? Top => Dialogs.Count == 0 ? null : Dialogs[^1];

    public Task<bool> ShowAsync(DialogViewModel dialog)
    {
        dialog.AttachTo(this);
        Dialogs.Add(dialog);
        OnPropertyChanged(nameof(HasDialog));
        OnPropertyChanged(nameof(Top));
        dialog.OnOpened();
        return dialog.Completion;
    }

    internal void Remove(DialogViewModel dialog)
    {
        Dialogs.Remove(dialog);
        OnPropertyChanged(nameof(HasDialog));
        OnPropertyChanged(nameof(Top));
    }

    public Task<bool> ConfirmAsync(string title, string message, string? confirmText = null, bool danger = false,
        string? typedConfirmation = null, IEnumerable<string>? details = null)
        => ShowAsync(new MessageDialogViewModel
        {
            Title = title,
            Message = message,
            Tone = danger ? Tone.Danger : Tone.Info,
            PrimaryText = confirmText ?? Loc.T("Common.Confirm"),
            SecondaryText = Loc.T("Common.Cancel"),
            TypedConfirmation = typedConfirmation,
            Details = details?.ToList() ?? new List<string>(),
        });

    public Task AlertAsync(string title, string message, Tone tone = Tone.Info, IEnumerable<string>? details = null)
        => ShowAsync(new MessageDialogViewModel
        {
            Title = title,
            Message = message,
            Tone = tone,
            PrimaryText = Loc.T("Common.Ok"),
            SecondaryText = null,
            Details = details?.ToList() ?? new List<string>(),
        });

    public Task ErrorAsync(Exception ex, string? context = null)
    {
        ex = ErrorText.Unwrap(ex);
        UiLog.Error(context ?? "Operation failed", ex);
        var message = ErrorText.From(ex);
        if (!string.IsNullOrWhiteSpace(context)) message = context + Environment.NewLine + Environment.NewLine + message;
        return AlertAsync(ErrorText.Title(ex), message, Tone.Danger);
    }
}
