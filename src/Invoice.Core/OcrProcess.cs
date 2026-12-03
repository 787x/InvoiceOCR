using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;

namespace Invoice.Core;

internal sealed class OcrProcess : IDisposable
{
    private readonly Queue<(long Line, string Text)> log = new();
    private long logLines;
    private readonly object logGate = new();
    private readonly HashSet<string> deviceLog = new(StringComparer.Ordinal);
    private SafeFileHandle? job;
    public Process Process { get; }
    public string Log { get { lock (logGate) return string.Join("\n", deviceLog.Concat(log.Select(entry => entry.Text))); } }

    internal long LogLines { get { lock (logGate) return logLines; } }
    internal string LogSince(long line)
    {
        lock (logGate) return string.Join("\n", log.Where(entry => entry.Line > line).Select(entry => entry.Text));
    }

    public OcrProcess(string executable, IEnumerable<string> args, bool pipe, Action<ProcessStartInfo> configure)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = pipe, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        configure(info);
        Process = new Process { StartInfo = info };
        Process.ErrorDataReceived += (_, e) => Record(e.Data);
        if (!pipe) Process.OutputDataReceived += (_, e) => Record(e.Data);
        try
        {
            if (!Process.Start()) throw new IOException("无法启动 OCR 进程。");
            if (OperatingSystem.IsWindows()) job = OwnProcess(Process);
            Process.BeginErrorReadLine();
            if (!pipe) Process.BeginOutputReadLine();
        }
        catch { Dispose(); throw; }
    }

    private void Record(string? line)
    {
        if (line is null) return;
        lock (logGate)
        {
            if (deviceLog.Count < 32 && (line.Contains("offloaded ") || line.Contains("using device ") ||
                line.Contains("CLIP using") || line.Contains("load_hparams: model size:") ||
                line.Contains("llama_context: n_ctx ") || line.Contains("llama_context: n_batch ") ||
                line.Contains("llama_context: n_ubatch ") ||
                line.Contains("CUDA") && line.Contains("buffer size"))) deviceLog.Add(line);
            while (log.Count >= 200) log.Dequeue();
            log.Enqueue((++logLines, line.Length > 2048 ? line[..2048] : line));
        }
    }

    public void Dispose()
    {
        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit(1500);
            }
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) when (Process.HasExited) { }
        finally { job?.Dispose(); Process.Dispose(); }
    }

    private static SafeFileHandle OwnProcess(Process child)
    {
        var handle = CreateJobObject(nint.Zero, null);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var limits = new JobLimits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<JobLimits>()) ||
                !AssignProcessToJobObject(handle, child.SafeHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法建立 OCR 进程退出保护。");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, ProcessPeak, JobPeak;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle child);

    internal static async Task<string> Probe(string executable, string[] args, int seconds, CancellationToken token,
        Action<ProcessStartInfo>? configure = null)
    {
        using var deadline = Deadline(seconds, token);
        using var process = new OcrProcess(executable, args, true, configure ?? (_ => { }));
        process.Process.StandardInput.Close();
        var output = await process.Process.StandardOutput.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
        await process.Process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        string log = process.Log;
        if (process.Process.ExitCode != 0) throw new IOException($"运行环境探测失败（退出码 {process.Process.ExitCode}）。\n{log}");
        return string.Join("\n", new[] { output.Trim(), log }.Where(value => value.Length != 0));
    }

    internal static long? ReadPeakWorkingSet(Process process)
    {
        try { return process.PeakWorkingSet64; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return null; }
    }

    internal static double? ReadCpuTime(Process process)
    {
        try { return process.TotalProcessorTime.TotalMilliseconds; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return null; }
    }

    internal static CancellationTokenSource Deadline(int seconds, CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (seconds > 0) deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        return deadline;
    }

    public static OcrReading Failed(string model, string device, string reason, string raw = "") =>
        new(model, device, new(), Cardinality.Unknown, raw, [reason], [], [], true);
}

internal sealed class PaddleOcr(LocalOcrSettings settings, string worker) : IDisposable
{
    private const int ResponseLimit = 64 * 1024 * 1024; // Bound untrusted pipe messages before JSON allocation.
    private OcrProcess? process;

