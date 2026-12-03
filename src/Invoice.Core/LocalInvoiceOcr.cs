using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Invoice.Core;

public record LocalOcrSettings(
    bool Enabled = true, string Server = "", string Model = "", string Projector = "",
    string Python = "", string Detection = "", string Recognition = "",
    string Variant = "medium", string PromptFile = "", string TemplateFile = "",
    int Gpu = 0, int GpuLayers = 20, bool ProjectorOnGpu = false, int GpuMemoryMiB = 1900,
    int Context = 4096, int Batch = 256, int UBatch = 128, int ImageTokens = 1024, int MaxEdge = 2560,
    double Temperature = 0, double TopP = 1, int TopK = 40, int MaxTokens = 384,
    int TimeoutSeconds = 180, bool RetryOom = true, int CpuThreads = 2, int DetectionSide = 2048,
    double DetectionThreshold = .3, double BoxThreshold = .6, double Unclip = 1.5, double MinimumScore = .85,
    int Rotate = 0, int CpuRecognitionBatch = 4, bool ReuseWorkers = true, string ModelDirectory = "")
{
    public void Validate()
    {
        if (Variant is not ("medium" or "small") || Gpu is < 0 or > 15 || GpuLayers is < 1 or > 99 ||
            Context is < 2048 or > 16384 || Batch is < 32 or > 2048 || UBatch is < 32 || UBatch > Batch ||
            ImageTokens is < 1024 or > 8192 || MaxTokens is < 128 or > 2048 || ImageTokens + MaxTokens + 512 > Context ||
            MaxEdge is < 1600 or > 4096 || TimeoutSeconds is < 10 or > 900 || CpuThreads is < 1 or > 32 ||
            DetectionSide is < 960 or > 4096 || Rotate is not (0 or 90 or 180 or 270) || CpuRecognitionBatch is < 1 or > 8 ||
            !(Temperature is >= 0 and <= 2 && TopP is > 0 and <= 1 && TopK is >= 1 and <= 1000 &&
            MinimumScore is > 0 and <= 1 && DetectionThreshold is > 0 and <= 1 && BoxThreshold is > 0 and <= 1 &&
            Unclip is >= 1 and <= 4 && GpuMemoryMiB is >= 256 and < 2048))
            throw new InvalidDataException("OCR 高级参数超出支持范围，或上下文无法容纳图像、提示词和生成。");
        foreach (var path in new[] { Server, Model, Projector, Python, Detection, Recognition, PromptFile, TemplateFile, ModelDirectory })
            if (path is null || path.Length > 0 && (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)))
                throw new InvalidDataException("OCR 组件请使用完整本地路径。");
    }

    internal static string Real(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}

