using System.IO;
using Invoice.Core;

namespace Invoice.App;

internal static class OcrInstallation
{
    internal static string Mode(LocalOcrSettings settings) => settings.ModelMode.Length != 0 ? settings.ModelMode :
        new[] { settings.Model, settings.Projector, settings.Detection, settings.Recognition }.Any(p => !string.IsNullOrWhiteSpace(p))
            ? "expert" : string.IsNullOrWhiteSpace(settings.ModelDirectory) ? "built-in" : "suite";

    internal static LocalOcrSettings Resolve(LocalOcrSettings settings, string? applicationDirectory = null)
    {
        var app = Path.GetFullPath(applicationDirectory ?? AppContext.BaseDirectory);
        var root = Path.Combine(app, "Ocr");
        var models = ModelsDirectory(settings, app);
        var mode = Mode(settings);
        bool expert = mode == "expert";
        bool scan = mode == "suite" || expert && !string.IsNullOrWhiteSpace(settings.ModelDirectory);
        (string Model, string Projector, string? Issue) pair = ("", "", null);
        try
        {
            if (scan && (mode == "suite" || settings.Model.Length == 0 || settings.Projector.Length == 0))
                pair = FindPair(models, expert && settings.Model.Length != 0, expert && settings.Projector.Length != 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { pair.Issue = "模型目录无法扫描：" + e.Message; }
        if (mode == "suite" && pair.Issue is null && (pair.Model.Length == 0 || pair.Projector.Length == 0))
            pair.Issue = "整套目录缺少可读取的主模型 GGUF 或 CLIP 视觉投影器。";
        return settings with
        {
            ModelResolutionIssue = pair.Issue,
            Server = ResolvePath(settings.Server, app, Path.Combine(root, "llama", "llama-server.exe")),
            Python = ResolvePath(settings.Python, app, Path.Combine(root, "python", "python.exe")),
            PromptFile = ResolvePath(settings.PromptFile, app, ""),
            TemplateFile = ResolvePath(settings.TemplateFile, app, ""),
            Model = ResolvePath(expert ? settings.Model : "", app, pair.Model.Length != 0 ? pair.Model : Path.Combine(models, "Xiaomi-OCR-0.gguf")),
            Projector = ResolvePath(expert ? settings.Projector : "", app, pair.Projector.Length != 0 ? pair.Projector : Path.Combine(models, "mmproj-f16.gguf")),
            Detection = ResolvePath(expert ? settings.Detection : "", app, Path.Combine(models, $"PP-OCRv6_{settings.Variant}_det_onnx")),
            Recognition = ResolvePath(expert ? settings.Recognition : "", app, Path.Combine(models, $"PP-OCRv6_{settings.Variant}_rec_onnx"))
        };
    }

    internal static string ModelsDirectory(LocalOcrSettings settings, string? applicationDirectory = null)
    {
        var app = Path.GetFullPath(applicationDirectory ?? AppContext.BaseDirectory);
        return ResolvePath(Mode(settings) == "built-in" ? "" : settings.ModelDirectory, app, Path.Combine(app, "Ocr", "models"));
    }

    internal static bool HasPaddleModel(string directory) =>
        File.Exists(Path.Combine(directory, "inference.onnx")) && File.Exists(Path.Combine(directory, "inference.yml"));

    internal static IEnumerable<string> Variants(string models) => Directory.Exists(models)
        ? Directory.EnumerateDirectories(models, "PP-OCRv6_*_det_onnx")
            .Where(HasPaddleModel)
            .Select(path => Path.GetFileName(path)["PP-OCRv6_".Length..^"_det_onnx".Length])
            .Where(variant => HasPaddleModel(Path.Combine(models, $"PP-OCRv6_{variant}_rec_onnx")))
            .Order(StringComparer.OrdinalIgnoreCase)
        : [];

    private static (string Model, string Projector, string? Issue) FindPair(string directory, bool modelSelected, bool projectorSelected)
    {
        if (!Directory.Exists(directory)) return ("", "", null);
        var models = new List<string>();
        var projectors = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.gguf"))
        {
            var info = GgufModel.Read(path);
            if (!projectorSelected && info?.Architecture == "clip") projectors.Add(path);
            else if (!modelSelected && info is { Architecture: not "clip" }) models.Add(path);
        }
        if (models.Count > 1 || projectors.Count > 1)
            return ("", "", "整套目录中存在多个 GGUF 候选。请在专家模式中分别指定主模型及其配套投影器。");
        return (models.SingleOrDefault() ?? "", projectors.SingleOrDefault() ?? "", null);
    }

    private static string ResolvePath(string configured, string app, string fallback)
    {
        if (string.IsNullOrWhiteSpace(configured)) return fallback;
        try { return Path.GetFullPath(configured, app); }
        catch (ArgumentException) { return configured; } // Component checks report this path without disabling its peer.
    }
}
