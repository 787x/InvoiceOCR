using Invoice.App;
using Invoice.Core;

namespace Invoice.Tests;

public sealed class OcrInstallationTests
{
    [Fact]
    public void ExplicitRuntimesOverrideBundledFilesEvenIfTheExplicitPathIsMissing()
    {
        using var folder = new TestFolder();
        var llama = Path.Combine(folder.Root, "Ocr", "llama", "llama-server.exe");
        var python = Path.Combine(folder.Root, "Ocr", "python", "python.exe");
        foreach (var executable in new[] { llama, python })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllBytes(executable, []);
        }
        var manualModel = Path.Combine(folder.Root, "custom.gguf");
        var manualModels = Path.Combine(folder.Root, "portable-models");
        string customLlama = Path.Combine(folder.Root, "custom", "llama-server.exe");
        string customPython = Path.Combine(folder.Root, "custom", "python.exe");
        var configured = new LocalOcrSettings(Server: customLlama, Python: customPython,
            Model: manualModel, ModelDirectory: manualModels);
        var resolved = OcrInstallation.Resolve(configured, folder.Root);
        Assert.Equal(customLlama, resolved.Server);
        Assert.Equal(customPython, resolved.Python);
        Assert.Equal(manualModel, resolved.Model);
        Assert.Equal(Path.Combine(manualModels, "mmproj-f16.gguf"), resolved.Projector);
        Assert.Equal(Path.Combine(manualModels, "PP-OCRv6_medium_det_onnx"), resolved.Detection);

        var empty = new LocalOcrSettings();
        var defaults = OcrInstallation.Resolve(empty, folder.Root);
        Assert.Equal(llama, defaults.Server);
        Assert.Equal(python, defaults.Python);
        Assert.Equal(Path.Combine(folder.Root, "Ocr", "models", "Xiaomi-OCR-0.gguf"), defaults.Model);
        Assert.Empty(empty.Server);
        Assert.Empty(empty.Model);
    }
}
