using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SkyNova.App.Controls;

/// <summary>Attached properties used by the control templates (icon on buttons, placeholders on inputs).</summary>
public static class Assist
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Assist), new PropertyMetadata(null));
    public static string? GetGlyph(DependencyObject d) => (string?)d.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject d, string? v) => d.SetValue(GlyphProperty, v);

    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Assist), new PropertyMetadata(null));
    public static string? GetPlaceholder(DependencyObject d) => (string?)d.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject d, string? v) => d.SetValue(PlaceholderProperty, v);

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(Assist), new PropertyMetadata(new CornerRadius(6)));
    public static CornerRadius GetCornerRadius(DependencyObject d) => (CornerRadius)d.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject d, CornerRadius v) => d.SetValue(CornerRadiusProperty, v);

    /// <summary>Focuses the element when it becomes visible/loaded (pure view concern).</summary>
    public static readonly DependencyProperty FocusOnLoadProperty = DependencyProperty.RegisterAttached(
        "FocusOnLoad", typeof(bool), typeof(Assist), new PropertyMetadata(false, (d, e) =>
        {
            if (d is FrameworkElement fe && e.NewValue is true)
                fe.Loaded += (_, _) => fe.Dispatcher.BeginInvoke(() => { fe.Focus(); Keyboard.Focus(fe); });
        }));
    public static bool GetFocusOnLoad(DependencyObject d) => (bool)d.GetValue(FocusOnLoadProperty);
    public static void SetFocusOnLoad(DependencyObject d, bool v) => d.SetValue(FocusOnLoadProperty, v);

    /// <summary>Keeps a ListBox/ItemsControl scrolled to the last item when items are added (live logs).</summary>
    public static readonly DependencyProperty AutoScrollProperty = DependencyProperty.RegisterAttached(
        "AutoScroll", typeof(bool), typeof(Assist), new PropertyMetadata(false, OnAutoScrollChanged));
    public static bool GetAutoScroll(DependencyObject d) => (bool)d.GetValue(AutoScrollProperty);
    public static void SetAutoScroll(DependencyObject d, bool v) => d.SetValue(AutoScrollProperty, v);

    private static void OnAutoScrollChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox lb || e.NewValue is not true) return;
        ((System.Collections.Specialized.INotifyCollectionChanged)lb.Items).CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && lb.Items.Count > 0)
                lb.ScrollIntoView(lb.Items[^1]);
        };
    }
}

/// <summary>Two-way binding helper for PasswordBox (the password is never displayed back; only pushed to the VM).</summary>
public static class PasswordAssist
{
    public static readonly DependencyProperty BoundPasswordProperty = DependencyProperty.RegisterAttached(
        "BoundPassword", typeof(string), typeof(PasswordAssist),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBoundPasswordChanged));

    private static readonly DependencyProperty IsUpdatingProperty =
        DependencyProperty.RegisterAttached("IsUpdating", typeof(bool), typeof(PasswordAssist));

    public static readonly DependencyProperty IsEmptyProperty = DependencyProperty.RegisterAttached(
        "IsEmpty", typeof(bool), typeof(PasswordAssist), new PropertyMetadata(true));
    public static bool GetIsEmpty(DependencyObject d) => (bool)d.GetValue(IsEmptyProperty);
    public static void SetIsEmpty(DependencyObject d, bool v) => d.SetValue(IsEmptyProperty, v);

    public static string? GetBoundPassword(DependencyObject d) => (string?)d.GetValue(BoundPasswordProperty);
    public static void SetBoundPassword(DependencyObject d, string? v) => d.SetValue(BoundPasswordProperty, v);

    private static void OnBoundPasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box) return;
        box.PasswordChanged -= OnPasswordChanged;
        if (!(bool)box.GetValue(IsUpdatingProperty))
        {
            var v = e.NewValue as string ?? "";
            if (box.Password != v) box.Password = v;
        }
        SetIsEmpty(box, box.Password.Length == 0);
        box.PasswordChanged += OnPasswordChanged;
    }

    private static void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        var box = (PasswordBox)sender;
        box.SetValue(IsUpdatingProperty, true);
        SetBoundPassword(box, box.Password);
        SetIsEmpty(box, box.Password.Length == 0);
        box.SetValue(IsUpdatingProperty, false);
    }
}

/// <summary>Sidebar section header visibility: has a section AND sidebar expanded.</summary>
public sealed class SidebarSectionVisibility : System.Windows.Data.IMultiValueConverter
{
    public static readonly SidebarSectionVisibility Instance = new();
    public object Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => values.Length == 2 && values[0] is true && values[1] is false ? Visibility.Visible : Visibility.Collapsed;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>true when the value is not null.</summary>
public sealed class NotNullConverter : System.Windows.Data.IValueConverter
{
    public static readonly NotNullConverter Instance = new();
    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) => value is not null;
    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Static tone values for XAML ({x:Static c:Tones.Info}).</summary>
public static class Tones
{
    public static readonly object Info = Tone.Info;
    public static readonly object Success = Tone.Success;
    public static readonly object Warning = Tone.Warning;
    public static readonly object Danger = Tone.Danger;
    public static readonly object Neutral = Tone.Neutral;
}
