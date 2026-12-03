using System.IO;
using Invoice.Core;

namespace Invoice.App;

internal static class OcrInstallation
{
    internal static LocalOcrSettings Resolve(LocalOcrSettings settings, string? applicationDirectory = null)
    {
        var root = Path.Combine(applicationDirectory ?? AppContext.BaseDirectory, "Ocr");
        var models = ModelsDirectory(settings, applicationDirectory);
        return settings with
        {
            Server = BundledRuntime(settings.Server, root, "llama", "llama-server.exe"),
            Python = BundledRuntime(settings.Python, root, "python", "python.exe"),
            Model = Default(settings.Model, models, "Xiaomi-OCR-0.gguf"),
            Projector = Default(settings.Projector, models, "mmproj-f16.gguf"),
            Detection = Default(settings.Detection, models, $"PP-OCRv6_{settings.Variant}_det_onnx"),
            Recognition = Default(settings.Recognition, models, $"PP-OCRv6_{settings.Variant}_rec_onnx")
        };
    }

    internal static string ModelsDirectory(LocalOcrSettings settings, string? applicationDirectory = null) =>
        string.IsNullOrWhiteSpace(settings.ModelDirectory)
            ? Path.Combine(applicationDirectory ?? AppContext.BaseDirectory, "Ocr", "models")
            : settings.ModelDirectory;

    private static string BundledRuntime(string configured, params string[] path)
    {
        var bundled = Path.Combine(path);
        return File.Exists(bundled) || string.IsNullOrWhiteSpace(configured) ? bundled : configured;
    }

    private static string Default(string configured, params string[] path) =>
        string.IsNullOrWhiteSpace(configured) ? Path.Combine(path) : configured;
}
