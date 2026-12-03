using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Invoice.Core;
using Microsoft.Win32;

namespace Invoice.App;

internal class FormDialog : Window
{
    protected readonly StackPanel Form = new();

    protected FormDialog(string title, int width, int height)
    {
        Title = title;
        Width = width;
        Height = height;
        FontSize = 17;
        FontFamily = new("Microsoft YaHei UI, Segoe UI");
        MinWidth = 350;
        MinHeight = 240;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer
        {
            Content = Form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(16)
        };
    }

    protected TextBox Field(string label, string? value, bool readOnly = false, Panel? parent = null)
    {
        var text = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 3) };
        var input = new TextBox { Text = value ?? "", IsReadOnly = readOnly, Margin = new Thickness(0, 0, 0, 8) };
        AutomationName(input, label);
        (parent ?? Form).Children.Add(text);
        (parent ?? Form).Children.Add(input);
        return input;
    }

    protected CheckBox Toggle(string label, bool value)
    {
        var choice = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 4, 0, 8) };
        Form.Children.Add(choice);
        return choice;
    }

    protected void Buttons(string label, Action save)
    {
        var bar = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 7, 0, 0) };
        var accept = new Button { Content = label, IsDefault = true, Style = (Style)FindResource("Primary") };
        accept.Click += (_, _) => save();
        bar.Children.Add(accept);
        bar.Children.Add(new Button { Content = "取消", IsCancel = true });
        Form.Children.Add(bar);
    }

    protected void Error(string text) => MessageBox.Show(this, text, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    protected static void AutomationName(DependencyObject item, string label) =>
        System.Windows.Automation.AutomationProperties.SetName(item, label);
}

internal sealed class ReviewDialog : FormDialog
{
    public Fields? Reviewed { get; private set; }
    public string Note { get; private set; } = "";

    public ReviewDialog(InvoiceRow row, Action<Window> showInvoice) : base("人工复核", 550, 670)
    {
        var f = row.Fields;
        var open = new Button { Content = "查看原件和详情", HorizontalAlignment = HorizontalAlignment.Left };
        open.Click += (_, _) => showInvoice(this);
        Form.Children.Add(open);
        var number = Field("发票号码", f.InvoiceNumber);
        var date = Field("开票日期（例如 2026-12-01）", f.InvoiceDate?.ToString("yyyy-MM-dd"));
        var amount = Field("价税合计小写", Money(f.TotalAmount));
        var buyer = Field("实际购买方税号", f.BuyerTaxId);
        var optional = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
        var code = Field("发票代码（传统发票必填）", f.Code, parent: optional);
        var name = Field("购买方名称", f.BuyerName, parent: optional);
        var net = Field("不含税金额", Money(f.NetAmount), parent: optional);
        var tax = Field("税额", Money(f.TaxAmount), parent: optional);
        var upper = Field("价税合计大写", f.UpperTotal, parent: optional);
        Form.Children.Add(new Expander { Header = "其他发票字段", Content = optional, Margin = new Thickness(0, 0, 0, 6) });
        var note = Field("复核说明", "");
        var verified = Toggle("我已查看原件，并确认整个文件只对应这一张发票。", false);
        Buttons("保存并重新校验", () =>
        {
            var n = Normalize.Number(number.Text);
            var d = Normalize.Date(date.Text);
            var a = Normalize.Amount(amount.Text);
            var b = Normalize.TaxId(buyer.Text);
            var c = Normalize.Compact(code.Text);
            var netValue = Normalize.Amount(net.Text);
            var taxValue = Normalize.Amount(tax.Text);
            if (verified.IsChecked != true)
                Error("请核对原始文件并确认它只对应一张发票。");
            else if (n is null || d is null || a is null || b is null ||
                (c.Length != 0 || n.Length == 8) && (c.Length is not (10 or 12) || !c.All(char.IsAsciiDigit)))
                Error("请检查发票号码、日期、金额、税号及发票代码。");
            else if (!string.IsNullOrWhiteSpace(net.Text) && netValue is null ||
                !string.IsNullOrWhiteSpace(tax.Text) && taxValue is null)
                Error("请输入有效的不含税金额和税额，或将确实无法确认的字段留空。");
            else
            {
                Reviewed = f with { InvoiceNumber = n, InvoiceDate = d, TotalAmount = a, BuyerTaxId = b,
                    Code = c.Length == 0 ? null : c, BuyerName = name.Text.Trim(), NetAmount = netValue, TaxAmount = taxValue,
                    UpperTotal = string.IsNullOrWhiteSpace(upper.Text) ? null : Normalize.Compact(upper.Text) };
                Note = note.Text.Trim();
                DialogResult = true;
            }
        });
    }

