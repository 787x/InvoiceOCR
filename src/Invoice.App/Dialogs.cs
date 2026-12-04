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
        var mode = new ComboBox { ItemsSource = new[] { "智能自动", "云端优先", "仅本地" }, SelectedIndex = (int)settings.RecognitionMode };
        Form.Children.Add(new Label { Content = "新任务识别模式" });
        Form.Children.Add(mode);
        var multi = new ComboBox { ToolTip = "修改后应用于当前任务和新任务。", ItemsSource = new[] { "多票仅出表，保留原件", "生成按金额命名的独立文件，保留原件" }, SelectedIndex = (int)settings.MultiInvoice };
        Form.Children.Add(new Label { Content = "按金额整理多票文件" });
        Form.Children.Add(multi);
        var cloud = settings.Cloud ?? new CloudSettings();
        var cloudButtons = new WrapPanel();
        Form.Children.Add(cloudButtons);
        var primary = new Button();
        var backup = new Button();
        cloudButtons.Children.Add(primary);
        cloudButtons.Children.Add(backup);
        RefreshCloud();
        primary.Click += (_, _) => ConfigureModel(false);
        backup.Click += (_, _) => ConfigureModel(true);
        var cloudOptions = new StackPanel();
        Form.Children.Add(new Expander { Header = "云端批量参数", Content = cloudOptions });
        var concurrency = Field("并发请求数", cloud.Concurrency.ToString(System.Globalization.CultureInfo.InvariantCulture), parent: cloudOptions);
        var categories = settings.Classification ?? ClassificationSettings.Defaults;
        var classification = new Button { Content = "发票分类设置…", HorizontalAlignment = HorizontalAlignment.Left };
        classification.Click += (_, _) =>
        {
            var dialog = new ClassificationSettingsDialog(categories) { Owner = this };
            if (dialog.ShowDialog() == true) categories = dialog.Value;
        };
        Form.Children.Add(classification);
        Buttons("保存设置", () =>
        {
            var normalized = Normalize.OptionalTargetTaxIds(tax.Text);
            var saved = Normalize.OptionalTargetTaxIds(commonTax.Text);
            if (normalized is null || saved is null) { Error(Normalize.TargetTaxIdHint); return; }
            if (!int.TryParse(concurrency.Text, out int concurrent) || concurrent < 1) { Error("云端并发请求数应为正整数。"); return; }
            Value = new(normalized, recursive.IsChecked == true, auto.IsChecked == true,
                software.IsChecked == true, output.Text, layout.SelectedIndex == 1, local, saved, categories,
                cloud with { Concurrency = concurrent }, (RecognitionMode)mode.SelectedIndex, (MultiInvoiceHandling)multi.SelectedIndex);
            DialogResult = true;
        });

        void RefreshCloud()
        {
            primary.Content = cloud.Primary is { } p ? $"云端模型 · {p.Model}…" : "设置云端模型…";
            backup.Content = cloud.Backup is { } b ? $"备用模型 · {b.Model}…" : "备用模型（选填）…";
        }

        void ConfigureModel(bool secondary)
        {
            var dialog = new CloudSettingsDialog(secondary ? cloud.Backup : cloud.Primary, pdf, secondary ? "备用云端模型" : "云端模型") { Owner = this };
            if (dialog.ShowDialog() != true) return;
            cloud = secondary ? cloud with { Backup = dialog.Value } : cloud with { Primary = dialog.Value };
            RefreshCloud();
        }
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
        var execute = new Button { Content = plan.Any(p => p.Retirement) ? $"执行 {count} 项整理" : $"执行 {count} 项重命名", IsEnabled = count > 0 };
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
