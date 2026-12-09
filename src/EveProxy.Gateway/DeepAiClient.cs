using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using EveProxy.Core;

namespace EveProxy.Gateway;

public sealed class DeepAiClient(HttpClient http, Account account, DeepAiProduct? product = null, string? machineFingerprint = null, Action<string>? log = null)
{
    // Upstream drops the head of request bodies above about 196,608 bytes without an error
    // (system prompt and earliest turns; reported by DeepAICode2API issue #7). Such requests
    // are still sent, as the official client does, but the local log records the size.
    public const int SilentTruncationBytes = 196608;
    // Base64 images make bodies large: write them once as UTF-8 and keep '+' unescaped.
    private static readonly JsonSerializerOptions UpstreamJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly DeepAiProduct product = product ?? new DeepAiProduct();
    private readonly string instanceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly string? explicitFingerprint = machineFingerprint;

    private async Task<HttpResponseMessage> SendRawAsync(Func<string, HttpRequestMessage> create, CancellationToken cancellation)
    {
        string fingerprint = explicitFingerprint ?? await DeepAiMachine.DetectAsync(cancellation);
        using var request = create(fingerprint);
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation); }
        catch (HttpRequestException ex) { throw new UpstreamException(502, "DeepAI Code 上游连接失败，请检查网络。", inner: ex); }
    }

    private byte[] Payload(JsonObject body, bool report = true)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(body, UpstreamJson);
        if (report && payload.Length > SilentTruncationBytes)
            log?.Invoke($"DeepAI Code 请求体约 {payload.Length / 1024} KB，超过上游约 {SilentTruncationBytes / 1024} KB 的已知截断阈值，最早的系统提示或历史可能被上游丢弃。");
        return payload;
    }

    private static ByteArrayContent JsonContent(byte[] payload)
    {
        var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    public async Task<IReadOnlyList<DeepAiModel>> FetchModelsAsync(CancellationToken cancellation)
    {
        using var response = await SendRawAsync(fp => product.Request(HttpMethod.Get, "/models", account.AccessToken, instanceId, fp), cancellation);
        if (!response.IsSuccessStatusCode) throw (await DeepAiHttp.ReadErrorAsync(response, cancellation)).Exception;
        using var json = await DeepAiHttp.ReadJsonAsync(response, cancellation);
        var models = ParseModels(json.RootElement);
        if (models.Count == 0) throw new UpstreamException(502, "DeepAI Code 没有返回可识别的模型目录，请检查 Api-Key 或上游状态。");
        return models;
    }

    internal static IReadOnlyList<DeepAiModel> ParseModels(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return [];
        JsonElement list = default;
        if (root.TryGetProperty("models", out var declared) && declared.ValueKind == JsonValueKind.Array) list = declared;
        else if (root.TryGetProperty("data", out var fallback) && fallback.ValueKind == JsonValueKind.Array) list = fallback;
        else return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<DeepAiModel>();
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            string id = DeepAiHttp.Text(entry, "id").Trim();
            if (!ValidModelId(id) || !seen.Add(id)) continue;
            string name = DeepAiHttp.Text(entry, "name").Trim();
            string safeName = name.Length is > 0 and <= 160 && !name.Any(char.IsControl) ? name : id;
            int? contextWindow = PositiveInt(entry, "contextWindow");
            int? maxTokens = PositiveInt(entry, "maxTokens");
            string api = DeepAiHttp.Text(entry, "api").Trim();
            string theos = DeepAiHttp.Text(entry, "theosPerRequest").Trim();
            bool reasoning = entry.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.True;
            bool? images = entry.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Array
                ? input.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == "image")
                : null;
            bool premier = entry.TryGetProperty("premier", out var p) && p.ValueKind == JsonValueKind.True;
            result.Add(new(id, safeName, contextWindow, maxTokens, api.Length > 0 ? api : null, theos.Length > 0 ? theos : null, reasoning, images, premier));
        }
        return result;
    }

    private static int? PositiveInt(JsonElement entry, string name)
        => entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number > 0 ? number : null;

    private static bool ValidModelId(string id)
        => id.Length is > 0 and <= 160 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');

    // Strictly on-demand balance query (never called automatically in background or before chat).
    public async Task<DeepAiBalance> FetchBalanceAsync(CancellationToken cancellation)
    {
        using var response = await SendRawAsync(fp => product.Request(HttpMethod.Get, "/theos", account.AccessToken, instanceId, fp), cancellation);
        if (!response.IsSuccessStatusCode) throw (await DeepAiHttp.ReadErrorAsync(response, cancellation)).Exception;
        using var json = await DeepAiHttp.ReadJsonAsync(response, cancellation);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new UpstreamException(502, "DeepAI Code 额度响应格式无效。");
        string balanceText = DeepAiHttp.Text(root, "balance");
        if (!decimal.TryParse(balanceText, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal balance))
            throw new UpstreamException(502, "DeepAI Code 额度响应缺少有效余额字段。");
        string grantedText = DeepAiHttp.Text(root, "granted");
        decimal granted = decimal.TryParse(grantedText, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsedGranted) ? parsedGranted : 0;
        string refreshAt = DeepAiHttp.Text(root, "refresh_at").Trim();
        int? laneVersion = PositiveInt(root, "lane_version");
        return new(decimal.Round(balance, 4, MidpointRounding.AwayFromZero), decimal.Round(granted, 4, MidpointRounding.AwayFromZero),
            refreshAt.Length > 0 && refreshAt.Length <= 64 && !refreshAt.Any(char.IsControl) ? refreshAt : null, laneVersion, DateTimeOffset.UtcNow);
    }

    public async IAsyncEnumerable<JsonObject> ChatEventsAsync(JsonObject request, [EnumeratorCancellation] CancellationToken cancellation)
    {
        JsonObject body = (JsonObject)request.DeepClone();
        body["stream"] = true;
        HttpResponseMessage? response = null;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                byte[] upstreamBody = Payload(body);
                response = await SendRawAsync(fp =>
                {
                    var message = product.Request(HttpMethod.Post, "/chat/completions", account.AccessToken, instanceId, fp);
                    message.Headers.Accept.Clear();
                    message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    message.Content = JsonContent(upstreamBody);
                    return message;
                }, cancellation);
                if (response.IsSuccessStatusCode) break;
                var error = await DeepAiHttp.ReadErrorAsync(response, cancellation);
                response.Dispose();
                response = null;
                if (attempt == 0 && error.BodyRejected)
                {
                    var sanitized = DeepAiProtocol.SanitizeDesktopChat(body);
                    if (!Payload(sanitized, false).AsSpan().SequenceEqual(upstreamBody))
                    {
                        body = sanitized;
                        continue;
                    }
                }
                throw error.Exception;
            }
            if (response == null) throw new UpstreamException(502, "DeepAI Code 上游未返回有效响应。");
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                throw new UpstreamException(502, "DeepAI Code 未返回预期的对话事件流。");

            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation), Encoding.UTF8);
            var buffer = new StringBuilder();
            bool finished = false, done = false;
            int total = 0;
            while (true)
            {
                string? line = await reader.ReadLineAsync(cancellation);
                if (line != null && line.Length > 0)
                {
                    total += line.Length;
                    if (line.Length > DeepAiHttp.MaxJsonBytes || total > 16 * 1024 * 1024)
                        throw new UpstreamException(502, "DeepAI Code 对话事件流过大。");
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                        buffer.Append(line[5..].TrimStart()).Append('\n');
                    if (buffer.Length > DeepAiHttp.MaxJsonBytes)
                        throw new UpstreamException(502, "DeepAI Code 对话数据帧过大。");
                    continue;
                }
                string payload = buffer.ToString().TrimEnd('\n');
                buffer.Clear();
                if (payload == "[DONE]") { done = true; break; }
                if (payload.Length > 0)
                {
                    JsonObject frame;
                    try { frame = JsonNode.Parse(payload) as JsonObject ?? throw new JsonException(); }
                    catch (JsonException) { throw new UpstreamException(502, "DeepAI Code 返回了无效的对话数据帧。"); }
                    if (frame["error"] is JsonNode errorNode)
                    {
                        string code = errorNode is JsonObject err ? err["code"]?.ToString() ?? "" : "";
                        throw DeepAiHttp.MapFailure(502, code);
                    }
                    if (frame["choices"] is JsonArray choices)
                        foreach (var choice in choices.OfType<JsonObject>())
                            if (choice["finish_reason"] is JsonValue value && value.TryGetValue<string>(out var reason) && !string.IsNullOrEmpty(reason))
                                finished = true;
                    yield return frame;
                }
                if (line == null) break;
            }
            if (!finished || !done) throw new UpstreamException(502, "DeepAI Code 回复提前中断，未收到完整结束标记。");
        }
        finally
        {
            response?.Dispose();
        }
    }

    public async IAsyncEnumerable<JsonObject> ResponsesEventsAsync(JsonObject request, [EnumeratorCancellation] CancellationToken cancellation)
    {
        JsonObject body = (JsonObject)request.DeepClone();
        body["stream"] = true;
        body["store"] = false;
        if (string.IsNullOrWhiteSpace(body["instructions"]?.GetValue<string>()))
            body["instructions"] = "You are a helpful assistant.";
        byte[] upstreamBody = Payload(body);
        using var response = await SendRawAsync(fp =>
        {
            var message = product.Request(HttpMethod.Post, "/responses", account.AccessToken, instanceId, fp);
            message.Headers.Accept.Clear();
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            message.Content = JsonContent(upstreamBody);
            return message;
        }, cancellation);
        if (!response.IsSuccessStatusCode) throw (await DeepAiHttp.ReadErrorAsync(response, cancellation)).Exception;
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            throw new UpstreamException(502, "DeepAI Code 未返回预期的 Responses 事件流。");

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellation), Encoding.UTF8);
        var buffer = new StringBuilder();
        bool completed = false;
        int total = 0;
        while (true)
        {
            string? line = await reader.ReadLineAsync(cancellation);
            if (line != null && line.Length > 0)
            {
                total += line.Length;
                if (line.Length > DeepAiHttp.MaxJsonBytes || total > 16 * 1024 * 1024)
                    throw new UpstreamException(502, "DeepAI Code Responses 事件流过大。");
                if (line.StartsWith("data:", StringComparison.Ordinal))
                    buffer.Append(line[5..].TrimStart()).Append('\n');
                if (buffer.Length > DeepAiHttp.MaxJsonBytes)
                    throw new UpstreamException(502, "DeepAI Code Responses 数据帧过大。");
                continue;
            }
            string payload = buffer.ToString().TrimEnd('\n');
            buffer.Clear();
            if (payload == "[DONE]") break;
            if (payload.Length > 0)
            {
                JsonObject frame;
                try { frame = JsonNode.Parse(payload) as JsonObject ?? throw new JsonException(); }
                catch (JsonException) { throw new UpstreamException(502, "DeepAI Code 返回了无效的 Responses 数据帧。"); }
                string? type = frame["type"]?.ToString();
                JsonNode? errorNode = frame["error"] ?? (frame["response"] as JsonObject)?["error"];
                if (type is "error" or "response.failed" || errorNode is not null)
                {
                    string code = errorNode is JsonObject err ? err["code"]?.ToString() ?? "" : "";
                    throw DeepAiHttp.MapFailure(502, code);
                }
                if (type is "response.completed" or "response.incomplete") completed = true;
                yield return frame;
                if (completed) break;
            }
            if (line == null) break;
        }
        if (!completed) throw new UpstreamException(502, "DeepAI Code Responses 回复提前中断，未收到完成事件。");
    }
}
