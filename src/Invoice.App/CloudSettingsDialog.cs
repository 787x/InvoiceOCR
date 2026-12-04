using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Invoice.Core;
using Microsoft.Win32;

namespace Invoice.App;

internal sealed class CloudSettingsDialog : FormDialog
{
    public CloudModel? Value { get; private set; }

    public CloudSettingsDialog(CloudModel? saved, Pdfium pdf, string title = "云端模型") : base(title, 570, 590)
    {
        saved ??= new();
        var preset = new ComboBox { ItemsSource = new[] { "MiMo · mimo-v2.6-flash", "MiMo · mimo-v2.6-pro", "DeepSeek · deepseek-flash", "自定义 OpenAI 兼容接口" } };
        AutomationName(preset, "填入模型预设");
        Form.Children.Add(new Label { Content = "填入模型预设" });
        Form.Children.Add(preset);
        var provider = new ComboBox { ItemsSource = new[] { "MiMo", "DeepSeek", "OpenAI 兼容" }, SelectedIndex = (int)saved.Provider };
        AutomationName(provider, "供应商协议");
        Form.Children.Add(new Label { Content = "供应商协议" });
        Form.Children.Add(provider);
        var address = Field("API 地址", saved.BaseUrl);
        Form.Children.Add(new Label { Content = "API Key" });
        var secret = new PasswordBox { Password = saved.ApiKey, Margin = new Thickness(0, 0, 0, 8) };
        AutomationName(secret, "API Key");
        Form.Children.Add(secret);
        var model = Field("模型名称", saved.Model);
        var advanced = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        Form.Children.Add(new Expander { Header = "高级参数", Content = advanced, Margin = new Thickness(0, 4, 0, 8) });
        var defaults = new CloudModel();
        var thinking = new ComboBox { ItemsSource = new[] { "自动（复杂任务使用思考）", "关闭", "开启", "供应商默认" }, SelectedIndex = (int)saved.Thinking };
        advanced.Children.Add(new Label { Content = "思考模式" });
        advanced.Children.Add(thinking);
        var effort = Field("思考强度（留空使用供应商默认）", saved.ReasoningEffort, parent: advanced);
        var temperature = Field("Temperature（选填）", Format(saved.Temperature), parent: advanced);
        var topP = Field("Top P（选填）", Format(saved.TopP), parent: advanced);
        temperature.ToolTip = "MiMo 和 DeepSeek 启用思考时会使用服务端的采样设置。";
        topP.ToolTip = "MiMo 在思考时使用服务端默认值。DeepSeek Flash 仅在思考时使用此参数，DeepSeek V4 Pro 仅在非思考时使用。";
        var output = Field("输出 token 数（选填）", Format(saved.OutputTokens), parent: advanced);
        var tokenName = Field("输出长度参数名（选填）", saved.TokenParameter, parent: advanced);
        var jsonMode = new ComboBox { ItemsSource = new[] { "按供应商协议", "JSON 模式", "普通文本" }, SelectedIndex = saved.JsonMode is null ? 0 : saved.JsonMode.Value ? 1 : 2 };
        advanced.Children.Add(new Label { Content = "输出格式" });
        advanced.Children.Add(jsonMode);
        var stream = new CheckBox { Content = "使用流式响应", IsChecked = saved.Stream };
        advanced.Children.Add(stream);
        var timeout = Field("单次请求超时（秒）", Format(saved.TimeoutSeconds), parent: advanced);
        var retries = Field("自动重试次数", Format(saved.Retries), parent: advanced);
        var pages = Field("每批页数", Format(saved.PagesPerRequest), parent: advanced);
        var edge = Field("识别图像长边（像素）", Format(saved.ImageEdge), parent: advanced);
        var extra = Field("自定义请求参数（JSON 对象，可覆盖协议参数）", saved.ExtraJson, parent: advanced);
        var prompt = Field("补充识别提示词", saved.Prompt, parent: advanced);
        foreach (var input in new[] { extra, prompt })
        {
            input.AcceptsReturn = true;
            input.TextWrapping = TextWrapping.Wrap;
            input.MinHeight = 55;
        }
        preset.SelectionChanged += (_, _) =>
        {
            var template = preset.SelectedIndex switch
            {
                0 => CloudModel.Preset(CloudProvider.MiMo),
                1 => CloudModel.Preset(CloudProvider.MiMo, "mimo-v2.6-pro"),
                2 => CloudModel.Preset(CloudProvider.DeepSeek),
                _ => defaults
            };
            provider.SelectedIndex = (int)template.Provider;
            address.Text = template.BaseUrl;
            model.Text = template.Model;
        };
        var actions = new WrapPanel();
        Form.Children.Add(actions);
        var connection = new Button { Content = "测试连接" };
        var vision = new Button { Content = "测试图片识别…" };
        var remove = new Button { Content = "清除模型配置" };
        actions.Children.Add(connection);
        actions.Children.Add(vision);
        actions.Children.Add(remove);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Form.Children.Add(status);
        var cancellation = new CancellationTokenSource();
        Closed += (_, _) => { cancellation.Cancel(); cancellation.Dispose(); };
        remove.Click += (_, _) => { Value = null; DialogResult = true; };
        connection.Click += async (_, _) => await Test(null);
        vision.Click += async (_, _) =>
        {
            var file = new OpenFileDialog { Title = "选择云端识别测试原件", Filter = "发票文件|*.pdf;*.png;*.jpg;*.jpeg;*.webp;*.tif;*.tiff" };
            if (file.ShowDialog(this) == true) await Test(file.FileName);
        };
        Buttons("保存模型", () =>
        {
            try { Value = Read(); DialogResult = true; }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or JsonException) { Error(ex.Message); }
        });

