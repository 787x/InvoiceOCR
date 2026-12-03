using System.Windows;
using System.Windows.Controls;
using Invoice.Core;

namespace Invoice.App;

internal sealed class ClassificationSettingsDialog : FormDialog
{
    public ClassificationSettings Value { get; private set; }

    public ClassificationSettingsDialog(ClassificationSettings settings) : base("发票分类设置", 600, 650)
    {
        Value = settings;
        var categories = settings.Categories.ToList();
        var enabled = Toggle("新任务启用自动分类", settings.Enabled);
        var mode = new ComboBox
        {
            ItemsSource = new[] { "规则优先，Xiaomi-OCR 辅助", "全部由 Xiaomi-OCR 分类" },
            SelectedIndex = (int)settings.Mode, Margin = new Thickness(0, 0, 0, 8)
        };
        AutomationName(mode, "分类方式");
        Form.Children.Add(mode);
        var list = new ListBox { Height = 135, DisplayMemberPath = nameof(InvoiceCategory.Name) };
        AutomationName(list, "分类顺序");
        Form.Children.Add(list);
        var tools = new WrapPanel();
        Form.Children.Add(tools);
        var name = Field("名称", "");
        var description = Field("说明（可留空）", "");
        var keywords = Field("规则关键词（与完整项目名或税收分类简称匹配）", "");
        keywords.ToolTip = "用顿号、逗号或换行分隔。";
        var excluded = Field("排除项目（可留空）", "");
        excluded.ToolTip = "填写完整项目名称，用顿号、逗号或换行分隔。命中时排除此类别。";
        var fallback = Toggle("设为兜底分类", false);
        name.MaxLength = 32;
        description.MaxLength = 96;
        keywords.MaxLength = 180;
        excluded.MaxLength = 180;
        foreach (var input in new[] { name, description, keywords, excluded })
        {
            input.AcceptsReturn = true;
            input.TextWrapping = TextWrapping.Wrap;
            input.MaxHeight = 76;
            input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        int active = -1;
        bool refreshing = false;
        list.SelectionChanged += (_, _) =>
        {
            if (refreshing) return;
            Remember();
            Refresh(list.SelectedIndex);
        };
        AddButton("新增", () =>
        {
            if (categories.Count >= 20) { Error("最多可配置 20 个分类。"); return; }
            Remember();
            categories.Add(new(""));
            Refresh(categories.Count - 1);
            name.Focus();
        });
        AddButton("删除", () =>
        {
            if (active < 0) return;
            categories.RemoveAt(active);
            Refresh(Math.Min(active, categories.Count - 1));
        });
        AddButton("上移", () => Move(-1));
        AddButton("下移", () => Move(1));
        AddButton("恢复默认", () =>
        {
            var defaults = ClassificationSettings.Defaults;
            categories = defaults.Categories.ToList();
            enabled.IsChecked = defaults.Enabled;
            mode.SelectedIndex = (int)defaults.Mode;
            Refresh(0);
        });
        Buttons("保存分类设置", () =>
        {
            Remember();
            try
            {
                Value = new ClassificationSettings(enabled.IsChecked == true, (ClassificationMode)mode.SelectedIndex,
                    [.. categories]).Validate();
                DialogResult = true;
            }
            catch (ArgumentException ex) { Error(ex.Message); }
        });
        Refresh(0);

        void Remember()
        {
            if (active >= 0) categories[active] = new(name.Text, description.Text, keywords.Text, fallback.IsChecked == true, excluded.Text);
        }
        void Refresh(int index)
        {
            refreshing = true;
            list.ItemsSource = categories.ToArray();
            active = index;
            list.SelectedIndex = index;
            var selected = index < 0 ? new InvoiceCategory("") : categories[index];
            name.Text = selected.Name;
            description.Text = selected.Description;
            keywords.Text = selected.Keywords;
            excluded.Text = selected.ExcludedItems;
            fallback.IsChecked = selected.Fallback;
            name.IsEnabled = description.IsEnabled = keywords.IsEnabled = excluded.IsEnabled = fallback.IsEnabled = index >= 0;
            refreshing = false;
        }
        void Move(int offset)
        {
            int target = active + offset;
            if (active < 0 || target < 0 || target >= categories.Count) return;
            Remember();
            (categories[active], categories[target]) = (categories[target], categories[active]);
            Refresh(target);
        }
        void AddButton(string label, Action action)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => action();
            tools.Children.Add(button);
        }
    }
}

internal enum ClassificationAction { Manual, Selected, All, ApplyDefaults }

internal sealed class InvoiceClassificationDialog : FormDialog
{
    public ClassificationAction Action { get; private set; }
    public string? Choice { get; private set; }
    public bool OverwriteManual { get; private set; }

    public InvoiceClassificationDialog(Job job, InvoiceRow? row, bool defaultsEnabled) : base("发票分类", 560, 460)
    {
        if (row is not null)
        {
            Form.Children.Add(new TextBlock { Text = row.Name, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            Form.Children.Add(new TextBlock { Text = row.CategoryDetail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 8) });
        }
        bool canChoose = row?.Hash is not null && !row.FileOperationPending &&
            row.Validation is not (ValidationState.Stale or ValidationState.AwaitingScan);
        var choice = new ComboBox { ItemsSource = job.Categories.Choices.ToArray(), SelectedItem = row?.Category, IsEnabled = canChoose };
        AutomationName(choice, "消费分类");
        if (row is not null) Form.Children.Add(choice);
        var manual = new WrapPanel();
        Form.Children.Add(manual);
        var overwrite = Toggle("重新自动分类时覆盖人工分类", false);
        AddAction(manual, "保存人工分类", ClassificationAction.Manual, canChoose);
        var automatic = new WrapPanel();
        Form.Children.Add(automatic);
        AddAction(automatic, "重新分类选中发票", ClassificationAction.Selected, canChoose);
        AddAction(automatic, "重新分类当前任务", ClassificationAction.All, true);
        AddAction(automatic, defaultsEnabled ? "应用默认分类设置并重新分类" : "应用默认分类设置（关闭自动分类）",
            ClassificationAction.ApplyDefaults, true);
        Form.Children.Add(new Button { Content = "关闭", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right });

        void AddAction(Panel parent, string label, ClassificationAction action, bool available)
        {
            var button = new Button { Content = label, IsEnabled = available };
            button.Click += (_, _) =>
            {
                Action = action;
                Choice = choice.SelectedItem as string;
                OverwriteManual = action != ClassificationAction.Manual && overwrite.IsChecked == true;
                DialogResult = true;
            };
            parent.Children.Add(button);
        }
    }
}
