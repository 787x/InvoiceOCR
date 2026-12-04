using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Invoice.Core;

namespace Invoice.App;

internal sealed class ReviewDialog : FormDialog
{
    private readonly Image document = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ScrollViewer preview = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly TextBlock previewStatus = new() { Text = "正在载入原件…", TextWrapping = TextWrapping.Wrap };
    private readonly CancellationTokenSource loading = new();
    private double zoom = 1;
    private bool singlePageLoaded;
    public Fields? Reviewed { get; private set; }
    public string Note { get; private set; } = "";
    public bool ConfirmedWholeDocument { get; private set; }
    public bool Skipped { get; private set; }
    public string? CategoryChoice { get; private set; }

    private record ReviewField(string Key, string Label, Func<Fields, string?> Format, bool Required = false);
    private record Choice(string? Value, string? Raw);
    private static readonly ReviewField[] FieldsToReview =
    [
        new("InvoiceNumber", "发票号码", f => f.InvoiceNumber, true),
        new("InvoiceDate", "开票日期", f => f.InvoiceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), true),
        new("TotalAmount", "价税合计小写", f => Money(f.TotalAmount), true),
        new("BuyerTaxId", "实际购买方税号", f => f.BuyerTaxId, true),
        new("Type", "发票类型", f => f.Type),
        new("Code", "发票代码（传统发票必填）", f => f.Code),
        new("BuyerName", "购买方名称", f => f.BuyerName),
        new("SellerTaxId", "销售方税号", f => f.SellerTaxId),
        new("NetAmount", "不含税金额", f => Money(f.NetAmount)),
        new("TaxAmount", "税额", f => Money(f.TaxAmount)),
        new("UpperTotal", "价税合计大写", f => f.UpperTotal)
    ];

    public ReviewDialog(InvoiceRow row, IPdfPageRenderer pdf, int position = 0, int count = 0,
        ClassificationSettings? categories = null) : base("人工复核", 1210, 800)
    {
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(720, Width);
        MinHeight = Math.Min(500, Height);
        var root = new DockPanel { Margin = new Thickness(14) };
        var top = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        top.Children.Add(new TextBlock
        {
            Text = count > 0 ? $"待复核 {position} / {count} · {row.Name}" : row.Name,
            FontSize = 22, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        });
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.Children.Add(OriginalPane(row, pdf));
        var grip = new GridSplitter
        {
            Width = 8, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent,
            ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };
        Grid.SetColumn(grip, 1);
        layout.Children.Add(grip);
        var right = (ScrollViewer)Content;
        Content = null;
        right.Padding = new Thickness(8, 0, 5, 0);
        Grid.SetColumn(right, 2);
        layout.Children.Add(right);
        root.Children.Add(layout);
        Content = root;

        var originalFields = row.Fields;
        var local = row.Automatic?.Local;
        var left = local?.Xiaomi;
        var other = local?.Paddle;
        bool hasCandidates = left is not null || other is not null;
        var choices = FieldsToReview.Select(field =>
        {
            var a = Candidate(left, field);
            var b = Candidate(other, field);
            bool differs = a.Value != b.Value || a.Value is null && a.Raw != b.Raw;
            bool missing = field.Required && string.IsNullOrWhiteSpace(field.Format(originalFields));
            bool attention = missing || hasCandidates && (differs || field.Required && (a.Value is null || b.Value is null));
            bool conflictingValues = a.Value is not null && b.Value is not null && a.Value != b.Value;
            return (Field: field, A: a, B: b, Attention: attention, ConflictingValues: conflictingValues);
        }).OrderByDescending(item => item.Attention).ToArray();
        var edits = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        var optional = new StackPanel();
        string[] issues = row.Automatic?.Reasons ?? [];
        string reason = row.Validation == ValidationState.Conflict || row.Review is not null ? row.Message : string.Join(" ", issues);
        if (!string.IsNullOrWhiteSpace(reason))
            Form.Children.Add(new Expander
            {
                Header = row.Validation == ValidationState.Conflict ? "查重冲突" : "需要复核的原因",
                IsExpanded = true,
                Content = new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 6) }
            });

        if (hasCandidates)
        {
            Form.Children.Add(new TextBlock
            {
                Text = "点击模型结果填入复核值，也可以直接修改输入框。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6)
            });
            var adopt = new WrapPanel();
            Form.Children.Add(adopt);
            AddModelAdoption("采用 Xiaomi-OCR-0", left, adopt);
            AddModelAdoption("采用 PP-OCRv6", other, adopt);
        }

        foreach (var item in choices)
        {
            var card = new StackPanel();
            card.Children.Add(new TextBlock
            {
                Text = item.Field.Label + (item.ConflictingValues ? " · 两个模型不一致" : item.Attention ? " · 待确认" : ""),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });
            var editor = new TextBox
            {
                Text = item.ConflictingValues && row.Review is null ? "" : item.Field.Format(originalFields) ?? "",
                ToolTip = "可直接输入或修改复核值"
            };
            AutomationName(editor, item.Field.Label);
            edits.Add(item.Field.Key, editor);
            if (hasCandidates)
            {
                var candidates = new Grid();
                candidates.ColumnDefinitions.Add(new ColumnDefinition());
                candidates.ColumnDefinitions.Add(new ColumnDefinition());
                AddCandidate(candidates, 0, "Xiaomi-OCR-0", item.A, editor, item.Field.Label);
                AddCandidate(candidates, 1, "PP-OCRv6", item.B, editor, item.Field.Label);
                card.Children.Add(candidates);
            }
            card.Children.Add(editor);
            (item.Field.Required || item.Attention ? Form : optional).Children.Add(new Border
            {
                Child = card, CornerRadius = new CornerRadius(6), Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 0, 8),
                Background = item.Attention ? new SolidColorBrush(Color.FromRgb(255, 244, 229)) : Brushes.AliceBlue,
                BorderBrush = item.Attention ? new SolidColorBrush(Color.FromRgb(180, 103, 33)) : Brushes.LightSteelBlue,
                BorderThickness = new Thickness(1)
            });
        }
        if (optional.Children.Count > 0)
            Form.Children.Add(new Expander { Header = "其他发票字段", Content = optional });
        var category = new ComboBox
        {
            ItemsSource = (categories ?? ClassificationSettings.Legacy).Choices.ToArray(),
            SelectedItem = row.Category, Margin = new Thickness(0, 0, 0, 8)
        };
        AutomationName(category, "消费分类");
        Form.Children.Add(new TextBlock { Text = "消费分类 · " + row.CategoryDetail, TextWrapping = TextWrapping.Wrap });
        Form.Children.Add(category);
        var confirmCategory = Toggle("将所选分类保存为人工分类", false);
        category.SelectionChanged += (_, _) => confirmCategory.IsChecked = true;
        var note = Field("复核说明", "");
        var save = new Button
        {
            Content = row.HasUnresolvedMultipleRisk ? "按单张发票保存并重新校验" : "保存并重新校验",
            IsDefault = true, Style = (Style)FindResource("Primary")
        };
        save.Click += (_, _) =>
        {
            if (!singlePageLoaded)
            {
                Error("请等待原件加载，并核对发票对应的来源页。");
                return;
            }
            string Input(string key) => edits[key].Text;
            var number = Normalize.Number(Input("InvoiceNumber"));
            var date = Normalize.Date(Input("InvoiceDate"));
            var amount = Normalize.Amount(Input("TotalAmount"));
            var buyer = Normalize.TaxId(Input("BuyerTaxId"));
            var code = Normalize.Compact(Input("Code"));
            var seller = Normalize.TaxId(Input("SellerTaxId"));
            var net = Normalize.Amount(Input("NetAmount"));
            var tax = Normalize.Amount(Input("TaxAmount"));
            if (number is null || date is null || amount is null || !string.IsNullOrWhiteSpace(Input("BuyerTaxId")) && buyer is null ||
                (code.Length != 0 || number.Length == 8) && (code.Length is not (10 or 12) || !code.All(char.IsAsciiDigit)))
                Error("请检查发票号码、日期、金额、税号及发票代码。");
            else if (!string.IsNullOrWhiteSpace(Input("NetAmount")) && net is null ||
                !string.IsNullOrWhiteSpace(Input("TaxAmount")) && tax is null ||
                !string.IsNullOrWhiteSpace(Input("SellerTaxId")) && seller is null)
                Error("请检查不含税金额、税额和销售方税号。无法确认时可留空。");
            else
            {
                Reviewed = originalFields with
                {
                    InvoiceNumber = number, InvoiceDate = date, TotalAmount = amount, BuyerTaxId = buyer, BuyerTaxIdAbsent = buyer is null,
                    Type = BlankToNull(Input("Type")), Code = BlankToNull(code), BuyerName = BlankToNull(Input("BuyerName")),
                    SellerTaxId = seller, NetAmount = net, TaxAmount = tax,
                    UpperTotal = BlankToNull(Normalize.Compact(Input("UpperTotal")))
                };
                Note = note.Text.Trim();
                if (category.SelectedItem is string selected && (confirmCategory.IsChecked == true || selected != row.Category))
                    CategoryChoice = selected;
                ConfirmedWholeDocument = true;
                DialogResult = true;
            }
        };
        actions.Children.Add(save);
        if (position < count)
        {
            var skip = new Button { Content = "跳过这张" };
            skip.Click += (_, _) => { Skipped = true; DialogResult = false; };
            actions.Children.Add(skip);
        }
        var later = new Button { Content = "稍后复核", IsCancel = true };
        later.Click += (_, _) => DialogResult = false;
        actions.Children.Add(later);

        void AddModelAdoption(string label, OcrReading? reading, Panel panel)
        {
            if (reading is null || reading.Failed) return;
            var use = new Button { Content = label };
            use.Click += (_, _) =>
            {
                foreach (var field in FieldsToReview)
                    if (field.Format(reading.Fields) is { Length: > 0 } value) edits[field.Key].Text = value;
            };
            panel.Children.Add(use);
        }
    }

    private DockPanel OriginalPane(InvoiceRow row, IPdfPageRenderer pdf)
    {
        var pane = new DockPanel { Background = Brushes.WhiteSmoke };
        var controls = new WrapPanel { Margin = new Thickness(6, 4, 0, 0) };
        DockPanel.SetDock(controls, Dock.Top);
        pane.Children.Add(controls);
        AddZoom("适合窗口", 1);
        AddZoom("放大 150%", 1.5);
        AddZoom("放大 240%", 2.4);
        DockPanel.SetDock(previewStatus, Dock.Top);
        pane.Children.Add(previewStatus);
        AutomationName(document, "发票原件");
        preview.Content = document;
        preview.SizeChanged += (_, _) => ResizeDocument();
        pane.Children.Add(preview);
        Loaded += async (_, _) =>
        {
            var token = loading.Token;
            try
            {
                int page = row.Locations is { Length: > 0 } locations ? locations.Min(location => location.Page) - 1 : 0;
                var source = await Task.Run(() => new PreviewReader(pdf).Read(row.CurrentPath, page, token,
                    maxEdge: 2400, reviewRotation: row.Automatic?.OcrRotation ?? row.Automatic?.Local?.Image?.ExtraRotation ?? 0), token);
                if (token.IsCancellationRequested) return;
                document.Source = source.Image;
                singlePageLoaded = source.Count == 1 || row.Locations is { Length: > 0 } &&
                    (!row.CloudPageProblem || row.Locations.Select(location => location.Page).Distinct().Count() == 1);
                previewStatus.Text = source.Count > 1 ? $"当前来源页 {page + 1} / {source.Count}。完整原件可在结果详情中查看。" : "";
                ResizeDocument();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) previewStatus.Text = $"无法预览原件：{ex.Message}"; }
        };
        Closed += (_, _) => { loading.Cancel(); loading.Dispose(); };
        return pane;

        void AddZoom(string text, double scale)
        {
            var button = new Button { Content = text };
            button.Click += (_, _) => { zoom = scale; ResizeDocument(); };
            controls.Children.Add(button);
        }
    }

    private void ResizeDocument()
    {
        if (document.Source is not BitmapSource source || preview.ActualWidth <= 20 || preview.ActualHeight <= 20) return;
        double fit = Math.Min((preview.ActualWidth - 18) / source.PixelWidth, (preview.ActualHeight - 18) / source.PixelHeight);
        document.Width = source.PixelWidth * fit * zoom;
        document.Height = source.PixelHeight * fit * zoom;
    }

    private static Choice Candidate(OcrReading? reading, ReviewField field) =>
        new(reading is null ? null : field.Format(reading.Fields),
            reading?.Evidence.FirstOrDefault(e => e.Field == field.Key)?.Raw);

    private static void AddCandidate(Grid grid, int column, string model, Choice choice, TextBox editor, string field)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, column == 0 ? 5 : 0, 2) };
        panel.Children.Add(new TextBlock { Text = model, FontSize = 13 });
        string value = choice.Value ?? (choice.Raw is { Length: > 0 } raw ? raw + "（无法确认）" : "未识别");
        var button = new Button
        {
            Content = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap },
            IsEnabled = choice.Value is { Length: > 0 }, Margin = new Thickness(0, 1, 0, 3), Padding = new Thickness(6, 3, 6, 3)
        };
        button.ToolTip = button.IsEnabled ? "填入这个识别结果" : null;
        AutomationName(button, $"采用 {model} 的{field}");
        button.Click += (_, _) => editor.Text = choice.Value!;
        panel.Children.Add(button);
        Grid.SetColumn(panel, column);
        grid.Children.Add(panel);
    }

    private static string? BlankToNull(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? Money(decimal? amount) => amount is decimal value ? Normalize.Money(value) : null;
}
