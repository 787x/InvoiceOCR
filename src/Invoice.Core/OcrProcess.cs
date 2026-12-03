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

namespace Invoice.Core;

internal sealed class OcrProcess : IDisposable
{
    private readonly Queue<string> log = new();
    private readonly object logGate = new();
    private readonly HashSet<string> deviceLog = new(StringComparer.Ordinal);
    private SafeFileHandle? job;
    public Process Process { get; }
    public string Log { get { lock (logGate) return string.Join("\n", deviceLog.Concat(log)); } }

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
            if (deviceLog.Count < 32 && (line.Contains("offloaded ") || line.Contains("using device CUDA0") ||
                line.Contains("CLIP using") || line.Contains("load_hparams: model size:") ||
                line.Contains("llama_context: n_ctx ") || line.Contains("llama_context: n_batch ") ||
                line.Contains("llama_context: n_ubatch ") ||
                line.Contains("CUDA0") && line.Contains("buffer size"))) deviceLog.Add(line);
            while (log.Count >= 200) log.Dequeue();
            log.Enqueue(line.Length > 2048 ? line[..2048] : line);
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

    public static OcrReading Failed(string model, string device, string reason, string raw = "") =>
        new(model, device, new(), Cardinality.Unknown, raw, [reason], [], [], true);
}

internal sealed class PaddleOcr(LocalOcrSettings settings, string worker) : IDisposable
{
    private const int Limit = 1024 * 1024;
    private OcrProcess? process;

    public async Task<OcrReading> Read(OcrPage page, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        var ct = deadline.Token;
        string raw = "";
        OcrReading? initial = null;
        try
        {
            if (process is null || process.Process.HasExited)
            {
                Dispose();
                var bytecode = Path.Combine(Path.GetTempPath(), "InvoiceDesk-ocr-" + Guid.NewGuid().ToString("N"));
                process = new(settings.Python, ["-I", "-B", "-X", "pycache_prefix=" + bytecode, "-u", worker, settings.Detection, settings.Recognition,
                    $"PP-OCRv6_{settings.Variant}_det", $"PP-OCRv6_{settings.Variant}_rec",
                    settings.CpuThreads.ToString(), settings.DetectionSide.ToString(), LocalOcrSettings.Real(settings.DetectionThreshold),
                    LocalOcrSettings.Real(settings.BoxThreshold), LocalOcrSettings.Real(settings.Unclip),
                    settings.CpuRecognitionBatch.ToString()], true, _ => { });
                using var ready = await Receive(ct).ConfigureAwait(false);
                if (ready.RootElement.GetProperty("ready").GetString() != "CPUExecutionProvider")
                    throw new InvalidDataException("未确认 CPU 执行提供程序。");
            }
            string png = Convert.ToBase64String(page.Png);
            using var result = await Exchange(png, ct).ConfigureAwait(false);
            raw = result.RootElement.GetRawText();
            var blocks = ReadBlocks(result, page);
            var cpu = new OcrExecution("CPU / ONNX Runtime", Context: settings.DetectionSide, Batch: settings.CpuRecognitionBatch,
                RuntimePath: settings.Python, ModelPaths: [settings.Detection, settings.Recognition]);
            initial = OcrFields.Paddle(blocks, raw, settings.MinimumScore) with { PeakWorkingSetBytes = PeakWorkingSet(result), Execution = cpu };
            if (initial.Cardinality == Cardinality.Multiple || initial.Fields.InvoiceNumber is null ||
                initial.Fields.InvoiceDate is null || initial.Fields.TotalAmount is null || blocks.Any(OcrFields.ContainsPaddleTitle))
                return initial;

            using var header = await Exchange("header:" + png, ct).ConfigureAwait(false);
            var enhanced = ReadBlocks(header, page).Where(b => OcrFields.IsEnhancedTitle(b, settings.MinimumScore))
                .Select(b => b with { EnhancedHeader = true }).ToArray();
            var combined = $"{{\"page\":{raw},\"header\":{header.RootElement.GetRawText()}}}";
            return OcrFields.Paddle([.. blocks, .. enhanced], combined, settings.MinimumScore) with
            { PeakWorkingSetBytes = PeakWorkingSet(header) ?? initial.PeakWorkingSetBytes, Execution = cpu };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or InvalidOperationException or
            KeyNotFoundException or Win32Exception or OperationCanceledException)
        {
            Dispose();
            token.ThrowIfCancellationRequested();
            string reason = e is OperationCanceledException ? "CPU OCR 超时。" : e.Message;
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

    private static OcrBlock[] ReadBlocks(JsonDocument result, OcrPage page)
    {
        var blocks = result.RootElement.GetProperty("blocks").Deserialize<OcrBlock[]>() ?? throw new InvalidDataException("缺少文本框。");
        if (blocks.Length > 1024 || blocks.Any(b => b is null || b.Text is null || b.Text.Length > 2048 ||
            !double.IsFinite(b.Score) || b.Score is < 0 or > 1 || b.Polygon is not { Length: 4 } ||
            b.Polygon.Any(p => p is null || p.X < 0 || p.Y < 0 || p.X > page.Width || p.Y > page.Height)))
            throw new InvalidDataException("文本框超出输入页面范围，或返回结构无效。");
        return blocks;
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
            if (line.Length + count > Limit) throw new InvalidDataException("PP-OCRv6 响应超过上限。");
            int end = Array.IndexOf(buffer, '\n', 0, count);
            if (end < 0) { line.Append(buffer, 0, count); continue; }
            if (end != count - 1) throw new InvalidDataException("PP-OCRv6 返回了额外的消息。");
            line.Append(buffer, 0, end);
            var response = JsonDocument.Parse(line.ToString(), new() { MaxDepth = 12 });
            if (!response.RootElement.TryGetProperty("error", out var error)) return response;
            using (response) throw new InvalidDataException(error.GetString());
        }
    }

    public void Dispose() { process?.Dispose(); process = null; }
}

internal sealed partial class LlamaOcr(LocalOcrSettings settings) : IDisposable
{
    private const string ModelName = "Xiaomi-OCR-0";
    private OcrProcess? process;
    private HttpClient? http;
    private string device = "CUDA 未确认";
    private bool reduced;
    private bool visionCuda;
    private OcrExecution? execution;

