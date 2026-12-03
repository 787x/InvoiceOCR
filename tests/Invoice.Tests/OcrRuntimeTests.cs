using System.Text.Json;
using Invoice.App;
using Invoice.Core;

namespace Invoice.Tests;

public sealed class OcrRuntimeTests
{
    [Fact]
    public void ManualSettingsRoundTripWithoutFormerResourceLimits()
    {
        var settings = new LocalOcrSettings(Gpu: 24, GpuLayers: 128, GpuMemoryMiB: 12_288, Context: 32_768,
            Batch: 4096, UBatch: 2048, CpuThreads: 64, PrimaryThreads: 48, MaxEdge: 6000, DetectionSide: 5000,
            TimeoutSeconds: 7200, Model: "models/model.gguf", FlashAttention: "on");
        settings.Validate();
        Assert.Equal(settings, JsonSerializer.Deserialize<LocalOcrSettings>(JsonSerializer.Serialize(settings)));
        var args = LlamaOcr.ServerArguments(settings, 7070);
        Assert.DoesNotContain("12288", args);
        Assert.DoesNotContain("--fit", args);
        Assert.DoesNotContain("--parallel", args);
        Assert.DoesNotContain("--cache-ram", args);
        Assert.DoesNotContain("--ctx-checkpoints", args);
        Assert.DoesNotContain("--no-context-shift", args);
        Assert.DoesNotContain("--image-min-tokens", args);
        Assert.DoesNotContain("--no-warmup", args);
        AssertPair("--device", "CUDA24");
        AssertPair("--gpu-layers", "128");
        AssertPair("--threads", "48");
        AssertPair("--flash-attn", "on");

        void AssertPair(string option, string value) => Assert.Equal(value, args[Array.IndexOf(args, option) + 1]);
    }

    [Fact]
    public void PerformanceEnvironmentCanSupplyDefaultsWithoutOverridingManualValues()
    {
        var env = new Dictionary<string, string?>
        {
            ["LLAMA_ARG_N_GPU_LAYERS"] = "all", ["LLAMA_ARG_CTX_SIZE"] = "8192",
            ["LLAMA_ARG_THREADS"] = "+04", ["LLAMA_ARG_FLASH_ATTN"] = "auto",
            ["GGML_CUDA_FORCE_MMQ"] = "1"
        };
        var configured = new LocalOcrSettings(GpuLayers: 12, PrimaryThreads: 4, FlashAttention: "auto");
        var args = LlamaOcr.ServerArguments(configured, 7070);
        var notes = LlamaOcr.ApplyPerformanceEnvironment(configured, args, env);
        Assert.Equal("8192", args[Array.IndexOf(args, "--ctx-size") + 1]);
        Assert.Equal("12", args[Array.IndexOf(args, "--gpu-layers") + 1]);
        Assert.Equal("4", args[Array.IndexOf(args, "--threads") + 1]);
        Assert.Equal("auto", args[Array.IndexOf(args, "--flash-attn") + 1]);
        Assert.Contains(notes, note => note.Contains("LLAMA_ARG_CTX_SIZE") && note.Contains("8192"));
        Assert.Equal("all", env["LLAMA_ARG_N_GPU_LAYERS"]);
    }

    [Fact]
    public void AllocationErrorsUseStructuredBackendAndDistinguishHostMemory()
    {
        Assert.Equal(LlamaOcr.AllocationFailure.Cuda, LlamaOcr.ClassifyAllocationFailure(
            new("out_of_memory", null, "cuda", "failed"), "CPU failed to allocate"));
        Assert.Equal(LlamaOcr.AllocationFailure.Cpu, LlamaOcr.ClassifyAllocationFailure(null, "CUDA_Host buffer failed to allocate"));
        Assert.Equal(LlamaOcr.AllocationFailure.OtherGpu, LlamaOcr.ClassifyAllocationFailure(null, "Vulkan failed to allocate buffer"));
        Assert.Equal(LlamaOcr.AllocationFailure.Unknown, LlamaOcr.ClassifyAllocationFailure(null, "out of memory"));
        Assert.Equal(LlamaOcr.AllocationFailure.None, LlamaOcr.ClassifyAllocationFailure(
            new("invalid_request_error", null, null, "bad request"), "CUDA out of memory"));
    }