    public async Task<OcrReading> Read(OcrPage page, CancellationToken token)
    {
        bool starting = true;
        long? startupMs = null;
        string raw = "";
        OcrReading? initial = null;
        try
        {
            if (process is null || process.Process.HasExited)
            {
                Dispose();
                using var startup = OcrProcess.Deadline(settings.StartupTimeoutSeconds, token);
                var clock = Stopwatch.StartNew();
                var bytecode = Path.Combine(Path.GetTempPath(), "InvoiceDesk-ocr-" + Guid.NewGuid().ToString("N"));
                process = new(settings.Python, ["-I", "-B", "-X", "pycache_prefix=" + bytecode, "-u", worker, settings.Detection, settings.Recognition,
                    $"PP-OCRv6_{settings.Variant}_det", $"PP-OCRv6_{settings.Variant}_rec",
                    settings.CpuThreads.ToString(), settings.DetectionSide.ToString(), LocalOcrSettings.Real(settings.DetectionThreshold),
                    LocalOcrSettings.Real(settings.BoxThreshold), LocalOcrSettings.Real(settings.Unclip),
                    settings.CpuRecognitionBatch.ToString()], true, _ => { });
                using var ready = await Receive(startup.Token).ConfigureAwait(false);
                if (ready.RootElement.GetProperty("ready").GetString() != "CPUExecutionProvider")
                    throw new InvalidDataException("未确认 CPU 执行提供程序。");
                startupMs = clock.ElapsedMilliseconds;
            }
            starting = false;
            using var deadline = OcrProcess.Deadline(settings.TimeoutSeconds, token);
            var ct = deadline.Token;
            var inference = Stopwatch.StartNew();
            string png = Convert.ToBase64String(page.Png);
            using var result = await Exchange(png, ct).ConfigureAwait(false);
            raw = result.RootElement.GetRawText();
            var blocks = ReadBlocks(result, page);
            var cpu = new OcrExecution("CPU / ONNX Runtime", ProcessId: process.Process.Id, Context: settings.DetectionSide, Batch: settings.CpuRecognitionBatch,
                RuntimePath: settings.Python, ModelPaths: [settings.Detection, settings.Recognition],
                StartupMs: startupMs, InferenceMs: inference.ElapsedMilliseconds, ProcessCpuTimeMs: OcrProcess.ReadCpuTime(process.Process));
            initial = OcrFields.Paddle(blocks, raw, settings.MinimumScore) with { PeakWorkingSetBytes = PeakWorkingSet(result), Execution = cpu };
            if (initial.Cardinality == Cardinality.Multiple || initial.Fields.InvoiceNumber is null ||
                initial.Fields.InvoiceDate is null || initial.Fields.TotalAmount is null || blocks.Any(OcrFields.ContainsPaddleTitle))
                return initial;

            using var header = await Exchange("header:" + png, ct).ConfigureAwait(false);
            var enhanced = ReadBlocks(header, page).Where(b => OcrFields.IsEnhancedTitle(b, settings.MinimumScore))
                .Select(b => b with { EnhancedHeader = true }).ToArray();
            var combined = $"{{\"page\":{raw},\"header\":{header.RootElement.GetRawText()}}}";
            return OcrFields.Paddle([.. blocks, .. enhanced], combined, settings.MinimumScore) with
            { PeakWorkingSetBytes = PeakWorkingSet(header) ?? initial.PeakWorkingSetBytes, Execution = cpu with { InferenceMs = inference.ElapsedMilliseconds, ProcessCpuTimeMs = OcrProcess.ReadCpuTime(process.Process) } };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or InvalidOperationException or
            KeyNotFoundException or Win32Exception or OperationCanceledException)
        {
            if (starting || e is not WorkerReplyException) Dispose();
            token.ThrowIfCancellationRequested();
            string reason = e is OperationCanceledException ? (starting ? "PP-OCRv6 启动超时。" : "PP-OCRv6 推理超时。") : e.Message;
            return initial is null ? OcrProcess.Failed("PP-OCRv6", "CPU 未完成", reason, raw) :
                HeaderFailure(initial, reason);
        }
    }

    internal static OcrReading HeaderFailure(OcrReading initial, string reason) =>
        initial with { Failed = true, Issues = [.. initial.Issues, "票头补读未完成。" + reason] };

    private async Task<JsonDocument> Exchange(string input, CancellationToken token)
    {
        var writer = process!.Process.StandardInput;
        await writer.WriteLineAsync(input.AsMemory(), token).ConfigureAwait(false);
        await writer.FlushAsync(token).ConfigureAwait(false);
        return await Receive(token).ConfigureAwait(false);
    }

    internal static OcrBlock[] ReadBlocks(JsonDocument result, OcrPage page)
    {
        var blocks = new List<OcrBlock>();
        foreach (var item in result.RootElement.GetProperty("blocks").EnumerateArray())
        {
            OcrBlock? block;
            try { block = item.Deserialize<OcrBlock>(); }
            catch (JsonException) { continue; }
            if (block?.Text is null || !double.IsFinite(block.Score) || block.Score is < 0 or > 1 ||
                block.Polygon is not { Length: 4 } ||
                block.Polygon.Any(p => p is null || p.X < 0 || p.Y < 0 || p.X > page.Width || p.Y > page.Height))
                continue;
            blocks.Add(block);
        }
        return [.. blocks];
    }

    private static long? PeakWorkingSet(JsonDocument result) =>
        result.RootElement.TryGetProperty("peakWorkingSetBytes", out var memory) &&
        memory.ValueKind == JsonValueKind.Number && memory.TryGetInt64(out long bytes) ? bytes : null;

