namespace EveProxy.Gateway;

public sealed class DeepAiClient(HttpClient http, Account account, DeepAiProduct? product = null, string? machineFingerprint = null, Action<string>? log = null)
{
    // Upstream drops the head of request bodies above about 196,608 bytes without an error
    // (system prompt and earliest turns; reported by DeepAICode2API issue #7). Such requests
    // are still sent, as the official client does, but the local log records the size.
    public const int SilentTruncationBytes = 196608;
    private readonly DeepAiProduct product = product ?? new DeepAiProduct();
    private readonly string instanceId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly string? explicitFingerprint = machineFingerprint;

    private async Task<HttpResponseMessage> SendRawAsync(Func<string, HttpRequestMessage> create, CancellationToken ct)
    {
        using var req = create(explicitFingerprint ?? await DeepAiMachine.DetectAsync(ct));
        try { return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException ex) { throw new UpstreamException(502, "DeepAI Code 上游连接失败，请检查网络。", inner: ex); }
    }

    private ReadOnlyMemory<byte> Payload(JsonObject body, int hint = 512, bool report = true)
    {
        var bytes = SerializeJson(body, hint);
        if (report && bytes.Length > SilentTruncationBytes) log?.Invoke($"DeepAI Code 请求体约 {bytes.Length / 1024} KB，超过上游约 {SilentTruncationBytes / 1024} KB 的已知截断阈值，最早的系统提示或历史可能被上游丢弃。");
        return bytes;
    }

    public async Task<IReadOnlyList<DeepAiModel>> FetchModelsAsync(CancellationToken ct)
    {
        using var resp = await SendRawAsync(fp => product.Request(HttpMethod.Get, "/models", account.AccessToken, instanceId, fp), ct);
        if (!resp.IsSuccessStatusCode) throw (await DeepAiHttp.ReadErrorAsync(resp, ct)).Exception;
        using var json = await DeepAiHttp.ReadJsonAsync(resp, ct);
        var models = ParseModels(json.RootElement);
        return models.Count > 0 ? models : throw new UpstreamException(502, "DeepAI Code 没有返回可识别的模型目录，请检查 Api-Key 或上游状态。");
    }