        CloudModel Read()
        {
            CloudModel value = new((CloudProvider)provider.SelectedIndex, address.Text.Trim(), model.Text.Trim(), secret.Password,
                (CloudThinking)thinking.SelectedIndex, Optional(effort), Decimal(temperature), Decimal(topP), Integer(output), Optional(tokenName),
                jsonMode.SelectedIndex == 0 ? null : jsonMode.SelectedIndex == 1, stream.IsChecked == true, Optional(extra), Optional(prompt),
                Integer(timeout) ?? defaults.TimeoutSeconds, Integer(retries) ?? defaults.Retries,
                Integer(pages) ?? defaults.PagesPerRequest, Integer(edge) ?? defaults.ImageEdge);
            value.Validate();
            return value;
        }

        async Task Test(string? path)
        {
            actions.IsEnabled = false;
            status.Text = "请求中…";
            var token = cancellation.Token;
            try
            {
                var selected = Read();
                if (path is null)
                {
                    await new CloudLlmClient().RequestAsync(selected, "仅返回 JSON 对象 {\"ok\":true}。", [], false, token);
                    status.Text = "连接成功，模型已返回有效 JSON。";
                }
                else
                {
                    var cloud = new CloudInvoiceRecognition(new(selected), new OcrImageReader(pdf, 0));
                    status.Text = await Task.Run(() => cloud.TestImageAsync(Batch.ReadSnapshot(path, token),
                        Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase), token), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or ArgumentException or FormatException or OverflowException or JsonException)
            { status.Text = ex.Message; }
            finally { actions.IsEnabled = true; }
        }
    }

    private static string? Optional(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
    private static double? Decimal(TextBox box) => Optional(box) is { } text ? double.Parse(text, CultureInfo.InvariantCulture) : null;
    private static int? Integer(TextBox box) => Optional(box) is { } text ? int.Parse(text, CultureInfo.InvariantCulture) : null;
    private static string? Format(IFormattable? value) => value?.ToString(null, CultureInfo.InvariantCulture);
}