    [Fact]
    public void LegacyProfileKeepsPathsThreadsAndResourceReference()
    {
        var old = JsonSerializer.Deserialize<LocalOcrSettings>(
            """{"Model":"weights/main.gguf","Projector":"weights/vision.gguf","GpuLayers":99,"GpuMemoryMiB":1900,"CpuThreads":40}""")!;
        using var folder = new TestFolder();
        var settings = OcrInstallation.Resolve(old, folder.Root);
        Assert.Equal("expert", OcrInstallation.Mode(old));
        Assert.Equal(Path.Combine(folder.Root, "weights", "main.gguf"), settings.Model);
        Assert.Equal(1900, settings.GpuMemoryMiB);
        var args = LlamaOcr.ServerArguments(settings, 7070);
        Assert.Equal("40", args[Array.IndexOf(args, "--threads") + 1]);
        Assert.Equal("99", args[Array.IndexOf(args, "--gpu-layers") + 1]);

        var builtIn = OcrInstallation.Resolve(old with { ModelMode = "built-in" }, folder.Root);
        Assert.Equal(Path.Combine(folder.Root, "Ocr", "models", "Xiaomi-OCR-0.gguf"), builtIn.Model);
        Assert.Equal("weights/main.gguf", old.Model);
    }

    [Fact]
    public void BufferEstimateAndDriverFreeAreIndependentFromSuccessfulOutput()
    {
        const string syntheticLog = """
            llama_prepare_model_devices: using device CUDA3 (Test GPU) (0000:01:00.0) - 300 MiB free
            load_tensors: offloaded 25/25 layers to GPU
            load_tensors: CUDA3 model buffer size = 2200 MiB
            """;
        var run = LlamaOcr.ExecutionFromLog(new(GpuLayers: 99, GpuMemoryMiB: 1900), syntheticLog, 123);
        Assert.Equal(2200, run.LogBufferMiB);
        Assert.Equal(300, run.DriverFreeMiBAtLoad);
        Assert.Equal(1900, run.ResourceReferenceMiB);
        Assert.Equal(25, run.GpuLayers);
        Assert.Equal(12, LlamaOcr.ReducedLayerCount(syntheticLog));
        Assert.Null(LlamaOcr.ReducedLayerCount("allocation failure with no reported offload"));
        const string response = """
            {"InvoiceNumber":"01928374652038174652","InvoiceDate":"2026-12-01","TotalAmount":"68.90","BuyerTaxId":"91300000123456789Z","Type":"电子发票(普通发票)","InvoiceCount":"1"}
            """;
        var result = OcrFields.Xiaomi(response, run.Device, completed: true) with { Execution = run };
        Assert.False(result.Failed);
        Assert.Equal(68.90m, result.Fields.TotalAmount);
        Assert.True(OcrFields.Xiaomi(response, run.Device, completed: false).Failed);
    }

    [Fact]
    public void InvalidPaddleBlocksDoNotRemoveOtherEvidence()
    {
        var valid = new OcrBlock("发票号码", .99, [new(1, 1), new(4, 1), new(4, 3), new(1, 3)]);
        var outside = valid with { Polygon = [new(-1, 0), new(4, 0), new(4, 3), new(1, 3)] };
        using var result = JsonSerializer.SerializeToDocument(new { blocks = new object[] { new { Score = "invalid" }, outside, valid } });
        var retained = Assert.Single(PaddleOcr.ReadBlocks(result, new([], 10, 10, 10, 10, 1)));
        Assert.Equal(valid.Text, retained.Text);
        Assert.Equal(valid.Polygon, retained.Polygon);
    }