    public Task<OcrReading> Read(OcrPage page, string prompt, CancellationToken token) =>
        Request(page, prompt, OcrFields.Schema, settings.MaxTokens,
            (raw, complete, run, measured) => OcrFields.Xiaomi(raw, device + measured, complete) with
            {
                PeakWorkingSetBytes = process!.Process.PeakWorkingSet64,
                Execution = run
            },
            (reason, raw, run, executionDevice) => OcrProcess.Failed(ModelName, executionDevice, reason, raw) with
            {
                Execution = run
            }, token);

    internal async Task<CategoryPrediction> Classify(OcrPage page, ClassificationSettings categories, CategoryEvidence evidence, CancellationToken token)
    {
        int items = InvoiceClassification.ItemEvidenceCount(evidence);
        string prompt = InvoiceClassification.Prompt(categories, evidence);
        if (items > 24 || Encoding.UTF8.GetByteCount(prompt) > 12_288)
            return new(null, null, "分类条件和项目明细过长，无法完整提交给模型，请精简分类设置或人工确认。");
        bool wasReduced = reduced;
        try
        {
            return await Request(page, prompt, InvoiceClassification.Schema(categories, items, evidence), 256,
                (raw, complete, run, _) => InvoiceClassification.Parse(raw, complete, categories, items) with { Execution = run },
                (reason, raw, run, _) => raw.Contains("exceed_context_size", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("context size", StringComparison.OrdinalIgnoreCase)
                    ? new CategoryPrediction(null, null, "当前模型上下文无法容纳发票和完整分类条件，请精简分类设置或人工确认。", Execution: run)
                    : new CategoryPrediction(null, null, reason, Execution: run, RuntimeFailure: true), token)
                .ConfigureAwait(false);
        }
        finally
        {
            // A reduced retry for classification must not change the device settings for later KIE requests.
            if (reduced != wasReduced)
            {
                Dispose();
                reduced = wasReduced;
            }
        }
    }

    private async Task<T> Request<T>(OcrPage page, string instruction, object schema, int maxTokens,
        Func<string, bool, OcrExecution, string, T> parse, Func<string, string, OcrExecution?, string, T> failed,
        CancellationToken token)
    {
        var earlier = new List<int>(1);
        for (int attempt = 0; ; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            var ct = deadline.Token;
            string raw = "";
            try
            {
                await Start(ct).ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
                {
                    Content = JsonContent.Create(new
                    {
                        model = ModelName, stream = false, cache_prompt = false,
                        response_format = new { type = "json_object", schema },
                        chat_template_kwargs = new { enable_thinking = false },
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
                    if (data.Length + read > 256 * 1024) throw new InvalidDataException("Xiaomi-OCR-0 响应超过上限。");
                    data.Write(buffer, 0, read);
                }
                raw = Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length);
                if (!response.IsSuccessStatusCode) throw new IOException($"llama-server HTTP {(int)response.StatusCode}: {raw}");
                using var parsed = JsonDocument.Parse(raw, new() { MaxDepth = 24 });
                var choices = parsed.RootElement.GetProperty("choices");
                if (choices.GetArrayLength() != 1) throw new InvalidDataException("返回的候选数量不等于 1。");
                var choice = choices[0];
                var message = choice.GetProperty("message");
                raw = message.GetProperty("content").GetString() ?? "";
                var used = DeviceBuffers(process!.Log, visionCuda);
                if (used is double mib && mib >= settings.GpuMemoryMiB)
                    throw new InvalidDataException($"CUDA 已记录缓冲区约 {mib:F0} MiB，达到配置目标 {settings.GpuMemoryMiB} MiB。");
                string measured = used is double estimate ? $" · 日志缓冲区约 {estimate:F0} MiB" : "";
                bool complete = choice.GetProperty("finish_reason").GetString() == "stop" &&
                    (!message.TryGetProperty("reasoning_content", out var thinking) || string.IsNullOrWhiteSpace(thinking.GetString()));
                return parse(raw, complete, execution! with { LogBufferMiB = used, EarlierProcessIds = [.. earlier] }, measured);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or JsonException or KeyNotFoundException or
                Win32Exception or HttpRequestException or SocketException or OperationCanceledException)
            {
                string log = process?.Log ?? "";
                string executionDevice = device;
                var lastExecution = execution;
                if (process?.Process.Id is int pid) earlier.Add(pid);
                Dispose();
                token.ThrowIfCancellationRequested();
                string diagnostics = e.Message + "\n" + log;
                bool oom = Oom().IsMatch(diagnostics) || e.Message.Contains("达到配置目标") || e.Message.Contains("CUDA 显存不足");
                if (oom && settings.RetryOom && !reduced && attempt == 0)
                {
                    reduced = true;
                    continue;
                }
                if (!oom && attempt == 0 && lastExecution is null &&
                    diagnostics.Contains("invalid device: CUDA0", StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                    continue;
                }
                string reason = e is OperationCanceledException ? "Xiaomi-OCR-0 启动或推理超时。" : e.Message;
                if (oom) reason = "CUDA 显存不足或超出配置目标，可在高级设置中减少显卡卸载层数或关闭显卡视觉投影。" + reason;
                else if (lastExecution is null && e is not OperationCanceledException)
                    reason = "主识别组件未能启动 CUDA。请检查显卡驱动和设置中指定的 llama-server.exe，再用样本测试。" + reason;
                return failed(reason.Length > 3000 ? reason[..3000] : reason, raw,
                    lastExecution is null ? null : lastExecution with { EarlierProcessIds = [.. earlier] }, executionDevice);
            }
        }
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
        int batch = reduced ? Math.Max(32, settings.Batch / 2) : settings.Batch;
        int ubatch = reduced ? Math.Max(32, settings.UBatch / 2) : settings.UBatch;
        var args = new List<string> { "--host", "127.0.0.1", "--port", port.ToString(), "--model", settings.Model,
            "--alias", ModelName, "--mmproj", settings.Projector, "--device", "CUDA0", "--fit", "off",
            "--gpu-layers", (reduced ? Math.Max(1, settings.GpuLayers / 2) : settings.GpuLayers).ToString(),
            "--ctx-size", settings.Context.ToString(), "--threads", settings.CpuThreads.ToString(),
            "--batch-size", batch.ToString(),
            "--ubatch-size", ubatch.ToString(),
            "--parallel", "1", "--flash-attn", "off", "--cache-ram", "0", "--ctx-checkpoints", "0", "--no-context-shift",
            "--image-min-tokens", "1024", "--image-max-tokens", settings.ImageTokens.ToString(),
            "--verbose", "--jinja", "--reasoning-format", "deepseek", "--reasoning-budget", "0", "--no-webui", "--no-warmup",
            "--timeout", settings.TimeoutSeconds.ToString(), "--cors-origins", $"http://127.0.0.1:{port}", "--no-cors-credentials" };
        if (!settings.ProjectorOnGpu || reduced) args.Add("--no-mmproj-offload");
        if (settings.TemplateFile.Length > 0) args.AddRange(["--chat-template-file", settings.TemplateFile]);
        process = new(settings.Server, args, false, info =>
        {
            foreach (var variable in info.Environment.Keys.Where(k => k.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("GGML_", StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(variable);
            info.Environment["CUDA_VISIBLE_DEVICES"] = settings.Gpu.ToString();
            info.Environment["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID";
            info.Environment["LLAMA_API_KEY"] = key;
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
                    var offload = Offload().Match(log);
                    var gpu = Gpu().Match(log);
                    if (!offload.Success || offload.Groups[1].Value == "0" || !gpu.Success)
                        throw new InvalidDataException("无法确认 CUDA 设备及真实模型层卸载。" +
                            string.Join(" ", log.Split('\n').Where(line => line.Contains("CUDA") || line.Contains("offload")).TakeLast(6)));
                    visionCuda = log.Contains("CLIP using CUDA0 backend", StringComparison.Ordinal);
                    device = $"CUDA GPU {settings.Gpu} · {gpu.Groups[1].Value.Trim()} · 卸载 {offload.Groups[1].Value}/{offload.Groups[2].Value} 层" +
                        (visionCuda ? " · 视觉投影 CUDA" : " · 视觉投影 CPU");
                    execution = new(device, pid, gpu.Groups[2].Success ? gpu.Groups[2].Value : null,
                        int.Parse(offload.Groups[1].Value), visionCuda ? "CUDA" : "CPU",
                        Context: EffectiveOption(log, "n_ctx", settings.Context), Batch: EffectiveOption(log, "n_batch", batch),
                        UBatch: EffectiveOption(log, "n_ubatch", ubatch), Reduced: reduced || settings.ProjectorOnGpu != visionCuda,
                        LogBufferMiB: DeviceBuffers(log, visionCuda), RuntimePath: settings.Server,
                        ModelPaths: [settings.Model, settings.Projector]);
                    if (execution.LogBufferMiB >= settings.GpuMemoryMiB)
                        throw new InvalidDataException($"启动阶段 CUDA 日志缓冲区达到配置目标 {settings.GpuMemoryMiB} MiB。");
                    if (execution.LogBufferMiB is double estimate && int.TryParse(gpu.Groups[3].Value, out int available) &&
                        estimate + 128 > available)
                        throw new InvalidDataException($"CUDA 显存不足。启动时可用 {available} MiB，预计缓冲区约 {estimate:F0} MiB，需留出运行余量。");
                    return;
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        throw new IOException("llama-server 已退出：" + process.Log);
    }

    private static int EffectiveOption(string log, string name, int fallback) =>
        int.TryParse(Regex.Match(log, $@"llama_context:\s+{name}\s*=\s*(\d+)").Groups[1].Value, out int value) ? value : fallback;

    private static double? DeviceBuffers(string log, bool visionCuda)
    {
        var buffers = Buffer().Matches(log).GroupBy(m => (m.Groups[1].Value, m.Groups[2].Value)).ToArray();
        if (buffers.Length == 0) return null;
        static double MiB(string value) => double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        var vision = VisionSize().Match(log);
        return buffers.Sum(g => g.Max(m => MiB(m.Groups[3].Value))) +
            (visionCuda && vision.Success ? MiB(vision.Groups[1].Value) : 0);
    }

    [GeneratedRegex(@"offloaded ([0-9]+)/([0-9]+) layers to GPU", RegexOptions.IgnoreCase)]
    private static partial Regex Offload();
    [GeneratedRegex(@"using device CUDA0 \(([^)]+)\)(?: \(([0-9a-f:.]+)\) - ([0-9]+) MiB free)?", RegexOptions.IgnoreCase)]
    private static partial Regex Gpu();
    [GeneratedRegex(@"(\w+):\s+CUDA0\s+(model|compute|KV|RS|state)\s+buffer size\s*=\s*([0-9.]+) MiB", RegexOptions.IgnoreCase)]
    private static partial Regex Buffer();
    [GeneratedRegex(@"load_hparams: model size:\s*([0-9.]+) MiB")]
    private static partial Regex VisionSize();
    [GeneratedRegex(@"out of memory|failed to allocate|cudaMalloc.{0,80}(?:fail|error)|CUBLAS_STATUS_ALLOC_FAILED", RegexOptions.IgnoreCase)]
    private static partial Regex Oom();

    public void Dispose()
    {
        http?.Dispose();
        http = null;
        process?.Dispose();
        process = null;
        device = "CUDA 未确认";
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