public sealed class LocalInvoiceOcr(LocalOcrSettings settings, IOcrImageReader reader, string worker)
    : ILocalInvoiceOcr, IInvoiceCategoryModel, IDisposable
{
    internal const string RulesVersion = "local-ocr-5";
    private LlamaOcr? llama;
    private PaddleOcr? paddle;
    private string? version;
    private bool versionRead;
    private string? prompt;
    private string? gpuIssue, cpuIssue, kieIssue, classificationVersion;
    private byte[]? gpuHash;
    private bool gpuVersionRead;
    private int gpuFailures, cpuFailures;
    private int classificationFailures;
    private WeakReference<byte[]>? preparedSnapshot;
    private OcrPage? preparedPage;
    private readonly List<FileStream> componentSnapshots = [];

    public string? Version(CancellationToken token)
    {
        if (versionRead) return version;
        if (!settings.Enabled) { versionRead = true; return null; }
        try { settings.Validate(); }
        catch (InvalidDataException e)
        {
            gpuIssue = cpuIssue = e.Message;
            versionRead = true;
            return null;
        }

        ClassificationVersion(token);
        try
        {
            using var embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream("Invoice.Core.Ocr.invoice-kie.txt")!;
            prompt = settings.PromptFile.Length == 0 ? new StreamReader(embedded).ReadToEnd() : ReadPrompt(settings.PromptFile);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            kieIssue = e.Message;
        }
        byte[]? cpuHash = Fingerprint(() =>
        {
            var files = new List<string> { settings.Python, worker };
            foreach (var folder in new[] { settings.Detection, settings.Recognition })
            {
                if (!Directory.Exists(folder)) throw new FileNotFoundException("找不到 PP-OCRv6 模型目录。", folder);
                files.Add(Path.Combine(folder, "inference.onnx"));
                files.Add(Path.Combine(folder, "inference.yml"));
                files.AddRange(Directory.EnumerateFiles(folder).Where(path => Path.GetExtension(path) is ".txt" or ".yaml" or ".dict" or ".onnx_data")
                    .Order(StringComparer.OrdinalIgnoreCase));
            }
            files.AddRange(PythonRuntimeFiles(settings.Python));
            return files;
        }, token, out cpuIssue);
        if (gpuHash is not null && cpuHash is not null && kieIssue is null)
        {
            using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(settings));
            fingerprint.AppendData(gpuHash);
            fingerprint.AppendData(cpuHash);
            fingerprint.AppendData(Encoding.UTF8.GetBytes(prompt!));
            version = RulesVersion + "/" + Convert.ToHexString(fingerprint.GetHashAndReset());
        }
        versionRead = true;
        return version;
    }

    public string? ClassificationVersion(CancellationToken token)
    {
        if (gpuVersionRead) return classificationVersion;
        if (!settings.Enabled) return null;
        try { settings.Validate(); }
        catch (InvalidDataException e)
        {
            gpuIssue = e.Message;
            return null;
        }
        gpuHash = Fingerprint(() =>
        {
            var runtime = Path.GetDirectoryName(settings.Server);
            if (string.IsNullOrEmpty(runtime)) throw new FileNotFoundException("尚未配置 llama-server.exe。");
            var files = new List<string> { settings.Server, settings.Model, settings.Projector };
            files.AddRange(Directory.EnumerateFiles(runtime, "*.dll").Order(StringComparer.OrdinalIgnoreCase));
            string driver = Path.Combine(Environment.SystemDirectory, "nvcuda.dll");
            if (File.Exists(driver)) files.Add(driver);
            if (settings.TemplateFile.Length > 0) files.Add(settings.TemplateFile);
            return files;
        }, token, out gpuIssue);
        if (gpuHash is not null)
            classificationVersion = InvoiceClassification.Digest(new
            {
                Components = Convert.ToHexString(gpuHash), InvoiceClassification.PromptVersion,
                settings.Gpu, settings.GpuLayers, settings.ProjectorOnGpu, settings.GpuMemoryMiB,
                settings.Context, settings.Batch, settings.UBatch, settings.ImageTokens, settings.MaxEdge,
                settings.Temperature, settings.TopP, settings.TopK, settings.CpuThreads,
                settings.Rotate, settings.RetryOom, settings.TimeoutSeconds
            });
        gpuVersionRead = true;
        return classificationVersion;
    }

    private byte[]? Fingerprint(Func<List<string>> components, CancellationToken token, out string? issue)
    {
        issue = null;
        var opened = new List<FileStream>();
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            foreach (var path in components().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(path)) throw new FileNotFoundException("缺少 OCR 组件：" + path, path);
                var stream = File.OpenRead(path);
                bool keepOpen = Path.GetExtension(path).ToLowerInvariant() is ".gguf" or ".onnx" or ".onnx_data" or ".dll" or ".pyd" or ".exe";
                if (keepOpen) opened.Add(stream);
                try
                {
                    using var fileHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    int read;
                    while ((read = stream.Read(buffer)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        fileHash.AppendData(buffer, 0, read);
                    }
                    hash.AppendData(Encoding.UTF8.GetBytes(path));
                    hash.AppendData([0]);
                    hash.AppendData(fileHash.GetHashAndReset());
                }
                finally { if (!keepOpen) stream.Dispose(); }
            }
            componentSnapshots.AddRange(opened);
            opened.Clear();
            return hash.GetHashAndReset();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            issue = e.Message;
            return null;
        }
        finally
        {
            foreach (var stream in opened) stream.Dispose();
        }
    }

    private static IEnumerable<string> PythonRuntimeFiles(string executable)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("找不到 PP-OCRv6 运行环境：" + executable);
        string root = Path.GetDirectoryName(executable)!;
        string packages = Path.Combine(root, "Lib", "site-packages");
        if (Directory.Exists(packages))
        {
            yield return executable;
            foreach (var path in LibraryFiles(root)) yield return path;
            yield break;
        }

        string environment = Path.GetDirectoryName(root)!;
        string config = Path.Combine(environment, "pyvenv.cfg");
        packages = Path.Combine(environment, "Lib", "site-packages");
        if (!File.Exists(config) || !Directory.Exists(packages))
            throw new FileNotFoundException("PP-OCRv6 运行环境缺少 Lib\\site-packages 或 pyvenv.cfg：" + executable);
        string? home = File.ReadLines(config).Select(line => line.Split('=', 2))
            .Where(pair => pair.Length == 2 && pair[0].Trim().Equals("home", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair[1].Trim()).FirstOrDefault();
        if (home is null || !Path.IsPathFullyQualified(home) || !Directory.Exists(home))
            throw new InvalidDataException("PP-OCRv6 虚拟环境的基础 Python 路径无效：" + config);
        yield return config;
        yield return Path.Combine(home, "python.exe");
        foreach (var path in LibraryFiles(home)) yield return path;
        foreach (var path in AllFiles(packages)) yield return path;

        static IEnumerable<string> LibraryFiles(string directory) =>
            Directory.EnumerateFiles(directory).Where(path => Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".zip" or ".pth")
                .Concat(AllFiles(Path.Combine(directory, "Lib"))).Concat(AllFiles(Path.Combine(directory, "DLLs")));

        static IEnumerable<string> AllFiles(string directory) => Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Where(path => Path.GetExtension(path).ToLowerInvariant() is not (".pyc" or ".pyo"))
            : [];
    }

    public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token)
    {
        preparedPage = null;
        preparedSnapshot = null;
        OcrPage page;
        try
        {
            page = reader.Read(snapshot, pdf, Math.Clamp(settings.MaxEdge, 1600, 4096), token);
            preparedSnapshot = new(snapshot);
            preparedPage = page;
        }
        catch (MultipleOcrPagesException e) { return Blocked(RecognitionState.LocalDisputed, Cardinality.Multiple, e.Message); }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or NotSupportedException or
            FormatException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return Blocked(RecognitionState.Error, Cardinality.Unknown, "无法准备单页 OCR 输入：" + e.Message);
        }
        if (!settings.Enabled)
            return Blocked(RecognitionState.NeedsOcr, native?.Cardinality ?? Cardinality.Unknown, "本地 OCR 已关闭。");

        Version(token);
        string? primaryIssue = gpuIssue ?? kieIssue;
        if (primaryIssue is not null && cpuIssue is not null)
            return Blocked(RecognitionState.OcrUnavailable, native?.Cardinality ?? Cardinality.Unknown,
                $"Xiaomi-OCR-0：{primaryIssue} PP-OCRv6：{cpuIssue}");
        // Both receive only the same prepared image. Native evidence enters after both finish.
        var gpu = primaryIssue is not null || gpuFailures >= 2
            ? Task.FromResult(OcrProcess.Failed("Xiaomi-OCR-0", "CUDA 未运行", primaryIssue ?? "本批次连续两次运行失败，请检查后重试。"))
            : Timed(() => (llama ??= new(settings)).Read(page, prompt!, token));
        var cpu = cpuIssue is not null || cpuFailures >= 2
            ? Task.FromResult(OcrProcess.Failed("PP-OCRv6", "CPU 未运行", cpuIssue ?? "本批次连续两次运行失败，请检查后重试。"))
            : Timed(() => (paddle ??= new(settings, worker)).Read(page, token));
        try { Task.WhenAll(gpu, cpu).GetAwaiter().GetResult(); }
        finally { if (!settings.ReuseWorkers) ReleaseWorkers(); }
        token.ThrowIfCancellationRequested();
        gpuFailures = gpu.Result.Failed ? gpuFailures + 1 : 0;
        cpuFailures = cpu.Result.Failed ? cpuFailures + 1 : 0;
        var result = OcrFields.Compare(version, page, native, gpu.Result, cpu.Result);
        return primaryIssue is not null || cpuIssue is not null ? result with { State = RecognitionState.OcrUnavailable } : result;

        Recognition Blocked(RecognitionState state, Cardinality cardinality, string issue) =>
            new(state, "本地 OCR", version, cardinality, native?.Fields ?? new(), native?.Evidence ?? [], [issue],
                cardinality == Cardinality.Multiple ? ConfirmedFields.None : native?.Confirmed ??
                    (native?.State == RecognitionState.Native
                        ? ConfirmedFields.Identity | ConfirmedFields.Date | ConfirmedFields.Amount | ConfirmedFields.BuyerTaxId
                        : ConfirmedFields.None),
                new(null, null, null, [issue], native));
    }

    public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings categories,
        CategoryEvidence evidence, CancellationToken token)
    {
        if (ClassificationVersion(token) is null)
            return new(null, null, gpuIssue ?? "本地 Xiaomi-OCR 已关闭或不可用。");
        if (classificationFailures >= 2)
            return new(null, null, "本批次 Xiaomi 分类连续两次失败，可单独重新分类。");
        var clock = Stopwatch.StartNew();
        try
        {
            var page = preparedSnapshot?.TryGetTarget(out var original) == true && ReferenceEquals(original, snapshot)
                ? preparedPage! : reader.Read(snapshot, pdf, settings.MaxEdge, token);
            var prediction = (llama ??= new(settings)).Classify(page, categories, evidence, token).GetAwaiter().GetResult();
            // Invalid model JSON is per-invoice. Suspend only after repeated process or transport failures.
            classificationFailures = prediction.RuntimeFailure ? classificationFailures + 1 : 0;
            return prediction with { ElapsedMs = clock.ElapsedMilliseconds };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or NotSupportedException or
            FormatException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return new(null, null, "无法准备分类输入：" + e.Message, clock.ElapsedMilliseconds);
        }
        finally
        {
            preparedPage = null;
            preparedSnapshot = null;
            if (!settings.ReuseWorkers) ReleaseWorkers();
        }
    }

    private static string ReadPrompt(string path)
    {
        if (new FileInfo(path).Length > 16 * 1024) throw new InvalidDataException("KIE 提示词超过 16 KiB。");
        var text = File.ReadAllText(path);
        return string.IsNullOrWhiteSpace(text) ? throw new InvalidDataException("KIE 提示词为空。") : text;
    }

    private static async Task<OcrReading> Timed(Func<Task<OcrReading>> recognize)
    {
        var clock = Stopwatch.StartNew();
        var reading = await recognize().ConfigureAwait(false);
        return reading with { ElapsedMs = clock.ElapsedMilliseconds };
    }

    public void Dispose()
    {
        try { ReleaseWorkers(); }
        finally
        {
            foreach (var stream in componentSnapshots) stream.Dispose();
            componentSnapshots.Clear();
        }
    }

    private void ReleaseWorkers()
    {
        try { llama?.Dispose(); }
        finally
        {
            llama = null;
            try { paddle?.Dispose(); }
            finally { paddle = null; }
        }
    }
}