    [InstalledOcrFact]
    [Trait("Category", "SimulatedOcrWorker")]
    public void TwoPerFileWorkerErrorsDoNotDisableItAndMissingPeerKeepsEvidence()
    {
        var config = Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!;
        var settings = OcrInstallation.Resolve(JsonSerializer.Deserialize<LocalOcrSettings>(File.ReadAllText(config))!,
            Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_INSTALL_DIR"));
        using var folder = new TestFolder();
        var worker = folder.Write("fake-worker.py", """
            import json
            import sys

            def reply(data):
                print(json.dumps(data), flush=True)

            reply({"ready": "CPUExecutionProvider"})
            for number, _ in enumerate(sys.stdin, 1):
                if number <= 2:
                    reply({"error": "simulated per-image failure"})
                else:
                    reply({"blocks": [{"Text": "test evidence", "Score": 0.99,
                                       "Polygon": [{"X": 1, "Y": 1}, {"X": 4, "Y": 1},
                                                   {"X": 4, "Y": 3}, {"X": 1, "Y": 3}]}]})
            """u8.ToArray());
        var configured = settings with { Model = Path.Combine(folder.Root, "missing.gguf") };
        using var ocr = new LocalInvoiceOcr(configured, new PreparedReader(), worker);
        var results = Enumerable.Range(1, 3).Select(_ => ocr.Recognize([1], false, null, "test", default)).ToArray();
        Assert.All(results, result =>
        {
            Assert.Equal(RecognitionState.OcrUnavailable, result.State);
            Assert.True(result.Local!.Xiaomi!.Failed);
            Assert.False(result.IsTrusted);
        });
        Assert.All(results[..2], result => Assert.True(result.Local!.Paddle!.Failed));
        Assert.False(results[2].Local!.Paddle!.Failed);
        Assert.Equal("test evidence", Assert.Single(results[2].Local!.Paddle!.Blocks).Text);
    }

    [InstalledOcrFact]
    [Trait("Category", "SimulatedOcrWorker")]
    public async Task MainWorkerReusesAnEarlyStartupRecoveryAndSeparatesRetryBudgets()
    {
        var config = Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_TEST_CONFIG")!;
        var configured = OcrInstallation.Resolve(JsonSerializer.Deserialize<LocalOcrSettings>(File.ReadAllText(config))!,
            Environment.GetEnvironmentVariable("INVOICE_DESK_OCR_INSTALL_DIR"));
        foreach (string scenario in new[] { "early", "oom-first", "length-first" })
        {
            using var folder = new TestFolder();
            var model = folder.Write("fixture.gguf", Metadata());
            var script = folder.Write("fake-server.py", """
                import json, pathlib, sys
                from http.server import BaseHTTPRequestHandler, HTTPServer

                port, layers, scenario, trace = sys.argv[1:]
                trace = pathlib.Path(trace)
                with trace.open("a") as log:
                    log.write("start " + layers + "\n")
                if layers == "99" and scenario == "early":
                    print("cudaMalloc failed: out of memory", file=sys.stderr, flush=True)
                    raise SystemExit(1)

                print("load_tensors: offloaded " + ("25" if layers == "99" else layers) + "/25 layers to GPU",
                      file=sys.stderr, flush=True)

                class Handler(BaseHTTPRequestHandler):
                    def send_json(self, code, obj):
                        body = json.dumps(obj).encode()
                        self.send_response(code)
                        self.send_header("Content-Length", str(len(body)))
                        self.end_headers()
                        self.wfile.write(body)

                    def do_GET(self):
                        self.send_json(200, {"status": "ok"})

                    def do_POST(self):
                        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
                            parts = []
                            while size := int(self.rfile.readline().strip(), 16):
                                parts.append(self.rfile.read(size))
                                self.rfile.readline()
                            self.rfile.readline()
                            request = json.loads(b"".join(parts))
                        else:
                            request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                        tokens = request["max_tokens"]
                        with trace.open("a") as log:
                            log.write("infer " + layers + " " + str(tokens) + "\n")
                        if layers == "99" and (scenario == "oom-first" or tokens > 8):
                            self.send_json(500, {"error": {"type": "out_of_memory", "backend": "cuda",
                                                          "message": "actual allocation failed (simulated)"}})
                        else:
                            content = json.dumps({"InvoiceNumber": "01928374652038174652", "InvoiceDate": "2026-12-01",
                                                  "TotalAmount": "68.90", "BuyerTaxId": "91300000123456789Z",
                                                  "Type": "电子发票(普通发票)", "InvoiceCount": "1"})
                            self.send_json(200, {"choices": [{"message": {"content": content},
                                                             "finish_reason": "length" if tokens == 8 else "stop"}]})

                HTTPServer(("127.0.0.1", int(port)), Handler).serve_forever()
                """u8.ToArray());
            var trace = Path.Combine(folder.Root, "trace.txt");
            var settings = configured with { Model = model, GpuLayers = 99, MaxTokens = 8, RetryMaxTokens = 384, RetryOom = true };
            using var engine = new LlamaOcr(settings, args =>
            {
                string Get(string name) => args[Array.IndexOf(args, name) + 1];
                return new(settings.Python, ["-I", "-B", "-u", script, Get("--port"), Get("--gpu-layers"), scenario, trace], false, _ => { });
            });
            var page = new OcrPage([1], 1, 1, 1, 1, 1);
            var first = await engine.Read(page, "test", default);
            var second = await engine.Read(page, "test", default);
            Assert.False(first.Failed, string.Join(" ", first.Issues));
            Assert.False(second.Failed, string.Join(" ", second.Issues));
            Assert.Equal(68.90m, first.Fields.TotalAmount);
            Assert.Equal(first.Execution!.ProcessId, second.Execution!.ProcessId);
            Assert.Equal(12, second.Execution.GpuLayers);
            Assert.Contains("8 → 384", first.Execution.RetryReason);
            Assert.Equal(new[] { "start 99", "start 12" }, File.ReadAllLines(trace).Where(line => line.StartsWith("start ")));
            int calls = File.ReadAllLines(trace).Count(line => line.StartsWith("infer "));
            Assert.Equal(scenario == "early" ? 4 : 5, calls);
        }

        static byte[] Metadata()
        {
            using var file = new MemoryStream();
            using var writer = new BinaryWriter(file);
            writer.Write(0x46554747u);
            writer.Write(3u);
            writer.Write(0ul);
            writer.Write(2ul);
            Write("general.architecture");
            writer.Write(8u);
            Write("qwen");
            Write("qwen.block_count");
            writer.Write(4u);
            writer.Write(24u);
            return file.ToArray();

            void Write(string value)
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(value);
                writer.Write((ulong)bytes.Length);
                writer.Write(bytes);
            }
        }
    }

