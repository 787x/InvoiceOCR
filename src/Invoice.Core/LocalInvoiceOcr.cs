using System.Collections;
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
    int Gpu = -1, int GpuLayers = -1, bool ProjectorOnGpu = false, int GpuMemoryMiB = 0,
    int Context = 4096, int Batch = 256, int UBatch = 128, int ImageTokens = 1024, int MaxEdge = 2560,
    double Temperature = 0, double TopP = 1, int TopK = 40, int MaxTokens = 384,
    int TimeoutSeconds = 180, bool RetryOom = true, int CpuThreads = 0, int DetectionSide = 2048,
    double DetectionThreshold = .3, double BoxThreshold = .6, double Unclip = 1.5, double MinimumScore = .85,
    int Rotate = 0, int CpuRecognitionBatch = 4, bool ReuseWorkers = true, string ModelDirectory = "",
    int StartupTimeoutSeconds = 180, int PrimaryThreads = -1, string FlashAttention = "",
    int ImageMinTokens = 0, bool ParallelEngines = false, string ModelMode = "", string Device = "", int RetryMaxTokens = 0,
    string CacheTypeK = "", string CacheTypeV = "", bool AutoRotate = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ModelResolutionIssue { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? VerificationResolutionIssue { get; init; }

    public void Validate()
    {
        if (!Enabled) return;
        Require(Gpu >= -1, "GPU 编号须为 -1（自动）或非负整数。");
        Require(GpuLayers >= -2, "GPU 层数须为 -2（全部）、-1（自动）或非负整数。");
        Require(GpuMemoryMiB >= 0, "CUDA 参考目标须为非负 MiB，0 表示不设置。");
        Require(Context >= 0 && Batch >= 0 && UBatch >= 0 &&
            (Batch == 0 || UBatch == 0 || UBatch <= Batch), "上下文、Batch 和 UBatch 须为非负整数；手动 UBatch 不能大于手动 Batch。");
        Require(ImageMinTokens >= 0 && ImageTokens >= 0 && (ImageTokens == 0 || ImageMinTokens <= ImageTokens),
            "视觉 token 须为非负整数，手动下限不能大于手动上限。");
        Require(MaxTokens == -1 || MaxTokens > 0, "生成 token 须为正整数或 -1（由推理框架控制）。");
        Require(RetryMaxTokens == 0 || MaxTokens > 0 && RetryMaxTokens > MaxTokens, "截断重试的 token 须大于首次预算，0 为关闭。");
        Require(MaxEdge > 0 && DetectionSide > 0, "图像输入和检测长边须为正整数。");
        Require(TimeoutSeconds is >= 0 and <= (int)(uint.MaxValue / 1000 - 1) &&
            StartupTimeoutSeconds is >= 0 and <= (int)(uint.MaxValue / 1000 - 1), "超时须在 .NET 计时器范围内（最多 4,294,966 秒）；0 表示不设应用层计时器。");
        Require(CpuThreads >= 0 && PrimaryThreads >= -1 && CpuRecognitionBatch > 0,
            "CPU 线程须为非负整数（0 为自动），文本识别批大小须为正整数。");
        Require(Rotate % 90 == 0, "额外旋转角度须为 90 度的整数倍。");
        Require(double.IsFinite(Temperature) && Temperature >= 0 && TopP is >= 0 and <= 1,
            "Temperature 须为有限的非负数，Top P 须在 0 至 1 之间。");
        Require(MinimumScore is > 0 and <= 1 && DetectionThreshold is >= 0 and <= 1 &&
            BoxThreshold is >= 0 and <= 1 && double.IsFinite(Unclip) && Unclip > 0,
            "检测阈值须在 0 至 1 之间，证据置信度须大于 0 且不超过 1，扩展比例须为有限正数。");
        Require(CacheTypeK is not null && CacheTypeV is not null &&
            new[] { CacheTypeK, CacheTypeV }.All(t => t.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')),
            "KV Cache 类型应为后端支持的类型名，留空用框架默认。");
        Require(FlashAttention is "" or "auto" or "on" or "off", "Flash Attention 须为默认、auto、on 或 off。");
        Require(ModelMode is "" or "built-in" or "suite" or "expert", "未知的模型配置方式。");
        Require(!string.IsNullOrWhiteSpace(Variant) && Variant.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
            "PP-OCRv6 规格应为本地模型名称中的规格标识。");
        Require(GpuLayers != 0 || !ProjectorOnGpu && Gpu == -1 && string.IsNullOrEmpty(Device),
            "纯 CPU 模式须使用自动设备和 CPU 视觉投影。");
        Require(!string.Equals(Device, "none", StringComparison.OrdinalIgnoreCase),
            "纯 CPU 请通过卸载模式选择。");
        Require(!ProjectorOnGpu || Device is not null && !Device.Contains(','),
            "GPU 视觉投影需要单个设备，或由后端自动选择。");
        Require(Device is not null && (Device.Length == 0 || Gpu == -1), "请从设备列表选择或填写旧 GPU 编号，二者只能指定一项。");
        foreach (var path in new[] { Server, Model, Projector, Python, Detection, Recognition, PromptFile, TemplateFile, ModelDirectory })
            Require(path is not null && !path.Any(char.IsControl), "OCR 路径包含无效字符。");

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }
    }

    internal static string Real(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}

public sealed class LocalInvoiceOcr(LocalOcrSettings settings, IOcrImageReader reader, string worker)
    : ILocalInvoiceOcr, IInvoiceCategoryModel, IDisposable
{
    internal const string RulesVersion = "local-ocr-7";
    private LlamaOcr? llama;
    private PaddleOcr? paddle;
    private string? version;
    private bool versionRead;
    private string? prompt;
    private string? gpuIssue, cpuIssue, kieIssue, classificationVersion;
    private byte[]? gpuHash, cpuHash;
    private bool gpuVersionRead, cpuVersionRead, promptRead;
    private WeakReference<byte[]>? preparedSnapshot;
    private OcrPage? preparedPage;
    private int? preparedRotation;
    public bool SupportsPageSequences => true;
    private readonly List<FileStream> componentSnapshots = [];

    public static async Task<string> ProbeServer(LocalOcrSettings settings, CancellationToken token)
    {
        var help = await OcrProcess.Probe(settings.Server, ["--help"], settings.StartupTimeoutSeconds, token, LlamaOcr.IsolateServerEnvironment).ConfigureAwait(false);
        var runtimeVersion = await OcrProcess.Probe(settings.Server, ["--version"], settings.StartupTimeoutSeconds, token, LlamaOcr.IsolateServerEnvironment).ConfigureAwait(false);
        var devices = await OcrProcess.Probe(settings.Server, ["--list-devices"], settings.StartupTimeoutSeconds, token, LlamaOcr.IsolateServerEnvironment).ConfigureAwait(false);
        var required = LlamaOcr.ServerArguments(settings, 1).Where(arg => arg.StartsWith("--", StringComparison.Ordinal));
        var missing = required.Where(arg => !help.Contains(arg, StringComparison.Ordinal)).ToArray();
        return runtimeVersion + "\n" + devices + (missing.Length == 0 ? "" : "\n当前设置需要后端支持：" + string.Join("、", missing));
    }

    public static Task<string> ProbePython(LocalOcrSettings settings, string workerFile, CancellationToken token) =>
        OcrProcess.Probe(settings.Python, ["-I", "-B", "-u", workerFile, "--probe"], settings.StartupTimeoutSeconds, token);

    public Recognition TestImage(byte[] snapshot, bool pdf, bool mainOnly, bool verificationOnly, CancellationToken token)
    {
        if (!mainOnly && !verificationOnly) return Recognize(snapshot, pdf, null, Version(token) ?? "", token);
        if (mainOnly == verificationOnly) throw new ArgumentException("请选择一个测试引擎。");
        settings.Validate();
        if (mainOnly) PreparePrimary(token);
        else PrepareVerification(token);
        string? issue = mainOnly ? gpuIssue ?? kieIssue : cpuIssue;
        var checksum = mainOnly ? gpuHash : cpuHash;
        string version = checksum is null ? "不可用" : RulesVersion + "/" + Convert.ToHexString(checksum);
        if (mainOnly && prompt is not null) version += "/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)));

        return ReadPages(snapshot, pdf, null, version, token, (page, _, preparation) =>
        {
            OcrReading? main = null, verification = null;
            try
            {
                if (mainOnly) main = ReadPrimary(page, token).GetAwaiter().GetResult();
                else verification = ReadVerification(page, token).GetAwaiter().GetResult();
            }
            finally { if (!settings.ReuseWorkers || token.IsCancellationRequested) ReleaseWorkers(); }
            var geometry = new OcrGeometry(page.Page, page.Width, page.Height, page.SourceWidth, page.SourceHeight,
                page.Orientation, page.ExtraRotation, page.PdfBounds, page.PdfRotation);
            var reading = main ?? verification!;
            var state = issue is not null ? RecognitionState.OcrUnavailable :
                reading.Failed ? RecognitionState.OcrFailed : RecognitionState.LocalDisputed;
            return new(state, "单引擎测试", version, Cardinality.Unknown, new(), [],
                ["单引擎结果仅供诊断，包含实际加载、推理与字段候选。"], ConfirmedFields.None,
                new(geometry, main, verification, [], null, PreparationMs: preparation));
        }, keepPrepared: false);
    }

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

        PreparePrimary(token);
        PrepareVerification(token);
        if (gpuHash is not null && cpuHash is not null && kieIssue is null)
        {
            using var fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(settings with
            {
                GpuMemoryMiB = 0, StartupTimeoutSeconds = 0, TimeoutSeconds = 0, ReuseWorkers = true, ParallelEngines = false
            }));
            fingerprint.AppendData(gpuHash);
            fingerprint.AppendData(JsonSerializer.SerializeToUtf8Bytes(RuntimeEnvironment()));
            fingerprint.AppendData(cpuHash);
            fingerprint.AppendData(Encoding.UTF8.GetBytes(prompt!));
            version = RulesVersion + "/" + Convert.ToHexString(fingerprint.GetHashAndReset());
        }
        versionRead = true;
        return version;
    }

    private void PreparePrimary(CancellationToken token)
    {
        ClassificationVersion(token);
        if (promptRead || gpuIssue is not null) return;
        try
        {
            prompt = LoadPrompt();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            kieIssue = e.Message;
        }
        promptRead = true;
    }

    private void PrepareVerification(CancellationToken token)
    {
        if (cpuVersionRead) return;
        cpuHash = Fingerprint(() =>
        {
            if (settings.VerificationResolutionIssue is { } issue) throw new InvalidDataException(issue);
            var files = new List<string> { settings.Python, worker };
            foreach (var folder in new[] { settings.Detection, settings.Recognition })
            {
                if (!Directory.Exists(folder)) throw new FileNotFoundException("找不到 PP-OCRv6 模型目录。", folder);
                files.Add(Path.Combine(folder, "inference.onnx"));
                files.Add(Path.Combine(folder, "inference.yml"));
                files.AddRange(Directory.EnumerateFiles(folder).Where(path => Path.GetExtension(path) is ".txt" or ".yaml" or ".dict" or ".onnx_data")
                    .Order(StringComparer.OrdinalIgnoreCase));
            }
            files.AddRange(PythonRuntimeFiles(settings.Python, settings.StartupTimeoutSeconds, token));
            return files;
        }, token, out cpuIssue);
        cpuVersionRead = true;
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
            if (settings.ModelResolutionIssue is { } issue) throw new InvalidDataException(issue);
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
                RuntimeEnvironment = RuntimeEnvironment(),
                settings.Gpu, settings.Device, settings.GpuLayers, settings.ProjectorOnGpu, settings.FlashAttention, settings.CacheTypeK, settings.CacheTypeV,
                settings.Context, settings.Batch, settings.UBatch, settings.ImageTokens, settings.MaxEdge,
                settings.Temperature, settings.TopP, settings.TopK, PrimaryThreads = settings.PrimaryThreads < 0 ? settings.CpuThreads : settings.PrimaryThreads, settings.ImageMinTokens,
                settings.Rotate, settings.RetryOom
            });
        gpuVersionRead = true;
        return classificationVersion;
    }

    private static string[] RuntimeEnvironment() => Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
        .Where(entry => entry.Key is string name &&
            (name.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("GGML_", StringComparison.OrdinalIgnoreCase) ||
             name.StartsWith("CUDA_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("MTMD_", StringComparison.OrdinalIgnoreCase)) &&
            !LlamaOcr.IsolatedVariables.Contains(name, StringComparer.OrdinalIgnoreCase))
        .Select(entry => $"{entry.Key}={entry.Value}").Order(StringComparer.Ordinal).ToArray();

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
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            issue = e.Message;
            return null;
        }
        finally
        {
            foreach (var stream in opened) stream.Dispose();
        }
    }

    private static IEnumerable<string> PythonRuntimeFiles(string executable, int seconds, CancellationToken token)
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
        {
            string response;
            try
            {
                response = OcrProcess.Probe(executable, ["-I", "-B", "-c",
                    "import json, sysconfig; print(json.dumps(sysconfig.get_paths()))"], seconds, token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new IOException("Python 运行环境探测超时。"); }
            catch (System.ComponentModel.Win32Exception e) { throw new IOException("无法启动自定义 Python。", e); }
            using var paths = JsonDocument.Parse(response.Split('\n', 2)[0]);
            yield return executable;
            foreach (var directory in paths.RootElement.EnumerateObject().Where(p => p.Name is "stdlib" or "platstdlib" or "purelib" or "platlib")
                .Select(p => p.Value.GetString()!).Distinct(StringComparer.OrdinalIgnoreCase))
                foreach (string path in AllFiles(directory)) yield return path;
            yield break;
        }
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

    public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token) =>
        Recognize(snapshot, pdf, native, version, null, token);

    public Recognition Recognize(byte[] snapshot, bool pdf, Recognition? native, string version, int? rotation, CancellationToken token)
    {
        preparedRotation = rotation;
        preparedPage = null;
        preparedSnapshot = null;
        Version(token);
        return ReadPages(snapshot, pdf, native, version, token,
            (page, source, time) => ReadPrepared(page, source, version, time, token), keepPrepared: true, rotation);
    }

    private Recognition ReadPages(byte[] snapshot, bool pdf, Recognition? native, string version, CancellationToken token,
        Func<OcrPage, Recognition?, long, Recognition> recognize, bool keepPrepared, int? rotation = null)
    {
        if (!settings.Enabled)
            return Blocked(RecognitionState.NeedsOcr, native?.Cardinality ?? Cardinality.Unknown, "本地 OCR 已关闭。", native);
        var input = rotation is int degrees ? reader.WithRotation(degrees) : reader;
        var clock = Stopwatch.StartNew();
        OcrPage first;
        try { first = input.ReadPage(snapshot, pdf, settings.MaxEdge, 0, token); }
        catch (MultipleOcrPagesException e) { return Blocked(RecognitionState.LocalDisputed, Cardinality.Multiple, e.Message, native); }
        catch (Exception e) when (IsImageError(e))
        {
            return Blocked(RecognitionState.Error, native?.Cardinality ?? Cardinality.Unknown, "无法准备 OCR 图像：" + e.Message, native);
        }
        if (first.PageCount == 1) return ReadAndOrient(first, native, clock.ElapsedMilliseconds, keepPrepared);

        var pages = new List<OcrPageResult>();
        pages.Add(new(first.Page, ReadAndOrient(first, null, clock.ElapsedMilliseconds, retain: false)));
        for (int index = 1; index < first.PageCount; index++)
        {
            token.ThrowIfCancellationRequested();
            clock.Restart();
            OcrPage page;
            try { page = input.ReadPage(snapshot, pdf, settings.MaxEdge, index, token); }
            catch (Exception e) when (IsImageError(e))
            {
                pages.Add(new(index + 1, Blocked(RecognitionState.Error, Cardinality.Unknown, "无法准备此页：" + e.Message, null)));
                continue;
            }
            pages.Add(new(page.Page, ReadAndOrient(page, null, clock.ElapsedMilliseconds, retain: false)));
        }
        var container = Blocked(RecognitionState.LocalDisputed, Cardinality.Multiple,
            $"已分别识别 {pages.Count} 页/帧。请按来源页查看结果，原文件应先拆分再进行导出或改名。", native);
        return container with { Local = container.Local! with { Pages = [.. pages] } };

        Recognition ReadAndOrient(OcrPage page, Recognition? nativePage, long preparation, bool retain)
        {
            var result = recognize(page, nativePage, preparation);
            OcrPage usedPage = page;
            int? usedRotation = rotation;
            if (keepPrepared && settings.AutoRotate && rotation is null && !result.IsTrusted &&
                result.Cardinality == Cardinality.Unknown && Completed(result.Local?.Xiaomi) && Completed(result.Local?.Paddle) &&
                (result.Local?.Xiaomi?.Fields.InvoiceNumber is null || result.Local?.Paddle?.Fields.InvoiceNumber is null))
            {
                foreach (int offset in new[] { 90, 180, 270 })
                {
                    token.ThrowIfCancellationRequested();
                    int angle = (page.ExtraRotation + offset) % 360;
                    var turnClock = Stopwatch.StartNew();
                    OcrPage turned;
                    try { turned = reader.WithRotation(angle).ReadPage(snapshot, pdf, settings.MaxEdge, page.Page - 1, token); }
                    catch (Exception e) when (IsImageError(e)) { break; }
                    var candidate = recognize(turned, nativePage, turnClock.ElapsedMilliseconds);
                    if (!candidate.IsTrusted) continue;
                    usedPage = turned;
                    usedRotation = angle;
                    result = candidate with { Local = candidate.Local! with { ContentRotation = angle } };
                    break;
                }
            }
            if (retain)
            {
                preparedSnapshot = new(snapshot);
                preparedPage = usedPage;
                preparedRotation = usedRotation;
            }
            return result;

            static bool Completed(OcrReading? reading) => reading is { Execution: not null } &&
                (!reading.Failed || reading.Execution.FinishReason == "stop");
        }

        Recognition Blocked(RecognitionState state, Cardinality cardinality, string issue, Recognition? source) =>
            new(state, "本地 OCR", version, cardinality, source?.Fields ?? new(), source?.Evidence ?? [], [issue],
                cardinality == Cardinality.Multiple ? ConfirmedFields.None : source?.Confirmed ?? ConfirmedFields.None,
                new(null, null, null, [issue], source));
    }

    public static bool IsImageError(Exception e) => e is IOException or InvalidDataException or ArgumentException or
        NotSupportedException or FormatException or InvalidOperationException or UnauthorizedAccessException or
        System.Runtime.InteropServices.COMException;

    private Task<OcrReading> ReadPrimary(OcrPage page, CancellationToken token) => (gpuIssue ?? kieIssue) is { } issue
        ? Task.FromResult(OcrProcess.Failed("Xiaomi-OCR-0", "未运行", issue))
        : Timed(() => (llama ??= new(settings)).Read(page, prompt!, token));

    private Task<OcrReading> ReadVerification(OcrPage page, CancellationToken token) => cpuIssue is not null
        ? Task.FromResult(OcrProcess.Failed("PP-OCRv6", "CPU 未运行", cpuIssue))
        : Timed(() => (paddle ??= new(settings, worker)).Read(page, token));

    private Recognition ReadPrepared(OcrPage page, Recognition? native, string version, long preparationMs, CancellationToken token)
    {
        string? primaryIssue = gpuIssue ?? kieIssue;
        // Each engine receives only the prepared image; native evidence is applied after both return.
        var gpu = ReadPrimary(page, token);
        Task<OcrReading> cpu;
        try
        {
            if (!settings.ParallelEngines) gpu.GetAwaiter().GetResult();
            cpu = ReadVerification(page, token);
            Task.WhenAll(gpu, cpu).GetAwaiter().GetResult();
        }
        finally { if (!settings.ReuseWorkers || token.IsCancellationRequested) ReleaseWorkers(); }
        token.ThrowIfCancellationRequested();
        var result = OcrFields.Compare(version, page, native, gpu.Result, cpu.Result);
        return result with
        {
            State = primaryIssue is not null || cpuIssue is not null ? RecognitionState.OcrUnavailable : result.State,
            Local = result.Local! with { PreparationMs = preparationMs }, OcrRulesVersion = RulesVersion
        };
    }

    public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings categories,
        CategoryEvidence evidence, CancellationToken token) => Classify(snapshot, pdf, categories, evidence, null, token);

    public CategoryPrediction Classify(byte[] snapshot, bool pdf, ClassificationSettings categories,
        CategoryEvidence evidence, int? rotation, CancellationToken token)
    {
        if (ClassificationVersion(token) is null)
            return new(null, null, gpuIssue ?? "本地 Xiaomi-OCR 已关闭或不可用。");
        var clock = Stopwatch.StartNew();
        try
        {
            var input = rotation is int degrees ? reader.WithRotation(degrees) : reader;
            var page = rotation == preparedRotation &&
                preparedSnapshot?.TryGetTarget(out var original) == true && ReferenceEquals(original, snapshot)
                ? preparedPage! : input.Read(snapshot, pdf, settings.MaxEdge, token);
            var prediction = (llama ??= new(settings)).Classify(page, categories, evidence, token).GetAwaiter().GetResult();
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

    public static string DefaultPrompt()
    {
        using var embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream("Invoice.Core.Ocr.invoice-kie.txt")!;
        using var content = new StreamReader(embedded);
        return content.ReadToEnd();
    }

    private string LoadPrompt() => settings.PromptFile.Length == 0 ? DefaultPrompt() : ReadPrompt(settings.PromptFile) +
        "\n\n" + DefaultPrompt();

    private static string ReadPrompt(string path)
    {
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
