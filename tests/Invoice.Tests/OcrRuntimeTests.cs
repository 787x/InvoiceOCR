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
    public void ExplicitConflictsWithInheritedBackendParametersAreReported()
    {
        var env = new Dictionary<string, string?> { ["LLAMA_ARG_N_GPU_LAYERS"] = "all", ["GGML_CUDA_FORCE_MMQ"] = "1" };
        LlamaOcr.CheckEnvironmentConflicts(LlamaOcr.ServerArguments(new(), 7070), env);
        var manual = LlamaOcr.ServerArguments(new(GpuLayers: 12), 7070);
        Assert.Contains("LLAMA_ARG_N_GPU_LAYERS", Assert.Throws<InvalidDataException>(
            () => LlamaOcr.CheckEnvironmentConflicts(manual, env)).Message);
        Assert.Equal("all", env["LLAMA_ARG_N_GPU_LAYERS"]);
        Assert.Equal("1", env["GGML_CUDA_FORCE_MMQ"]);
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
