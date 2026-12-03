using System.IO;
using System.Text.RegularExpressions;
using Invoice.Core;

namespace Invoice.App;

internal static class OcrInstallation
{
    internal static string Mode(LocalOcrSettings settings) => settings.ModelMode.Length != 0 ? settings.ModelMode :
        new[] { settings.Model, settings.Projector, settings.Detection, settings.Recognition }.Any(p => !string.IsNullOrWhiteSpace(p))
            ? "expert" : string.IsNullOrWhiteSpace(settings.ModelDirectory) ? "built-in" : "suite";

    internal static LocalOcrSettings Resolve(LocalOcrSettings settings, string? applicationDirectory = null, CancellationToken token = default)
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
                pair = FindPair(models, expert && settings.Model.Length != 0, expert && settings.Projector.Length != 0, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { pair.Issue = "模型目录无法扫描：" + e.Message; }
        if (mode == "suite" && pair.Issue is null && (pair.Model.Length == 0 || pair.Projector.Length == 0))
            pair.Issue = "整套目录缺少可读取的主模型 GGUF 或 CLIP 视觉投影器。";
        string defaultDetection = Path.Combine(models, $"PP-OCRv6_{settings.Variant}_det_onnx");
        string defaultRecognition = Path.Combine(models, $"PP-OCRv6_{settings.Variant}_rec_onnx");
        string? verificationIssue = null;
        if (scan && (!expert || settings.Detection.Length == 0 || settings.Recognition.Length == 0))
        {
            try
            {
                var candidates = PaddleCandidates(models, token)
                    .Where(candidate => candidate.Variant.Equals(settings.Variant, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (!expert || settings.Detection.Length == 0) defaultDetection = FindPaddle("det", defaultDetection);
                if (!expert || settings.Recognition.Length == 0) defaultRecognition = FindPaddle("rec", defaultRecognition);

                string FindPaddle(string kind, string fallback)
                {
                    var matches = candidates.Where(candidate => candidate.Kind == kind).Select(candidate => candidate.Path).ToArray();
                    if (matches.Length > 1) verificationIssue = $"PP-OCRv6 {kind} 存在多个候选，请在专家模式指定目录。";
                    return matches.Length == 1 ? matches[0] : fallback;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { verificationIssue = "PP-OCRv6 模型目录无法扫描：" + e.Message; }
        }
        return settings with
        {
            ModelResolutionIssue = pair.Issue,
            VerificationResolutionIssue = verificationIssue,
            Server = ResolvePath(settings.Server, app, Path.Combine(root, "llama", "llama-server.exe")),
            Python = ResolvePath(settings.Python, app, Path.Combine(root, "python", "python.exe")),
            PromptFile = ResolvePath(settings.PromptFile, app, ""),
            TemplateFile = ResolvePath(settings.TemplateFile, app, ""),
            Model = ResolvePath(expert ? settings.Model : "", app, pair.Model.Length != 0 ? pair.Model : Path.Combine(models, "Xiaomi-OCR-0.gguf")),
            Projector = ResolvePath(expert ? settings.Projector : "", app, pair.Projector.Length != 0 ? pair.Projector : Path.Combine(models, "mmproj-f16.gguf")),
            Detection = ResolvePath(expert ? settings.Detection : "", app, defaultDetection),
            Recognition = ResolvePath(expert ? settings.Recognition : "", app, defaultRecognition)
        };
    }

    internal static string ModelsDirectory(LocalOcrSettings settings, string? applicationDirectory = null)
    {
        var app = Path.GetFullPath(applicationDirectory ?? AppContext.BaseDirectory);
        return ResolvePath(Mode(settings) == "built-in" ? "" : settings.ModelDirectory, app, Path.Combine(app, "Ocr", "models"));
    }

    internal static bool HasPaddleModel(string directory) =>
        File.Exists(Path.Combine(directory, "inference.onnx")) && File.Exists(Path.Combine(directory, "inference.yml"));

    internal static IEnumerable<string> Variants(string models, CancellationToken token = default) =>
        PaddleCandidates(models, token).GroupBy(candidate => candidate.Variant, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(candidate => candidate.Kind).Distinct().Count() == 2)
            .Select(group => group.Key).Order(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<(string Variant, string Kind, string Path)> PaddleCandidates(string models, CancellationToken token)
    {
        if (!Directory.Exists(models)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(models))
        {
            token.ThrowIfCancellationRequested();
            if (!HasPaddleModel(directory)) continue;
            using var metadata = File.OpenText(Path.Combine(directory, "inference.yml"));
            // The discovery hint is in Global near the start of the official metadata.
            // Paddle validates the complete YAML and the ONNX model when the engine loads.
            var prefix = new char[64 * 1024];
            int length = metadata.ReadBlock(prefix, 0, prefix.Length);
            var match = Regex.Match(new string(prefix, 0, length),
                @"(?m)^\s*model_name\s*:\s*['""]?(PP-OCRv6_[A-Za-z0-9_-]+_(?:det|rec))\b", RegexOptions.IgnoreCase);
            string name = match.Success ? match.Groups[1].Value : Path.GetFileName(directory);
            var spec = Regex.Match(name, @"^PP-OCRv6_(.+)_(det|rec)(?:_onnx)?$", RegexOptions.IgnoreCase);
            if (spec.Success) yield return (spec.Groups[1].Value, spec.Groups[2].Value.ToLowerInvariant(), directory);
        }
    }

    private static (string Model, string Projector, string? Issue) FindPair(string directory, bool modelSelected, bool projectorSelected, CancellationToken token)
    {
        if (!Directory.Exists(directory)) return ("", "", null);
        var models = new List<string>();
        var projectors = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.gguf"))
        {
            token.ThrowIfCancellationRequested();
            var info = GgufModel.Read(path, token);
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
