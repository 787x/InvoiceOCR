using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Invoice.Core;

public enum RecognitionMode { Smart, CloudFirst, LocalOnly }
public enum CloudProvider { MiMo, DeepSeek, Compatible }
public enum CloudThinking { Automatic, Off, On, ProviderDefault }
public enum MultiInvoiceHandling { ExportOnly, Split }

public record CloudModel(CloudProvider Provider = CloudProvider.Compatible, string BaseUrl = "", string Model = "",
    string ApiKey = "", CloudThinking Thinking = CloudThinking.Automatic, string? ReasoningEffort = null,
    double? Temperature = null, double? TopP = null, int? OutputTokens = null, string? TokenParameter = null,
    bool? JsonMode = null, bool Stream = false, string? ExtraJson = null, string? Prompt = null,
    int TimeoutSeconds = 90, int Retries = 2, int PagesPerRequest = 4, int ImageEdge = 2400)
{
    public static CloudModel Preset(CloudProvider provider, string model = "") => provider switch
    {
        CloudProvider.MiMo => new(provider, "https://api.xiaomimimo.com/v1", model == "" ? "mimo-v2.6-flash" : model),
        CloudProvider.DeepSeek => new(provider, "https://api.deepseek.com", model == "" ? "deepseek-flash" : model),
        _ => new()
    };

    [JsonIgnore] public bool Configured => !string.IsNullOrWhiteSpace(Model) && !string.IsNullOrWhiteSpace(BaseUrl);
    [JsonIgnore] internal string Fingerprint => InvoiceClassification.Digest(new
    {
        Provider, BaseUrl, Model, Thinking, ReasoningEffort, Temperature, TopP, OutputTokens, TokenParameter,
        JsonMode, ExtraJson, Prompt, ImageEdge, PagesPerRequest
    });

    public Uri Endpoint()
    {
        if (!Configured || !Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http"))
            throw new ArgumentException("请设置有效的 HTTP(S) API 地址和模型名称。");
        var builder = new UriBuilder(uri);
        string path = uri.AbsolutePath.TrimEnd('/');
        builder.Path = path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? path : path + "/chat/completions";
        return builder.Uri;
    }

    public void Validate()
    {
        _ = Endpoint();
        if (TimeoutSeconds <= 0 || Retries < 0 || PagesPerRequest <= 0 || ImageEdge <= 0 || OutputTokens <= 0)
            throw new ArgumentException("超时、图像尺寸、输出长度和每批页数需大于零，重试次数可为零。");
        _ = Overrides();
    }

    internal JsonObject Overrides() => string.IsNullOrWhiteSpace(ExtraJson) ? new() :
        JsonNode.Parse(ExtraJson) as JsonObject ?? throw new ArgumentException("自定义请求参数必须是 JSON 对象。");
}

public record CloudSettings(CloudModel? Primary = null, CloudModel? Backup = null, int Concurrency = 2);
public record InvoiceLocation(int Page, double[]? Box = null, bool Attachment = false, int? Rotation = null)
{
    [JsonIgnore] public bool HasRegion => Box is { Length: 4 } b && b.All(x => double.IsFinite(x) && x is >= 0 and <= 1) &&
        b[0] < b[2] && b[1] < b[3];

    // Angles are additional clockwise turns after PDFium /Rotate or normalized EXIF orientation.
    public InvoiceLocation RotateTo(int degrees)
    {
        int target = (degrees % 360 + 360) % 360;
        int delta = ((target - (Rotation ?? 0)) % 360 + 360) % 360;
        if (!HasRegion || delta == 0) return this with { Rotation = target };
        var b = Box!;
        return this with { Rotation = target, Box = delta switch
        {
            90 => [1 - b[3], b[0], 1 - b[1], b[2]],
            180 => [1 - b[2], 1 - b[3], 1 - b[0], 1 - b[1]],
            270 => [b[1], 1 - b[2], b[3], 1 - b[0]],
            _ => throw new ArgumentException("发票区域仅支持按 90 度旋转。", nameof(degrees))
        } };
    }

}

internal sealed class CloudRequestException(string message, bool configuration = false, bool split = false) : IOException(message)
{
    public bool Configuration { get; } = configuration;
    public bool Split { get; } = split;
}

public sealed class CloudLlmClient
{
    private static readonly HttpClient Shared = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient http;
    private readonly SemaphoreSlim slots;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> configurationErrors = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> retryUntil = new();
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public CloudLlmClient(int concurrency = 2, HttpClient? httpClient = null)
    {
        slots = new(Math.Max(1, concurrency));
        http = httpClient ?? Shared;
    }

    private static string ConnectionKey(CloudModel model) => model.Fingerprint + "/" + InvoiceClassification.Digest(model.ApiKey);
    internal string? ConfigurationError(CloudModel model) => configurationErrors.GetValueOrDefault(ConnectionKey(model));
    internal void BeginOperation() => configurationErrors.Clear();

    public async Task<JsonObject> RequestAsync(CloudModel model, string prompt, IReadOnlyList<OcrPage> pages,
        bool complex, CancellationToken token)
    {
        model.Validate();
        int? output = model.OutputTokens ?? (model.Provider == CloudProvider.Compatible ? null : 4096);
        await slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var endpoint = model.Endpoint();
            string key = ConnectionKey(model);
            string hostKey = endpoint.GetLeftPart(UriPartial.Authority) + "/" + InvoiceClassification.Digest(model.ApiKey);
            for (int attempt = 0; ; attempt++)
            {
                if (configurationErrors.TryGetValue(key, out string? problem))
                    throw new CloudRequestException(problem, configuration: true);
                try
                {
                    long delay = retryUntil.GetValueOrDefault(hostKey) - Environment.TickCount64;
                    if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), token).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(model.TimeoutSeconds));
                    var ct = timeout.Token;
                    byte[] body = JsonSerializer.SerializeToUtf8Bytes(Build(model, prompt, pages, complex, output), WireJson);
                    if (endpoint.Host == "api.deepseek.com" && (body.Length > 48 * 1024 * 1024 || pages.Count > 600 ||
                        pages.Any(p => p.Png.Length > 32 * 1024 * 1024 || Math.Max(p.Width, p.Height) > (pages.Count >= 15 ? 4096 : 8192))))
                        throw new CloudRequestException("图片请求超出 DeepSeek 图像接口限制。", split: true);
                    if (endpoint.Host == "api.xiaomimimo.com" && pages.Any(p => 4L * ((p.Png.Length + 2L) / 3) > 50_000_000))
                        throw new CloudRequestException("图片 Base64 数据超出 MiMo 图像接口限制。", split: true);
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new ByteArrayContent(body)
                    };
                    request.Content.Headers.ContentType = new("application/json");
                    if (!string.IsNullOrWhiteSpace(model.ApiKey))
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", model.ApiKey.Trim());
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                    {
                        if (attempt >= model.Retries)
                            throw new CloudRequestException($"云端服务暂时不可用（HTTP {(int)response.StatusCode}）。");
                        var after = response.Headers.RetryAfter;
                        var wait = after?.Delta ?? (after?.Date - DateTimeOffset.UtcNow) ?? Backoff(attempt);
                        if (response.StatusCode == HttpStatusCode.TooManyRequests)
                            retryUntil.AddOrUpdate(hostKey, Environment.TickCount64 + (long)wait.TotalMilliseconds,
                                (_, old) => Math.Max(old, Environment.TickCount64 + (long)wait.TotalMilliseconds));
                        else if (wait > TimeSpan.Zero) await Task.Delay(wait, token).ConfigureAwait(false);
                        continue;
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        string details = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        bool size = response.StatusCode == HttpStatusCode.RequestEntityTooLarge ||
                            response.StatusCode == HttpStatusCode.BadRequest &&
                            new[] { "context", "image limit", "too many", "too large", "request size", "max_tokens", "max_completion_tokens" }
                                .Any(term => details.Contains(term, StringComparison.OrdinalIgnoreCase));
                        bool setup = !size && ((int)response.StatusCode is >= 300 and < 400 ||
                            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.PaymentRequired ||
                            response.StatusCode == HttpStatusCode.BadRequest &&
                            new[] { "model_not_found", "unknown parameter", "unrecognized request argument", "invalid api key" }
                                .Any(term => details.Contains(term, StringComparison.OrdinalIgnoreCase)));
                        string reason = $"云端请求失败（HTTP {(int)response.StatusCode}，{model.Model}）。";
                        if (setup) configurationErrors.TryAdd(key, reason);
                        throw new CloudRequestException(reason, setup, size || pages.Count > 1 && response.StatusCode == HttpStatusCode.BadRequest);
                    }
                    var (answer, truncated) = await ReadAnswer(response, ct).ConfigureAwait(false);
                    if (truncated)
                    {
                        if (attempt >= model.Retries) throw new CloudRequestException("云端输出被截断。", split: true);
                        string tokenParameter = TokenParameter(model);
                        var overrides = model.Overrides();
                        if (overrides.ContainsKey(tokenParameter) || overrides.ContainsKey("max_tokens") ||
                            overrides.ContainsKey("max_completion_tokens"))
                            throw new CloudRequestException("云端输出被截断，当前输出长度由自定义参数固定。", split: true);
                        int limit = ProviderOutputLimit(endpoint, model);
                        int next = (int)Math.Min(limit, 2L * (output ?? 4096));
                        if (output is int current && next <= current)
                            throw new CloudRequestException("云端输出达到接口长度上限。", split: true);
                        output = next;
                        continue;
                    }
                    answer = answer.Trim();
                    if (answer.StartsWith("```", StringComparison.Ordinal) && answer.EndsWith("```", StringComparison.Ordinal) && answer.IndexOf('\n') is > 0 and var line)
                        answer = answer[(line + 1)..^3];
                    return JsonNode.Parse(answer) as JsonObject ?? throw new JsonException();
                }
                catch (Exception ex) when (ex is JsonException or HttpRequestException || ex is OperationCanceledException && !token.IsCancellationRequested)
                {
                    if (attempt >= model.Retries)
                    {
                        bool setup = ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError };
                        string reason = ex switch
                        {
                            JsonException => "云端最终回答缺少有效的 JSON 对象。",
                            HttpRequestException => "无法连接云端 API。",
                            _ => "云端识别超时。"
                        };
                        if (setup) configurationErrors.TryAdd(key, reason);
                        throw new CloudRequestException(reason, setup, split: ex is JsonException or OperationCanceledException);
                    }
                    await Task.Delay(Backoff(attempt), token).ConfigureAwait(false);
                }
            }
        }
        finally { slots.Release(); }
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(500 * Math.Pow(2, Math.Min(attempt, 6)) + Random.Shared.Next(250));

    private static string TokenParameter(CloudModel model) =>
        model.TokenParameter ?? (model.Provider == CloudProvider.MiMo ? "max_completion_tokens" : "max_tokens");

    private static int ProviderOutputLimit(Uri endpoint, CloudModel model) => (endpoint.Host, model.Provider) switch
    {
        ("api.xiaomimimo.com", CloudProvider.MiMo) => 131_072,
        ("api.deepseek.com", CloudProvider.DeepSeek) => 393_216,
        _ => int.MaxValue
    };

    private static JsonObject Build(CloudModel model, string prompt, IReadOnlyList<OcrPage> pages, bool complex, int? output)
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt });
        foreach (var page in pages)
        {
            content.Add(new JsonObject { ["type"] = "text", ["text"] = $"来源页/帧 {page.Page}" });
            content.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject
                { ["url"] = "data:image/png;base64," + Convert.ToBase64String(page.Png) } });
        }
        var body = new JsonObject
        {
            ["model"] = model.Model.Trim(), ["stream"] = model.Stream,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content })
        };
        bool thinking = model.Thinking == CloudThinking.On || model.Thinking == CloudThinking.Automatic && complex;
        var overrides = model.Overrides();
        bool providerThinking = overrides["thinking"] is JsonObject option && option["type"] is JsonValue type &&
            type.TryGetValue<string>(out string? label) && label is "enabled" or "disabled"
            ? label == "enabled" : thinking || model.Thinking == CloudThinking.ProviderDefault;
        if (model.Provider != CloudProvider.Compatible && model.Thinking != CloudThinking.ProviderDefault)
            body["thinking"] = new JsonObject { ["type"] = thinking ? "enabled" : "disabled" };
        if (model.ReasoningEffort is { Length: > 0 } effort && model.Provider != CloudProvider.MiMo &&
            (model.Provider == CloudProvider.Compatible || providerThinking))
            body["reasoning_effort"] = effort;
        bool temperatureActive = model.Provider == CloudProvider.Compatible || !providerThinking;
        string modelId = model.Model.Trim();
        bool topPActive = model.Provider switch
        {
            CloudProvider.MiMo => !providerThinking,
            CloudProvider.DeepSeek when modelId is "deepseek-flash" or "deepseek-v4-flash-vision-exp" => providerThinking,
            CloudProvider.DeepSeek when modelId == "deepseek-v4-pro" => !providerThinking,
            _ => true
        };
        if (model.Temperature is double temperature && temperatureActive) body["temperature"] = temperature;
        if (model.TopP is double topP && topPActive) body["top_p"] = topP;
        if (output is int max) body[TokenParameter(model)] = max;
        if (model.JsonMode ?? model.Provider != CloudProvider.Compatible)
            body["response_format"] = new JsonObject { ["type"] = "json_object" };
        foreach (var (name, value) in overrides) body[name] = value?.DeepClone();
        return body;
    }

    private static async Task<(string Content, bool Truncated)> ReadAnswer(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            return Parse(document.RootElement, "message");
        }
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false));
        var final = new StringBuilder();
        bool truncated = false;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string data = line[5..].Trim();
            if (data == "[DONE]") break;
            using var chunk = JsonDocument.Parse(data);
            var (text, limited) = Parse(chunk.RootElement, "delta");
            final.Append(text);
            truncated |= limited;
        }
        return (final.ToString(), truncated);

        static (string Content, bool Truncated) Parse(JsonElement root, string member)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0 || choices[0].ValueKind != JsonValueKind.Object)
                return ("", false);
            var choice = choices[0];
            bool limited = choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String && reason.GetString() == "length";
            string text = choice.TryGetProperty(member, out var message) && message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("content", out var content) ? content.ValueKind switch
                {
                    JsonValueKind.String => content.GetString()!,
                    JsonValueKind.Array => string.Concat(content.EnumerateArray().Where(part => part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() is "text" or "output_text" &&
                        part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String).Select(part => part.GetProperty("text").GetString())),
                    _ => ""
                } : "";
            return (text, limited);
        }
    }
}