    private static string? Money(decimal? amount) => amount.HasValue ? Normalize.Money(amount.Value) : null;
}

internal sealed class SettingsDialog : FormDialog
{
    public Preferences Value { get; private set; }
    public SettingsDialog(Preferences settings, Pdfium pdf) : base("软件设置", 540, 520)
    {
        Value = settings;
        var tax = Field("默认购买方税号", settings.BuyerTaxId);
        tax.AcceptsReturn = true;
        tax.TextWrapping = TextWrapping.Wrap;
        tax.MaxHeight = 88;
        tax.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        tax.ToolTip = "新任务自动选用这些税号，可留空。多个税号用逗号或换行分隔。";
        var commonTax = Field("常用购买方税号（在主页按需勾选）", settings.SavedBuyerTaxIds);
        commonTax.AcceptsReturn = true;
        commonTax.TextWrapping = TextWrapping.Wrap;
        commonTax.MinHeight = 72;
        commonTax.MaxHeight = 128;
        commonTax.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        commonTax.ToolTip = "每行输入一个税号，也可以用逗号分隔。";
        var output = Field("默认 Excel 保存目录（留空时使用任务文件夹）", settings.OutputDirectory, readOnly: true);
        var pathCommands = new WrapPanel();
        var choose = new Button { Content = "选择目录…" };
        choose.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { InitialDirectory = output.Text };
            if (dialog.ShowDialog(this) == true) output.Text = dialog.FolderName;
        };
        var clear = new Button { Content = "清除目录" };
        clear.Click += (_, _) => output.Clear();
        pathCommands.Children.Add(choose);
        pathCommands.Children.Add(clear);
        Form.Children.Add(pathCommands);
        var recursive = Toggle("新任务默认扫描子文件夹", settings.Recursive);
        var auto = Toggle("新任务处理完成后自动重命名合格文件", settings.AutoRename);
        var software = Toggle("使用 WPF 软件渲染", settings.SoftwareRendering);
        var layoutLabel = new Label { Content = "界面样式", Padding = new Thickness(0, 4, 0, 3) };
        var layout = new ComboBox { ItemsSource = new[] { "大字版（默认）", "紧凑版（原界面）" }, SelectedIndex = settings.ClassicLayout ? 1 : 0 };
        AutomationName(layout, "界面样式");
        Form.Children.Add(layoutLabel);
        Form.Children.Add(layout);
        var local = settings.LocalOcr ?? new LocalOcrSettings();
        var ocr = new Button { Content = "本地 OCR 设置…", HorizontalAlignment = HorizontalAlignment.Left };
        ocr.Click += (_, _) =>
        {
            var dialog = new OcrSettingsDialog(local, pdf) { Owner = this };
            if (dialog.ShowDialog() == true) local = dialog.Value;
        };
        Form.Children.Add(ocr);
        Buttons("保存设置", () =>
        {
            var normalized = Normalize.OptionalTargetTaxIds(tax.Text);
            var saved = Normalize.OptionalTargetTaxIds(commonTax.Text);
            if (normalized is null || saved is null) { Error(Normalize.TargetTaxIdHint); return; }
            Value = new(normalized, recursive.IsChecked == true, auto.IsChecked == true,
                software.IsChecked == true, output.Text, layout.SelectedIndex == 1, local, saved);
            DialogResult = true;
        });
    }
}

internal sealed class PlanDialog : Window
{
    public PlanDialog(IReadOnlyList<RenamePlan> plan)
    {
        Title = "重命名计划";
        Width = 990;
        Height = 520;
        FontSize = 17;
        FontFamily = new("Microsoft YaHei UI, Segoe UI");
        MinWidth = 540;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(14) };
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 9, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        var count = plan.Count(p => p.ChangesPath);
        var execute = new Button { Content = $"执行 {count} 项重命名", IsEnabled = count > 0 };
        execute.Click += (_, _) => DialogResult = true;
        actions.Children.Add(execute);
        actions.Children.Add(new Button { Content = "关闭", IsCancel = true });
        panel.Children.Add(actions);
        var list = new DataGrid { ItemsSource = plan };
        AddColumn("当前路径", nameof(RenamePlan.Source), new(1, DataGridLengthUnitType.Star));
        AddColumn("目标路径", nameof(RenamePlan.Target), new(1, DataGridLengthUnitType.Star));
        AddColumn("计划", nameof(RenamePlan.Notice), new(130));
        panel.Children.Add(list);
        Content = panel;

        void AddColumn(string title, string path, DataGridLength width) =>
            list.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding(path), Width = width,
                ElementStyle = (Style)FindResource("TableText") });
    }
}
