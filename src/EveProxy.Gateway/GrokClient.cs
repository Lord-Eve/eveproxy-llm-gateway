namespace EveProxy.Gateway;

public sealed class GrokClient
{
    private static readonly Uri ResponsesUri = new("https://cli-chat-proxy.grok.com/v1/responses");
    private static readonly string VersionFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "version.json");
    private static Tuple<DateTime, string>? versionCache;
    private static readonly string[] SafeCodes = ["invalid_argument", "invalid_request", "invalid_request_error", "invalid_value", "unsupported_parameter", "unsupported_value", "model_not_found", "bad_request", "validation_error"];
    private static readonly string[] SafeParams = ["model", "reasoning", "reasoning.effort", "reasoning.summary", "input", "instructions", "tools", "tool_choice", "include", "store", "stream", "max_output_tokens", "text", "text.format", "temperature", "top_p"];
    private readonly HttpClient http; private readonly Account account; private readonly TokenGate<GrokTokens> tokens;
    public GrokReplayCache Replay { get; } = new();

    public GrokClient(HttpClient http, Account account, Action<string, GrokTokens>? persist = null)
    {
        this.http = http; this.account = account; var oauth = new GrokOAuth(http);
        tokens = new(() => account.AccessToken.Length > 0 && account.TokenExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60, ct => oauth.RefreshAsync(account.RefreshToken, ct), t => { account.AccessToken = t.AccessToken; account.RefreshToken = t.RefreshToken; account.TokenExpiresAt = t.ExpiresAt; }, persist == null ? null : t => persist(account.Id, t), "Grok 授权已刷新，但本机保存失败。请停止服务并重新登录。");
    }

    public Task EnsureAccessAsync(CancellationToken ct, bool force = false) => tokens.EnsureAsync(ct, force);

    // 1.0.62 is the local CLI version verified at implementation time; metadata only, never auth.json.
    private static string ReadClientVersion()
    {
        try
        {
            var mtime = File.GetLastWriteTimeUtc(VersionFile); if (mtime.Year <= 1601) return "1.0.62";
            if (versionCache is { Item1: var t, Item2: var cached } && t == mtime) return cached;
            using var j = JsonDocument.Parse(File.ReadAllText(VersionFile)); var r = j.RootElement;
            string? v = r.TryGetProperty("stable_version", out var s) ? s.GetString() : r.TryGetProperty("version", out var vr) ? vr.GetString() : null;
            string ver = Version.TryParse(v, out var parsed) && parsed >= new Version(1, 0, 13) ? parsed.ToString() : "1.0.62";
            versionCache = Tuple.Create(mtime, ver); return ver;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return "1.0.62"; }
    }

    private async Task<HttpResponseMessage> OpenAsync(JsonObject body, CancellationToken ct)
    {
        var payload = SerializeJson(body); string model = body["model"]!.ToString();
        for (int i = 0; i < 2; i++)
        {
            await EnsureAccessAsync(ct, i == 1);
            using var request = new HttpRequestMessage(HttpMethod.Post, ResponsesUri) { Content = JsonBody(payload) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken); request.Headers.Accept.Add(SseAccept);
            request.Headers.Add("x-grok-client-identifier", "deepseek-desktop");
            request.Headers.TryAddWithoutValidation("x-grok-client-version", ReadClientVersion());
            request.Headers.TryAddWithoutValidation("x-xai-token-auth", "xai-grok-cli"); request.Headers.TryAddWithoutValidation("x-authenticateresponse", "authenticate-response");
            request.Headers.TryAddWithoutValidation("x-grok-client-mode", "interactive"); request.Headers.TryAddWithoutValidation("x-grok-model-override", model);
            var resp = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && i == 0) { resp.Dispose(); continue; }
            if (!resp.IsSuccessStatusCode) { int st = (int)resp.StatusCode; using (resp) throw new UpstreamException(st is 400 or 422 or 426 or 429 ? st : st is 401 or 403 ? 401 : 502, st is 401 or 403 ? "Grok 授权、模型权限或订阅资格被拒绝，请确认账号后重新登录。" : st == 429 ? "Grok 额度不足或受到限流，请查看官方账号用量。" : st == 426 ? "Grok 拒绝了客户端协议版本，请更新程序后重试。" : st is 400 or 422 ? $"Grok 上游返回 HTTP {st}，请求参数被拒绝。{await ParameterErrorAsync(resp, ct)}" : $"Grok 上游返回 HTTP {st}，请检查模型可用性或网络。"); }
            if (resp.Content.Headers.ContentType?.MediaType != "text/event-stream") { resp.Dispose(); throw new UpstreamException(502, "Grok 未返回预期的 Responses 事件流。"); }
            return resp;
        }
        throw new UpstreamException(401, "Grok 登录已失效，请重新登录。");
    }

    // Reflect only bounded identifier fields; never log raw bodies, echoed prompts or credentials.
    private static async Task<string> ParameterErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        byte[] bytes; try { bytes = await ReadBytesAsync(resp, 16384, "", ct); } catch (UpstreamException) { return "上游错误响应过大，已省略详情。"; }
        try
        {
            using var json = JsonDocument.Parse(bytes); var err = json.RootElement; if (Prop(err, "error", JsonValueKind.Object, out var n)) err = n; if (err.ValueKind != JsonValueKind.Object) return "";
            var det = new List<string>(); foreach (string f in new[] { "code", "type", "param" }) if (Prop(err, f, JsonValueKind.String, out var v) && v.GetString() is { Length: > 0 and <= 80 } t && (f == "param" ? SafeParams.Contains(t, StringComparer.Ordinal) : SafeCodes.Contains(t, StringComparer.OrdinalIgnoreCase)) && t.All(c => char.IsAsciiLetterOrDigit(c) || "_.[]-".Contains(c))) det.Add(f + "=" + t);
            return det.Count == 0 ? "上游未提供可安全展示的错误字段，请核对模型与参数。" : string.Join("；", det) + "。";
        }
        catch (JsonException) { return "上游未提供可安全展示的错误字段，请核对模型与参数。"; }
    }

    public async IAsyncEnumerable<JsonObject> EventsAsync(JsonObject request, [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var resp = await OpenAsync(request, cancellation); using var stream = await resp.Content.ReadAsStreamAsync(cancellation); bool complete = false;
        await foreach (var (ev, isDone) in GatewaySse.ReadFramesAsync(stream, MaxJsonBytes, "Grok 响应数据帧过大。", "Grok 响应数据帧过大。", cancellation))
        {
            if (isDone) continue; var frame = GatewaySse.ParseObject(ev.Span, "Grok 返回了无效的 Responses 数据帧。"); string? type = frame["type"]?.ToString();
            if (type is "error" or "response.failed" or "response.incomplete") throw new UpstreamException(502, "Grok 对话未成功完成，请检查账号额度、模型权限或请求内容。");
            complete = type == "response.completed"; yield return frame; if (complete) break;
        }
        if (!complete) throw new UpstreamException(502, "Grok 响应提前中断，未收到完成事件；没有下发工具调用。");
    }

    private static bool TryReadDelta(ReadOnlySpan<byte> utf8, out string type, out string delta)
    {
        type = ""; delta = "";
        try
        {
            var r = new Utf8JsonReader(utf8); if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return false;
            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
            {
                if (r.ValueTextEquals("type"u8)) { if (!r.Read() || r.TokenType != JsonTokenType.String) return false; type = r.GetString()!; }
                else if (r.ValueTextEquals("delta"u8)) { if (!r.Read()) return false; if (r.TokenType == JsonTokenType.String) delta = r.GetString()!; else if (r.TokenType != JsonTokenType.Null) r.Skip(); }
                else { if (!r.Read()) return false; r.Skip(); }
            }
            return type is "response.output_text.delta" or "response.reasoning_summary_text.delta" or "response.reasoning_text.delta";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }

    internal async Task StreamRawAsync(JsonObject request, Action<ReadOnlyMemory<byte>, string?, string?, JsonObject?> onFrame, Func<ValueTask>? flush, CancellationToken ct)
    {
        using var resp = await OpenAsync(request, ct); using var stream = await resp.Content.ReadAsStreamAsync(ct); bool complete = false;
        await GatewaySse.ReadLoopAsync(stream, MaxJsonBytes, "Grok 响应数据帧过大。", "Grok 响应数据帧过大。", (payload, isDone) =>
        {
            if (isDone) return true;
            if (TryReadDelta(payload.Span, out string dt, out string dv)) { onFrame(payload, dt, dv, null); return true; }
            using var doc = ParseDoc(payload, "Grok 返回了无效的 Responses 数据帧。");
            string? type = Prop(doc.RootElement, "type", JsonValueKind.String, out var t) ? t.GetString() : null;
            if (type is "error" or "response.failed" or "response.incomplete") throw new UpstreamException(502, "Grok 对话未成功完成，请检查账号额度、模型权限或请求内容。");
            complete = type == "response.completed";
            JsonObject? doneResp = complete ? (Prop(doc.RootElement, "response", JsonValueKind.Object, out var r) ? JsonSerializer.Deserialize<JsonObject>(r) : throw new UpstreamException(502, "Grok 完成事件缺少回复对象。")) : null;
            onFrame(payload, type, null, doneResp); return !complete;
        }, flush, ct);
        if (!complete) throw new UpstreamException(502, "Grok 响应提前中断，未收到完成事件；没有下发工具调用。");
    }
}