    private async Task<JsonDocument> Receive(CancellationToken token)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        while (true)
        {
            int count = await process!.Process.StandardOutput.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) throw new IOException("PP-OCRv6 进程已退出。" + process.Log);
            if (line.Length + count > ResponseLimit) throw new InvalidDataException("PP-OCRv6 响应超过上限。");
            int end = Array.IndexOf(buffer, '\n', 0, count);
            if (end < 0) { line.Append(buffer, 0, count); continue; }
            if (end != count - 1) throw new InvalidDataException("PP-OCRv6 返回了额外的消息。");
            line.Append(buffer, 0, end);
            var response = JsonDocument.Parse(line.ToString(), new() { MaxDepth = 12 });
            if (!response.RootElement.TryGetProperty("error", out var error)) return response;
            using (response) throw new WorkerReplyException(error.GetString());
        }
    }

    private sealed class WorkerReplyException(string? message) : IOException(message);

    public void Dispose() { process?.Dispose(); process = null; }
}

internal sealed partial class LlamaOcr(LocalOcrSettings settings, Func<string[], OcrProcess>? testServer = null) : IDisposable
{
    private const string ModelName = "Xiaomi-OCR-0";
    private OcrProcess? process;
    private HttpClient? http;
    private string device = "设备未确认";
    private int? retryLayers;
    private bool retryCpuProjector;
    private string? retryReason;
    private bool visionCuda;
    private OcrExecution? execution;

    public Task<OcrReading> Read(OcrPage page, string prompt, CancellationToken token) =>
        Request(page, prompt, OcrFields.Schema, settings.MaxTokens,
            (raw, complete, run, measured) => OcrFields.Xiaomi(raw, device + measured, complete) with
            {
                PeakWorkingSetBytes = OcrProcess.ReadPeakWorkingSet(process!.Process),
                Execution = run
            },
            (reason, raw, run, executionDevice) => OcrProcess.Failed(ModelName, executionDevice, reason, raw) with
            {
                Execution = run
            }, token, settings.RetryMaxTokens);

    internal async Task<CategoryPrediction> Classify(OcrPage page, ClassificationSettings categories, CategoryEvidence evidence, CancellationToken token)
    {
        int items = InvoiceClassification.ItemEvidenceCount(evidence);
        string prompt = InvoiceClassification.Prompt(categories, evidence);
        if (items > 24 || Encoding.UTF8.GetByteCount(prompt) > 12_288)
            return new(null, null, "分类条件和项目明细过长，无法完整提交给模型，请精简分类设置或人工确认。");
        return await Request(page, prompt, InvoiceClassification.Schema(categories, items, evidence), 256,
            (raw, complete, run, _) => InvoiceClassification.Parse(raw, complete, categories, items) with { Execution = run },
            (reason, raw, run, _) => raw.Contains("exceed_context_size", StringComparison.OrdinalIgnoreCase) ||
                reason.Contains("context size", StringComparison.OrdinalIgnoreCase)
                ? new CategoryPrediction(null, null, "当前模型上下文无法容纳发票和完整分类条件，请精简分类设置或人工确认。", Execution: run)
                : new CategoryPrediction(null, null, reason, Execution: run, RuntimeFailure: true), token)
            .ConfigureAwait(false);
    }

