namespace SkyNova.App.ViewModels.Dialogs;

/// <summary>Base for in-window modal dialogs. Validation-capable for editor dialogs.</summary>
public abstract partial class DialogViewModel : ObservableValidator
{
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DialogService? _owner;

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private bool _isBusy;

    public Task<bool> Completion => _tcs.Task;
    public virtual double DialogWidth => 520;
    /// <summary>Danger dialogs render with a red accent strip.</summary>
    public virtual Tone DialogTone => Tone.Neutral;

    internal void AttachTo(DialogService owner) => _owner = owner;
    public virtual void OnOpened() { }

    protected void Close(bool result)
    {
        _owner?.Remove(this);
        _tcs.TrySetResult(result);
    }

    [RelayCommand]
    public virtual void Cancel()
    {
        if (IsBusy) return;
        Close(false);
    }

    /// <summary>Validates all annotated properties; returns the error messages (empty when valid).</summary>
    protected List<string> ValidateNow()
    {
        ValidateAllProperties();
        return GetErrors().Select(e => e.ErrorMessage ?? "").Where(m => m.Length > 0).Distinct().ToList();
    }
}

public sealed partial class MessageDialogViewModel : DialogViewModel
{
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private Tone _tone = Tone.Info;
    [ObservableProperty] private string _primaryText = "";
    [ObservableProperty] private string? _secondaryText;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConfirmCommand))] private string _typedText = "";
    [ObservableProperty] private List<string> _details = new();

    /// <summary>When set, the user must type exactly this text before confirming (dangerous actions).</summary>
    public string? TypedConfirmation { get; init; }

    public bool RequiresTyping => !string.IsNullOrEmpty(TypedConfirmation);
    public bool HasSecondary => !string.IsNullOrEmpty(SecondaryText);
    public bool HasDetails => Details.Count > 0;
    public override Tone DialogTone => Tone;
    public bool IsDanger => Tone == Tone.Danger;
    public string Glyph => StatusMapper.GlyphOf(Tone);

    private bool CanConfirm() => !RequiresTyping || string.Equals(TypedText, TypedConfirmation, StringComparison.Ordinal);

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm() => Close(true);
}
