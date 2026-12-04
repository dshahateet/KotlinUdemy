using System.Data;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;

namespace SkyNova.App.ViewModels.Pages;

public sealed record ReportKindItem(ReportKind Kind, string Title, string Description, string Glyph);

public sealed partial class ReportsViewModel : PageViewModel
{
    public ReportsViewModel(AppServices services) : base(services) { }

    public override string TitleKey => "Nav.Reports";
    public override string Glyph => IconGlyph.Report;
    protected override bool ReloadOnNavigate => false;

    public List<ReportKindItem> Kinds { get; private set; } = new();
    [ObservableProperty] private ReportKindItem? _selectedKind;
    [ObservableProperty] private List<Option<Guid?>> _serverOptions = new();
    [ObservableProperty] private Guid? _serverId;
    [ObservableProperty] private string? _databaseName;
    [ObservableProperty] private DateTime? _fromDate = DateTime.Today.AddDays(-30);
    [ObservableProperty] private DateTime? _toDate = DateTime.Today;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasReport))] private ReportDataset? _report;
    [ObservableProperty] private DataView? _table;
    [ObservableProperty] private bool _isGenerating;
    [ObservableProperty] private string? _generateError;
    public bool HasReport => Report is not null;
    public ObservableCollection<LabelValuePair> Totals { get; } = new();
    public IReadOnlyList<string> ExportFormats => ReportExportService.Formats;

    protected override async Task LoadAsync()
    {
        Kinds = Enum.GetValues<ReportKind>().Select(k => new ReportKindItem(k, Loc.Enum(k), Loc.T($"Report.Desc.{k}"), IconGlyph.Report)).ToList();
        OnPropertyChanged(nameof(Kinds));
        var keep = SelectedKind?.Kind;
        SelectedKind = Kinds.FirstOrDefault(k => k.Kind == keep) ?? Kinds[0];
        var servers = await Api.GetServersAsync();
        var s = ServerId;
        ServerOptions = Options.Servers(servers);
        ServerId = ServerOptions.Any(o => o.Value == s) ? s : null;
        IsEmpty = false;
    }

    partial void OnSelectedKindChanged(ReportKindItem? value) { Report = null; Table = null; Totals.Clear(); GenerateError = null; }

    [RelayCommand]
    private async Task GenerateAsync()
    {
        if (SelectedKind is null) return;
        GenerateError = null;
        IsGenerating = true;
        try
        {
            var ds = await Api.GetReportAsync(new ReportRequest
            {
                Kind = SelectedKind.Kind,
                FromUtc = FromDate is { } f ? new DateTimeOffset(f.Date) : null,
                ToUtc = ToDate is { } td ? new DateTimeOffset(td.Date.AddDays(1)) : null,
                ServerId = ServerId,
                DatabaseName = string.IsNullOrWhiteSpace(DatabaseName) ? null : DatabaseName.Trim(),
            });
            Report = ds;
            Table = BuildTable(ds).DefaultView;
            Totals.Clear();
            foreach (var t in ds.Totals) Totals.Add(new LabelValuePair(t.Name, Format.Number(t.Value, t.Value % 1 == 0 ? 0 : 2)));
        }
        catch (Exception ex) { GenerateError = ErrorText.From(ErrorText.Unwrap(ex)); }
        finally { IsGenerating = false; }
    }

    private static DataTable BuildTable(ReportDataset ds)
    {
        var table = new DataTable();
        var names = new List<string>();
        foreach (var c in ds.Columns)
        {
            var name = c.Header;
            var i = 2;
            while (names.Contains(name)) name = $"{c.Header} ({i++})";
            names.Add(name);
            table.Columns.Add(name, typeof(string));
        }
        foreach (var r in ds.Rows)
        {
            var row = table.NewRow();
            for (var i = 0; i < names.Count && i < r.Count; i++) row[i] = r[i] ?? "";
            table.Rows.Add(row);
        }
        return table;
    }

    [RelayCommand]
    private async Task ExportAsync(string? format)
    {
        if (Report is null) return;
        format ??= "xlsx";
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("Reports.ExportTitle"),
            FileName = $"SkyNova_{SelectedKind?.Kind}_{DateTime.Now:yyyy-MM-dd_HHmm}.{format}",
            Filter = format switch
            {
                "xlsx" => Loc.T("Reports.FilterXlsx") + "|*.xlsx",
                "pdf" => Loc.T("Reports.FilterPdf") + "|*.pdf",
                _ => Loc.T("Reports.FilterCsv") + "|*.csv",
            },
            AddExtension = true,
            DefaultExt = "." + format,
        };
        if (dlg.ShowDialog() != true) return;
        var exporter = S.Provider.GetRequiredService<ReportExportService>();
        var path = dlg.FileName;
        if (await RunAsync(() => exporter.ExportAsync(Report, format, path, LocalizationService.IsRtl, LocalizationService.CurrentCulture.Name)))
            S.Toasts.Success(Loc.T("Reports.Exported"), path);
    }

    [RelayCommand]
    private void Print()
    {
        if (Report is null) return;
        try
        {
            var pd = new System.Windows.Controls.PrintDialog();
            if (pd.ShowDialog() != true) return;
            var doc = BuildFlowDocument(Report, pd.PrintableAreaWidth);
            pd.PrintDocument(((IDocumentPaginatorSource)doc).DocumentPaginator, Report.Title);
            S.Toasts.Success(Loc.T("Reports.Printed"));
        }
        catch (Exception ex) { _ = S.Dialogs.ErrorAsync(ex); }
    }

    private static FlowDocument BuildFlowDocument(ReportDataset ds, double width)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(48),
            ColumnWidth = width,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 10,
            FlowDirection = LocalizationService.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
        };
        doc.Blocks.Add(new Paragraph(new Run(ds.Title)) { FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        doc.Blocks.Add(new Paragraph(new Run($"{ds.Subtitle}  ·  {Format.DateTimeLong(ds.GeneratedUtc)}")) { Foreground = Brushes.Gray, Margin = new Thickness(0, 0, 0, 12) });
        var table = new Table { CellSpacing = 0, BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(0.5) };
        foreach (var _ in ds.Columns) table.Columns.Add(new TableColumn());
        var group = new TableRowGroup();
        var header = new TableRow { Background = new SolidColorBrush(Color.FromRgb(0xEE, 0xF2, 0xF8)) };
        foreach (var c in ds.Columns) header.Cells.Add(new TableCell(new Paragraph(new Run(c.Header)) { FontWeight = FontWeights.SemiBold }) { Padding = new Thickness(4) });
        group.Rows.Add(header);
        foreach (var r in ds.Rows)
        {
            var row = new TableRow();
            foreach (var v in r) row.Cells.Add(new TableCell(new Paragraph(new Run(v ?? ""))) { Padding = new Thickness(4), BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(0, 0, 0, 0.5) });
            group.Rows.Add(row);
        }
        table.RowGroups.Add(group);
        doc.Blocks.Add(table);
        if (ds.Totals.Count > 0)
        {
            var p = new Paragraph { Margin = new Thickness(0, 12, 0, 0) };
            foreach (var t in ds.Totals) { p.Inlines.Add(new Bold(new Run(t.Name + ": "))); p.Inlines.Add(new Run(Format.Number(t.Value, t.Value % 1 == 0 ? 0 : 2) + "   ")); }
            doc.Blocks.Add(p);
        }
        return doc;
    }
}

public sealed record LabelValuePair(string Label, string Value);