    private async Task<T> Request<T>(OcrPage page, string instruction, object schema, int maxTokens,
        Func<string, bool, OcrExecution, string, T> parse, Func<string, string, OcrExecution?, string, T> failed,
        CancellationToken token, int retryMaxTokens = 0)
    {
        var earlier = new List<int>(1);
        int originalTokens = maxTokens;
        long? startupMs = null;
        long inferenceMs = 0;
        bool retriedMemory = false, retriedLength = false;
        var previousPlacement = (retryLayers, retryCpuProjector, retryReason);
        while (true)
        {
            bool starting = true;
            long lastLine = 0;
            string raw = "";
            BackendError? backendError = null;
            try
            {
                if (process is null || process.Process.HasExited)
                {
                    using var startup = OcrProcess.Deadline(settings.StartupTimeoutSeconds, token);
                    var clock = Stopwatch.StartNew();
                    await Start(startup.Token).ConfigureAwait(false);
                    startupMs = (startupMs ?? 0) + clock.ElapsedMilliseconds;
                }
                lastLine = process!.LogLines;
                starting = false;
                using var deadline = OcrProcess.Deadline(settings.TimeoutSeconds, token);
                var ct = deadline.Token;
                var inference = Stopwatch.StartNew();
                using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
                {
                    Content = JsonContent.Create(new
                    {
                        model = ModelName,
                        response_format = new { type = "json_object", schema },
                        temperature = settings.Temperature, top_p = settings.TopP, top_k = settings.TopK,
                        max_tokens = maxTokens,
                        messages = new[] { new { role = "user", content = new object[]
                        {
                            new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(page.Png) } },
                            new { type = "text", text = instruction }
                        } } }
                    })
                };
                using var response = await http!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var data = new MemoryStream();
                var buffer = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                {
                    if (data.Length + read > 64 * 1024 * 1024) throw new InvalidDataException("Xiaomi-OCR-0 响应超过上限。");
                    data.Write(buffer, 0, read);
                }
                raw = Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length);
                if (!response.IsSuccessStatusCode)
                {
                    backendError = ServerError(raw);
                    throw new IOException($"llama-server HTTP {(int)response.StatusCode}: {backendError.Message}");
                }
                using var parsed = JsonDocument.Parse(raw, new() { MaxDepth = 24 });
                var choices = parsed.RootElement.GetProperty("choices");
                if (choices.GetArrayLength() != 1) throw new InvalidDataException("返回的候选数量不等于 1。");
                var choice = choices[0];
                var message = choice.GetProperty("message");
                raw = message.GetProperty("content").GetString() ?? "";
                var used = DeviceBuffers(process!.Log, visionCuda);
                string measured = used is double estimate ? $" · 日志缓冲区约 {estimate:F0} MiB" : "";
                string? finish = choice.GetProperty("finish_reason").GetString();
                inferenceMs += inference.ElapsedMilliseconds;
                if (finish == "length" && retryMaxTokens > 0 && !retriedLength)
                {
                    retriedLength = true;
                    maxTokens = retryMaxTokens;
                    continue;
                }
                return parse(raw, finish == "stop", execution! with
                {
                    LogBufferMiB = used, EarlierProcessIds = [.. earlier], StartupMs = startupMs,
                    InferenceMs = inferenceMs, FinishReason = finish, MaxTokens = maxTokens,
                    ProcessCpuTimeMs = OcrProcess.ReadCpuTime(process.Process),
                    RetryReason = RetryNote()
                }, measured);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or JsonException or KeyNotFoundException or
                Win32Exception or HttpRequestException or SocketException or OperationCanceledException)
            {
                string log = process?.Log ?? "";
                string recent = process?.LogSince(lastLine) ?? "";
                string executionDevice = device;
                var lastExecution = execution;
                if (process?.Process.Id is int pid) earlier.Add(pid);
                Dispose();
                if (token.IsCancellationRequested)
                {
                    (retryLayers, retryCpuProjector, retryReason) = previousPlacement;
                    token.ThrowIfCancellationRequested();
                }
                var resource = e is OperationCanceledException ? AllocationFailure.None :
                    ClassifyAllocationFailure(backendError, starting ? recent + "\n" + e.Message : recent);
                if (resource is AllocationFailure.Cuda or AllocationFailure.OtherGpu && settings.RetryOom &&
                    !retriedMemory && ConfigureRetry(resource, log, recent, lastExecution))
                {
                    retriedMemory = true;
                    continue;
                }
                string reason = e is OperationCanceledException
                    ? (starting ? "Xiaomi-OCR-0 启动超时。" : "Xiaomi-OCR-0 推理超时。")
                    : e.Message;
                if (resource != AllocationFailure.None) reason = $"内存分配失败（{resource}）。" + reason;
                string? retry = RetryNote();
                if (retry is not null) reason = retry + reason;
                if (retriedMemory) (retryLayers, retryCpuProjector, retryReason) = previousPlacement;
                return failed(reason.Length > 3000 ? reason[..3000] : reason, raw,
                    lastExecution is null ? null : lastExecution with
                    {
                        EarlierProcessIds = [.. earlier], RetryReason = retry,
                        ResourceFailure = resource == AllocationFailure.None ? null : resource.ToString()
                    }, executionDevice);
            }
        }

        string? RetryNote()
        {
            string? length = retriedLength ? $"生成截断，token 预算 {originalTokens} → {maxTokens}。" : null;
            return retryReason is null ? length : retryReason + length;
        }
    }

    private bool ConfigureRetry(AllocationFailure resource, string log, string recent, OcrExecution? previous)
    {
        if (!retryCpuProjector && (retryLayers ?? settings.GpuLayers) != 0 && settings.ProjectorOnGpu &&
            recent.Split('\n').Any(line => Oom().IsMatch(line) && VisionFailure().IsMatch(line)))
        {
            retryCpuProjector = true;
            retryReason = $"{resource} 视觉投影分配失败，改用 CPU 投影。";
            return true;
        }

        int? observed = previous?.GpuLayers ?? OffloadedLayers(log);
        int configured = retryLayers ?? settings.GpuLayers;
        if (observed == 0 || configured == 0) return false;
        int? modelLayers = observed is null ? GgufModel.Read(settings.Model)?.Layers : null;
        // GGUF block count excludes the output layer. If neither runtime nor metadata can
        // describe the failed offload, a CPU attempt is the only known change in placement.
        int? upper = modelLayers is > 0 and < int.MaxValue ? modelLayers + 1 : null;
        if (configured > 0 && upper is int limit) upper = Math.Min(limit, configured);
        retryLayers = observed is > 0 ? observed / 2 : upper is > 0 ? upper / 2 : 0;
        if (retryLayers == 0) retryCpuProjector = true;
        string basis = observed is int actual ? $"已报告卸载 {actual} 层" :
            upper is int cap ? $"模型与请求的层数上界 {cap}（后端尚未报告实际层数）" : "后端尚未报告层数，尝试 CPU";
        retryReason = $"{resource} 分配失败，{basis}，本批次临时请求卸载 {retryLayers} 层。";
        return true;
    }

    internal static int? ReducedLayerCount(string log, int? observed = null) =>
        (observed ?? OffloadedLayers(log)) is > 0 and int layers ? layers / 2 : null;

    private static int? OffloadedLayers(string log) =>
        int.TryParse(Offload().Match(log).Groups[1].Value, CultureInfo.InvariantCulture, out var count) ? count : null;

    internal enum AllocationFailure { None, Cuda, Cpu, OtherGpu, Unknown }

    internal record BackendError(string? Type, string? Code, string? Backend, string Message);

    internal static AllocationFailure ClassifyAllocationFailure(BackendError? error, string diagnostics)
    {
        if (error is not null)
        {
            string structured = $"{error.Code} {error.Type}";
            if (OwnAllocationFailure().IsMatch(structured))
            {
                var backend = Identify(error.Backend ?? "");
                return backend != AllocationFailure.Unknown ? backend : Identify($"{structured} {error.Message}");
            }
            if (structured.Contains("invalid_request", StringComparison.OrdinalIgnoreCase) ||
                structured.Contains("bad_request", StringComparison.OrdinalIgnoreCase)) return AllocationFailure.None;
            if (Oom().IsMatch(error.Message))
            {
                var failure = Identify($"{error.Backend} {error.Message}");
                if (failure != AllocationFailure.Unknown) return failure;
                if (!Oom().IsMatch(diagnostics)) return failure;
            }
        }
        var lines = diagnostics.Split('\n').Where(line => Oom().IsMatch(line)).ToArray();
        return lines.Length == 0 ? AllocationFailure.None : Identify(string.Join(' ', lines));

        static AllocationFailure Identify(string text)
        {
            if (HostMemory().IsMatch(text)) return AllocationFailure.Cpu;
            if (CudaMemory().IsMatch(text)) return AllocationFailure.Cuda;
            if (AcceleratorMemory().IsMatch(text)) return AllocationFailure.OtherGpu;
            return AllocationFailure.Unknown;
        }
    }

    private static BackendError ServerError(string raw)
    {
        try
        {
            using var json = JsonDocument.Parse(raw);
            if (json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                return new(Get("type"), Get("code"), Get("backend"), Get("message") ?? "后端未提供错误描述。");
            string? Get(string key) => error.TryGetProperty(key, out var value) ? value.ToString() : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        return new(null, null, null, "服务端返回了无法解析的错误响应。");
    }

    private async Task Start(CancellationToken ct)
    {
        if (process is not null && !process.Process.HasExited) return;
        Dispose();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var arguments = ServerArguments(settings, port, retryLayers, retryCpuProjector);
        var inherited = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(entry => entry.Key is string).ToDictionary(entry => (string)entry.Key, entry => entry.Value?.ToString(),
                StringComparer.OrdinalIgnoreCase);
        var parameters = ApplyPerformanceEnvironment(settings, arguments, inherited);
        ValidatePlacement(settings, arguments, inherited);
        process = testServer?.Invoke(arguments) ?? new(settings.Server, arguments, false, info =>
        {
            // These variables control network access, routing, or model sources of our private local server.
            IsolateServerEnvironment(info);
            info.Environment["LLAMA_API_KEY"] = key;
            if (settings.Gpu >= 0) info.Environment.TryAdd("CUDA_DEVICE_ORDER", "PCI_BUS_ID");
            // The pinned server emits model allocations at trace level. Inherited verbosity remains available.
            info.Environment.TryAdd("LLAMA_ARG_LOG_VERBOSITY", "4");
        });
        int pid = process.Process.Id;
        http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = (_, token) => OwnedLoopback.Connect(port, pid, token)
        }) { BaseAddress = new($"http://127.0.0.1:{port}/"), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        while (!process.Process.HasExited)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var response = await http.GetAsync("health", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var log = process.Log;
                    execution = ExecutionFromLog(settings, log, pid, retryLayers, retryReason) with
                    {
                        ParameterSources = parameters
                    };
                    device = execution.Device;
                    visionCuda = execution.ProjectorDevice == "CUDA";
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        await process.Process.WaitForExitAsync(ct).ConfigureAwait(false);
        throw new IOException("llama-server 已退出：" + process.Log);
    }

    internal static OcrExecution ExecutionFromLog(LocalOcrSettings settings, string log, int pid,
        int? retryLayers = null, string? retryReason = null)
    {
        var offload = Offload().Match(log);
        var adapters = Gpu().Matches(log).DistinctBy(match => match.Groups[1].Value).ToArray();
        var gpu = adapters.Length == 1 ? adapters[0] : Match.Empty;
        var count = OffloadedLayers(log);
        var vision = VisionDevice().Match(log);
        bool visionCuda = vision.Success && vision.Groups[1].Value.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase);
        string? projector = vision.Success ? vision.Groups[1].Value : null;
        bool cpu = (retryLayers ?? settings.GpuLayers) == 0;
        var device = adapters.Length > 0 ? string.Join(" / ", adapters.Select(adapter =>
            $"{adapter.Groups[1].Value} · {adapter.Groups[2].Value.Trim()}")) :
            cpu || count == 0 ? "CPU" : "llama.cpp（设备详见后端）";
        if (count is not null) device += $" · 卸载 {count}/{offload.Groups[2].Value} 层";
        if (projector is not null) device += " · 视觉投影 " + projector;
        return new(device, pid, gpu.Groups[3].Success ? gpu.Groups[3].Value : gpu.Groups[5].Success ? gpu.Groups[5].Value : null,
            count ?? (cpu ? 0 : null), visionCuda ? "CUDA" : projector,
            Context: EffectiveOption(log, "n_ctx"), Batch: EffectiveOption(log, "n_batch"),
            UBatch: EffectiveOption(log, "n_ubatch"), Reduced: retryReason is not null,
            LogBufferMiB: DeviceBuffers(log, visionCuda), RuntimePath: settings.Server,
            ModelPaths: [settings.Model, settings.Projector], RetryReason: retryReason,
            ResourceReferenceMiB: settings.GpuMemoryMiB > 0 ? settings.GpuMemoryMiB : null,
            DriverFreeMiBAtLoad: int.TryParse(gpu.Groups[4].Success ? gpu.Groups[4].Value : gpu.Groups[6].Value, out int free) ? free : null);
    }

    internal static readonly string[] IsolatedVariables =
    [
        "LLAMA_ARG_HOST", "LLAMA_ARG_PORT", "LLAMA_API_KEY", "LLAMA_ARG_API_KEY_FILE", "LLAMA_ARG_API_PREFIX",
        "LLAMA_ARG_CORS_ORIGINS", "LLAMA_ARG_CORS_CREDENTIALS", "LLAMA_ARG_ENDPOINT_SLOTS", "LLAMA_ARG_ENDPOINT_PROPS",
        "LLAMA_ARG_WEBUI", "LLAMA_ARG_UI_MCP_PROXY", "LLAMA_ARG_TOOLS", "LLAMA_ARG_AGENT", "LLAMA_ARG_MCP_SERVERS_CONFIG",
        "LLAMA_ARG_MCP_SERVERS_JSON", "LLAMA_ARG_HF_REPO", "LLAMA_ARG_HF_FILE", "LLAMA_ARG_MODEL_URL",
        "LLAMA_ARG_MMPROJ_URL", "LLAMA_ARG_LOG_FILE", "LLAMA_ARG_RPC", "LLAMA_ARG_MODELS_DIR", "LLAMA_ARG_MODELS_PRESET"
    ];

    internal static void IsolateServerEnvironment(ProcessStartInfo info)
    {
        foreach (var name in IsolatedVariables) info.Environment.Remove(name);
    }

    internal static string[] ApplyPerformanceEnvironment(LocalOcrSettings settings, string[] arguments,
        IReadOnlyDictionary<string, string?> environment)
    {
        var defaults = new LocalOcrSettings();
        (string Argument, string Environment, bool DefaultValue)[] pairs =
        [
            ("--device", "LLAMA_ARG_DEVICE", false), ("--gpu-layers", "LLAMA_ARG_N_GPU_LAYERS", false),
            ("--ctx-size", "LLAMA_ARG_CTX_SIZE", settings.Context == defaults.Context),
            ("--batch-size", "LLAMA_ARG_BATCH", settings.Batch == defaults.Batch),
            ("--ubatch-size", "LLAMA_ARG_UBATCH", settings.UBatch == defaults.UBatch),
            ("--threads", "LLAMA_ARG_THREADS", false),
            ("--image-min-tokens", "LLAMA_ARG_IMAGE_MIN_TOKENS", false),
            ("--image-max-tokens", "LLAMA_ARG_IMAGE_MAX_TOKENS", settings.ImageTokens == defaults.ImageTokens),
            ("--mmproj-device", "MTMD_BACKEND_DEVICE", false),
            ("--flash-attn", "LLAMA_ARG_FLASH_ATTN", false), ("--cache-type-k", "LLAMA_ARG_CACHE_TYPE_K", false),
            ("--cache-type-v", "LLAMA_ARG_CACHE_TYPE_V", false), ("--timeout", "LLAMA_ARG_TIMEOUT", settings.TimeoutSeconds == defaults.TimeoutSeconds)
        ];
        var notes = new List<string>();
        foreach (var (argument, variable, defaultValue) in pairs)
        {
            int index = Array.IndexOf(arguments, argument);
            if (!environment.TryGetValue(variable, out var value) || string.IsNullOrWhiteSpace(value)) continue;
            string inherited = value.Trim();
            if (index < 0)
                notes.Add($"{argument} = {inherited}（环境变量 {variable}）");
            else if (defaultValue)
            {
                // Keep the flag/value pair. Applying the inherited value here also makes the
                // command line and the source report agree on hosts that preparse the environment.
                arguments[index + 1] = inherited;
                notes.Add($"{argument} = {inherited}（环境变量 {variable} 优先于应用初始值）");
            }
            else
                notes.Add($"{argument} = {arguments[index + 1]}（显式设置优先于 {variable}）");
        }
        return [.. notes];
    }

    private static void ValidatePlacement(LocalOcrSettings settings, string[] arguments,
        IReadOnlyDictionary<string, string?> environment)
    {
        var device = Effective("--device", "LLAMA_ARG_DEVICE");
        var layers = Effective("--gpu-layers", "LLAMA_ARG_N_GPU_LAYERS");
        bool cpu = int.TryParse(layers, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) && count == 0;
        bool noDevice = string.Equals(device, "none", StringComparison.OrdinalIgnoreCase);
        bool cpuProjector = string.Equals(Effective("--mmproj-device", "MTMD_BACKEND_DEVICE"), "none", StringComparison.OrdinalIgnoreCase);
        if (cpu && !string.IsNullOrWhiteSpace(device) && !noDevice ||
            noDevice && !cpu && layers is not (null or "" or "auto") ||
            settings.ProjectorOnGpu && (cpu || noDevice) && !cpuProjector ||
            cpuProjector && arguments.Contains("--mmproj-offload", StringComparer.Ordinal))
            throw new InvalidDataException("实际设备、卸载层数与视觉投影配置冲突，请检查硬件设置和对应环境变量。");

        string? Effective(string flag, string variable)
        {
            int index = Array.IndexOf(arguments, flag);
            return index < 0 ? environment.GetValueOrDefault(variable)?.Trim() : arguments[index + 1];
        }
    }

    internal static string[] ServerArguments(LocalOcrSettings settings, int port, int? retryLayers = null, bool retryCpuProjector = false)
    {
        var args = new List<string> { "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture),
            "--model", settings.Model, "--alias", ModelName, "--mmproj", settings.Projector,
            "--offline", "--no-webui", "--cors-origins", $"http://127.0.0.1:{port}", "--no-cors-credentials" };
        int layers = retryLayers ?? settings.GpuLayers;
        if (layers == 0) args.AddRange(["--device", "none"]);
        else if (settings.Device.Length != 0) args.AddRange(["--device", settings.Device]);
        else if (settings.Gpu >= 0) args.AddRange(["--device", $"CUDA{settings.Gpu}"]);
        if (layers != -1) args.AddRange(["--gpu-layers", layers == -2 ? "all" : layers.ToString(CultureInfo.InvariantCulture)]);
        Add("--ctx-size", settings.Context);
        Add("--threads", settings.PrimaryThreads < 0 ? settings.CpuThreads : settings.PrimaryThreads);
        Add("--batch-size", settings.Batch);
        Add("--ubatch-size", settings.UBatch);
        Add("--image-min-tokens", settings.ImageMinTokens);
        Add("--image-max-tokens", settings.ImageTokens);
        Add("--timeout", settings.TimeoutSeconds);
        if (settings.FlashAttention.Length > 0) args.AddRange(["--flash-attn", settings.FlashAttention]);
        if (settings.CacheTypeK.Length > 0) args.AddRange(["--cache-type-k", settings.CacheTypeK]);
        if (settings.CacheTypeV.Length > 0) args.AddRange(["--cache-type-v", settings.CacheTypeV]);
        if (!settings.ProjectorOnGpu || retryCpuProjector || layers == 0) args.AddRange(["--mmproj-device", "none"]);
        else
        {
            if (settings.Device.Length != 0) args.AddRange(["--mmproj-device", settings.Device]);
            else if (settings.Gpu >= 0) args.AddRange(["--mmproj-device", $"CUDA{settings.Gpu}"]);
            else args.Add("--mmproj-offload");
        }
        if (settings.TemplateFile.Length > 0) args.AddRange(["--jinja", "--chat-template-file", settings.TemplateFile]);
        return [.. args];

        void Add(string name, int value)
        {
            if (value > 0) args.AddRange([name, value.ToString(CultureInfo.InvariantCulture)]);
        }
    }

    private static int? EffectiveOption(string log, string name) =>
        int.TryParse(Regex.Match(log, $@"llama_context:\s+{name}\s*=\s*(\d+)").Groups[1].Value, out int value) ? value : null;

    private static double? DeviceBuffers(string log, bool visionCuda)
    {
        var buffers = Buffer().Matches(log).GroupBy(m => (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)).ToArray();
        if (buffers.Length == 0) return null;
        static double MiB(string value) => double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size) &&
            double.IsFinite(size) ? size : 0;
        var vision = VisionSize().Match(log);
        return buffers.Sum(g => g.Max(m => MiB(m.Groups[4].Value))) +
            (visionCuda && vision.Success ? MiB(vision.Groups[1].Value) : 0);
    }

    [GeneratedRegex(@"offloaded ([0-9]+)/([0-9]+) layers to GPU", RegexOptions.IgnoreCase)]
    private static partial Regex Offload();
    [GeneratedRegex(@"using device (CUDA\d+) \(([^)]+)\)(?: \(([0-9a-f:.]+)\) - ([0-9]+) MiB free| \(([0-9a-f:.]+) - ([0-9]+) MiB free\))?", RegexOptions.IgnoreCase)]
    private static partial Regex Gpu();
    [GeneratedRegex(@"(\w+):\s+(CUDA\d+)\s+(model|compute|KV|RS|state)\s+buffer size\s*=\s*([0-9.]+) MiB", RegexOptions.IgnoreCase)]
    private static partial Regex Buffer();
    [GeneratedRegex(@"CLIP using (\S+) backend", RegexOptions.IgnoreCase)]
    private static partial Regex VisionDevice();
    [GeneratedRegex(@"load_hparams: model size:\s*([0-9.]+) MiB")]
    private static partial Regex VisionSize();
    [GeneratedRegex(@"out[_ ]of[_ ](?:device[_ ]|host[_ ])?memory|failed to allocate|allocation failed|bad_alloc|cudaMalloc.{0,80}(?:fail|error)|CUBLAS_STATUS_ALLOC_FAILED", RegexOptions.IgnoreCase)]
    private static partial Regex Oom();
    [GeneratedRegex(@"out[_ -]of[_ -]memory|oom\b|allocation[_ -](?:failed|failure)|alloc_failed", RegexOptions.IgnoreCase)]
    private static partial Regex OwnAllocationFailure();
    [GeneratedRegex(@"\bcuda\w*|\bcublas\b|\bcublas_status", RegexOptions.IgnoreCase)]
    private static partial Regex CudaMemory();
    [GeneratedRegex(@"\bcpu\b|\bhost(?: memory| buffer| allocation)|\bbad_alloc\b|\bCUDA_Host\b|out_of_host_memory", RegexOptions.IgnoreCase)]
    private static partial Regex HostMemory();
    [GeneratedRegex(@"vulkan|hip(?:blas|malloc|_error)?\b|rocm|metal|sycl|opencl|directml|\bgpu\b", RegexOptions.IgnoreCase)]
    private static partial Regex AcceleratorMemory();
    [GeneratedRegex(@"\bclip\b|mmproj|projector|vision encoder", RegexOptions.IgnoreCase)]
    private static partial Regex VisionFailure();


    public void Dispose()
    {
        http?.Dispose();
        http = null;
        process?.Dispose();
        process = null;
        device = "设备未确认";
        execution = null;
    }
}