    [Fact]
    public void ChangingEngineOrStartingAnInterruptedTestInvalidatesThePreviousDiagnostic()
    {
        var report = new OcrSettingsDialog.DiagnosticState();
        var settings = new LocalOcrSettings();
        object previous = new();
        report.Complete(settings, "主模型", previous);
        Assert.True(report.IsCurrent(settings, "主模型"));
        Assert.False(report.IsCurrent(settings, "复核模型"));
        Assert.False(report.IsCurrent(settings with { MaxEdge = 5120 }, "主模型"));
        report.Begin();
        Assert.Same(previous, report.Payload);
        Assert.False(report.IsCurrent(settings, "主模型"));
        report.Complete(settings, "复核模型", new object());
        Assert.True(report.IsCurrent(settings, "复核模型"));
    }

    private sealed class PreparedReader : IOcrImageReader
    {
        public OcrPage Read(byte[] snapshot, bool pdf, int maxEdge, CancellationToken token) =>
            new(snapshot, 10, 10, 10, 10, 1);
    }

    [Fact]
    public void AutomaticAndCpuModesAreDistinct()
    {
        var defaults = new LocalOcrSettings();
        Assert.Equal(0, defaults.GpuMemoryMiB);
        Assert.DoesNotContain("--device", LlamaOcr.ServerArguments(defaults, 7070));
        Assert.DoesNotContain("--gpu-layers", LlamaOcr.ServerArguments(defaults, 7070));
        var cpu = defaults with { GpuLayers = 0 };
        cpu.Validate();
        var args = LlamaOcr.ServerArguments(cpu, 7070);
        Assert.Equal("none", args[Array.IndexOf(args, "--device") + 1]);
        Assert.Equal("0", args[Array.IndexOf(args, "--gpu-layers") + 1]);
        Assert.Throws<InvalidDataException>(() => (cpu with { ProjectorOnGpu = true }).Validate());
        (cpu with { Enabled = false, Batch = -123 }).Validate();
    }
}