    internal static IReadOnlyList<DeepAiModel> ParseModels(JsonElement root)
    {
        if (!Prop(root, "models", JsonValueKind.Array, out var list) && !Prop(root, "data", JsonValueKind.Array, out list)) return [];
        var seen = new HashSet<string>(StringComparer.Ordinal); var result = new List<DeepAiModel>();
        foreach (var e in list.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            string id = Text(e, "id").Trim(); if (!ValidModelId(id) || !seen.Add(id)) continue;
            string name = Text(e, "name").Trim(), api = Text(e, "api").Trim(), theos = Text(e, "theosPerRequest").Trim();
            bool? imgs = Prop(e, "input", JsonValueKind.Array, out var inp) ? inp.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == "image") : null;
            result.Add(new(id, name.Length is > 0 and <= 160 && !name.Any(char.IsControl) ? name : id, PositiveInt(e, "contextWindow"), PositiveInt(e, "maxTokens"), api.Length > 0 ? api : null, theos.Length > 0 ? theos : null, Prop(e, "reasoning", JsonValueKind.True, out _), imgs, Prop(e, "premier", JsonValueKind.True, out _)));
        }
        return result;
    }

    // Strictly on-demand balance query (never called automatically in background or before chat).
    public async Task<DeepAiBalance> FetchBalanceAsync(CancellationToken ct)
    {
        using var resp = await SendRawAsync(fp => product.Request(HttpMethod.Get, "/theos", account.AccessToken, instanceId, fp), ct);
        if (!resp.IsSuccessStatusCode) throw (await DeepAiHttp.ReadErrorAsync(resp, ct)).Exception;
        using var json = await DeepAiHttp.ReadJsonAsync(resp, ct); var r = json.RootElement;
        if (r.ValueKind != JsonValueKind.Object || !decimal.TryParse(Text(r, "balance"), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal bal)) throw new UpstreamException(502, "DeepAI Code 额度响应缺少有效余额字段。");
        decimal granted = decimal.TryParse(Text(r, "granted"), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal g) ? g : 0;
        string refAt = Text(r, "refresh_at").Trim();
        return new(decimal.Round(bal, 4, MidpointRounding.AwayFromZero), decimal.Round(granted, 4, MidpointRounding.AwayFromZero), refAt.Length is > 0 and <= 64 && !refAt.Any(char.IsControl) ? refAt : null, PositiveInt(r, "lane_version"), DateTimeOffset.UtcNow);
    }

    private async Task<HttpResponseMessage> OpenChatAsync(JsonObject request, int hint, CancellationToken ct)
    {
        var body = StreamBody(request);
        for (int i = 0; i < 2; i++)
        {
            var payload = Payload(body, hint);
            var resp = await SendRawAsync(fp => { var m = product.Request(HttpMethod.Post, "/chat/completions", account.AccessToken, instanceId, fp, sse: true); m.Content = JsonBody(payload); return m; }, ct);
            if (resp.IsSuccessStatusCode) { if (!string.Equals(resp.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)) { resp.Dispose(); throw new UpstreamException(502, "DeepAI Code 未返回预期的对话事件流。"); } return resp; }
            var err = await DeepAiHttp.ReadErrorAsync(resp, ct); resp.Dispose();
            if (i == 0 && err.BodyRejected) { var san = DeepAiProtocol.SanitizeDesktopChat(body); if (!Payload(san, hint, false).Span.SequenceEqual(payload.Span)) { body = san; continue; } }
            throw err.Exception;
        }
        throw new UpstreamException(502, "DeepAI Code 上游未返回有效响应。");
    }

    private static void CheckChatFrame(JsonElement root) { if (root.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null) throw DeepAiHttp.MapFailure(502, err.ValueKind == JsonValueKind.Object ? Text(err, "code") : ""); }

    public async IAsyncEnumerable<JsonObject> ChatEventsAsync(JsonObject request, [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var resp = await OpenChatAsync(request, 512, cancellation);
        await foreach (var f in GatewaySse.ReadChatObjectsAsync(resp, "DeepAI Code", "DeepAI Code ", CheckChatFrame, cancellation)) yield return f;
    }

    internal async Task StreamChatIntoAsync(JsonObject request, int hint, OpenAiStreamResult result, Action<string, string> onDelta, Func<ValueTask>? flush, CancellationToken ct)
    {
        using var resp = await OpenChatAsync(request, hint, ct);
        await GatewaySse.PumpChatAsync(resp, "DeepAI Code", "DeepAI Code ", false, CheckChatFrame, result, onDelta, flush, ct);
    }

    public async IAsyncEnumerable<JsonObject> ResponsesEventsAsync(JsonObject request, [EnumeratorCancellation] CancellationToken cancellation)
    {
        bool ok = request["stream"] is JsonValue sv && sv.TryGetValue<bool>(out bool st) && st && request["store"] is JsonValue stv && stv.TryGetValue<bool>(out bool sto) && !sto && !string.IsNullOrWhiteSpace(Str(request["instructions"]));
        JsonObject body = ok ? request : (JsonObject)request.DeepClone();
        if (!ok) { body["stream"] = true; body["store"] = false; if (string.IsNullOrWhiteSpace(Str(body["instructions"]))) body["instructions"] = "You are a helpful assistant."; }
        var payload = Payload(body);
        using var resp = await SendRawAsync(fp => { var m = product.Request(HttpMethod.Post, "/responses", account.AccessToken, instanceId, fp, sse: true); m.Content = JsonBody(payload); return m; }, cancellation);
        if (!resp.IsSuccessStatusCode) throw (await DeepAiHttp.ReadErrorAsync(resp, cancellation)).Exception;
        if (!string.Equals(resp.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)) throw new UpstreamException(502, "DeepAI Code 未返回预期的 Responses 事件流。");
        using var stream = await resp.Content.ReadAsStreamAsync(cancellation); bool completed = false;
        await foreach (var (ev, isDone) in GatewaySse.ReadFramesAsync(stream, MaxJsonBytes, "DeepAI Code Responses 单行数据过大。", "DeepAI Code Responses 数据帧过大。", cancellation))
        {
            if (isDone) break;
            var frame = GatewaySse.ParseObject(ev.Span, "DeepAI Code 返回了无效的 Responses 数据帧。");
            string? type = frame["type"]?.ToString(); JsonNode? err = frame["error"] ?? (frame["response"] as JsonObject)?["error"];
            if (type is "error" or "response.failed" || err is not null) throw DeepAiHttp.MapFailure(502, err is JsonObject eo ? eo["code"]?.ToString() ?? "" : "");
            if (type is "response.completed" or "response.incomplete") completed = true;
            yield return frame; if (completed) break;
        }
        if (!completed) throw new UpstreamException(502, "DeepAI Code Responses 回复提前中断，未收到完成事件。");
    }
}