internal static class OwnedLoopback
{
    public static async ValueTask<Stream> Connect(int port, int pid, CancellationToken token)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), token).ConfigureAwait(false);
            int clientPort = ((IPEndPoint)socket.LocalEndPoint!).Port;
            // Verify the actual connected TCP tuple before writing the authorization header or invoice.
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (Owns(port, clientPort, pid)) return new NetworkStream(socket, ownsSocket: true);
                await Task.Delay(20, token).ConfigureAwait(false);
            }
            throw new IOException("回环连接不属于本应用启动的 llama-server。");
        }
        catch { socket.Dispose(); throw; }
    }

    private static bool Owns(int port, int clientPort, int pid)
    {
        int size = 0;
        GetExtendedTcpTable(nint.Zero, ref size, false, 2, 4, 0);
        if (size is < 4 or > 16 * 1024 * 1024) return false;
        var table = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(table, ref size, false, 2, 4, 0) != 0) return false;
            int count = Marshal.ReadInt32(table);
            if (count < 0 || count > (size - 4) / 24) return false;
            for (int i = 0; i < count; i++)
            {
                int row = 4 + i * 24;
                if (Marshal.ReadInt32(table, row) == 5 && Marshal.ReadInt32(table, row + 20) == pid &&
                    Marshal.ReadInt32(table, row + 4) == 0x0100007f && Marshal.ReadInt32(table, row + 12) == 0x0100007f &&
                    Port(row + 8) == port && Port(row + 16) == clientPort) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(table); }
        int Port(int offset) => (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(table, offset));
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(nint table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily, int tableClass, uint reserved);
}
