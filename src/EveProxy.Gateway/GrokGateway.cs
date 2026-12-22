namespace EveProxy.Gateway;

public sealed class GrokGateway : ILocalGateway
{
    private static readonly byte[] ModelsJson = JsonSerializer.SerializeToUtf8Bytes(new { @object = "list", data = GrokProtocol.Models.Select(id => new { id, @object = "model", owned_by = "xai-cli-preset", free = ModelCosts.ForChannel(Providers.Grok).ToFlag() }).ToArray() });
    private readonly Settings settings;
    private readonly HttpClient http;
    private readonly GrokClient client;
    private readonly Action<string>? log;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Queue<DateTimeOffset> requests = new();
    private WebApplication? app;
    private bool ready;
    private int state, total, success, failed, waiting;
    public bool IsRunning => app != null && !lifetime.IsCancellationRequested;

    public GrokGateway(Settings settings, Action<string, GrokTokens>? persist = null, Action<string>? log = null, HttpMessageHandler? handler = null)
    {
        settings.Validate(); Arg(settings.Provider == Providers.Grok, "Grok 服务需要选择 Grok 平台。");
        this.settings = settings.Clone(); this.log = log;
        http = CreateClient(settings.ProxyUrl, TimeSpan.FromMinutes(3), handler);
        client = new(http, this.settings.Accounts.Single(a => a.Provider == Providers.Grok && a.Enabled), persist);
    }

    public async Task StartAsync(CancellationToken cancellation = default)
    {
        if (app != null) throw new InvalidOperationException("Grok 服务已启动。");
        app = GatewayHost.BuildLoopbackServer(settings.Port, HandleAsync, GatewayImages.MaxRequestBytes);
        try { await app.StartAsync(cancellation); await client.EnsureAccessAsync(cancellation); ready = true; log?.Invoke("Grok 本地 API 已启动，授权已载入；真实模型权限与订阅额度请单独测试。"); }
        catch { await DisposeAsync(); throw; }
    }

    public JsonElement Status(string resource) => GatewayHost.FormatSingleSlotStatus(resource, Volatile.Read(ref total), Volatile.Read(ref success), Volatile.Read(ref failed), Volatile.Read(ref state));

    private async Task HandleAsync(HttpContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token); cancellation.CancelAfter(TimeSpan.FromMinutes(3));
        bool acquired = false, counted = false;
        try
        {
            if (!await GatewayHost.CheckLocalAccessAsync(context, settings.ApiKey, ready, "Grok 服务尚未就绪。", "grok_error", cancellation.Token)) return;
            var (handled, native) = await GatewayHost.TryRouteAsync(context, ModelsJson, true, "grok_error", cancellation.Token);
            if (handled) return;
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellation.Token);
            var input = document.RootElement; bool stream = GrokProtocol.Streaming(input);
            if (Volatile.Read(ref state) == 3) { await OpenAiSse.WriteErrorAsync(context, 503, "grok_error", "Grok 授权或订阅资格已被拒绝，请停止服务并重新登录或选择有权限的模型。", cancellation.Token); return; }
            if (Interlocked.Increment(ref waiting) > 8) { Interlocked.Decrement(ref waiting); await OpenAiSse.WriteErrorAsync(context, 429, "grok_error", "Grok 请求队列已满。", cancellation.Token); return; }
            try { await gate.WaitAsync(cancellation.Token); acquired = true; } finally { Interlocked.Decrement(ref waiting); }
            // Re-check after acquiring the gate: a concurrent request may have invalidated the slot while we waited.
            if (Volatile.Read(ref state) == 3) { await OpenAiSse.WriteErrorAsync(context, 503, "grok_error", "Grok 授权或订阅资格已被拒绝，请停止服务并重新登录或选择有权限的模型。", cancellation.Token); return; }
            // Conversion and replay cache access are serialized with upstream requests.
            var request = native ? GrokProtocol.Native(input) : GrokProtocol.Chat(input, client.Replay);
            if (!GatewayHost.TryConsumeHourlyQuota(requests, settings.HourlyQuota)) { await OpenAiSse.WriteErrorAsync(context, 429, "grok_error", "已达到本机每账号每小时请求上限。", cancellation.Token); return; }
            Interlocked.Increment(ref total); counted = true; Volatile.Write(ref state, 1);

            string id = "chatcmpl-" + Guid.NewGuid().ToString("N"), model = request["model"]!.ToString();
            long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            byte[] prefix = stream && !native ? OpenAiSse.ChunkPrefix(id, created, model) : [];
            var emittedText = new StringBuilder(); var emittedReasoning = new StringBuilder();
            bool started = false, dirty = false; GrokCompletion? completed = null;
            void StartStream() { if (started) return; started = true; OpenAiSse.PrepareStreamHeaders(context); if (!native) OpenAiSse.WriteRoleChunk(context.Response.BodyWriter, prefix); }
            ValueTask Flush() { if (!dirty) return ValueTask.CompletedTask; dirty = false; return OpenAiSse.FlushAsync(context, cancellation.Token); }
            await client.StreamRawAsync(request, (raw, type, delta, doneResp) =>
            {
                if (doneResp != null) { try { completed = GrokProtocol.Complete(request, doneResp); } catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException) { throw new UpstreamException(502, "Grok 完成事件格式无效，请检查上游协议是否变化。"); } if (!native) client.Replay.Save(request, completed); }
                if (!stream) return;
                if (native) { StartStream(); OpenAiSse.WriteRawFrame(context.Response.BodyWriter, raw.Span); dirty = true; return; }
                if (delta != null && type == "response.output_text.delta") { emittedText.Append(delta); if (emittedText.Length > 1024 * 1024) throw new UpstreamException(502, "Grok 回复过长。"); StartStream(); OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"content\":"u8, delta); dirty = true; }
                else if (delta != null && type is "response.reasoning_summary_text.delta" or "response.reasoning_text.delta") { emittedReasoning.Append(delta); if (emittedReasoning.Length > 1024 * 1024) throw new UpstreamException(502, "Grok 思考输出过长。"); StartStream(); OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"reasoning_content\":"u8, delta); dirty = true; }
            }, stream ? Flush : null, cancellation.Token);
            if (completed == null) throw new UpstreamException(502, "Grok 缺少完整回复。");
            if (native) { if (stream) await Flush(); else await OpenAiSse.WriteJsonObjectAsync(context, completed.Response, cancellation.Token); }
            else
            {
                JsonObject? usage = !stream && completed.Response["usage"] is JsonObject u ? new JsonObject { ["prompt_tokens"] = u["input_tokens"]?.GetValue<long>() ?? 0, ["completion_tokens"] = u["output_tokens"]?.GetValue<long>() ?? 0, ["total_tokens"] = u["total_tokens"]?.GetValue<long>() ?? 0 } : null;
                if (stream)
                {
                    StartStream(); string emitted = emittedText.ToString();
                    if (completed.Text.Length > 0) { if (!completed.Text.StartsWith(emitted, StringComparison.Ordinal)) throw new UpstreamException(502, "Grok 流式正文与完成快照不一致。"); if (completed.Text.Length > emitted.Length) OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"content\":"u8, completed.Text[emitted.Length..]); }
                    if (emittedReasoning.Length == 0 && completed.Reasoning.Length > 0) OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"reasoning_content\":"u8, completed.Reasoning);
                }
                await OpenAiSse.WriteCompletedChatAsync(context, false, stream, StartStream, prefix, id, created, model, completed.Text, completed.Reasoning, completed.Calls.Select(c => (c.Id, c.Name, c.Arguments)).ToArray(), completed.Calls.Count > 0 ? "tool_calls" : "stop", usage, cancellation.Token);
            }
            Interlocked.Increment(ref success); Volatile.Write(ref state, 0);
        }
        catch (Exception ex)
        {
            if (counted) { Interlocked.Increment(ref failed); Volatile.Write(ref state, ex is UpstreamException { Status: 401 } ? 3 : ex is OperationCanceledException ? 0 : 2); }
            if (context.RequestAborted.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            string msg = GatewayHost.ErrorMessage(ex, "Grok", acquired, "Grok 请求超时。");
            if (counted) log?.Invoke(msg);
            await GatewayHost.WriteSafeErrorAsync(context, "grok_error", GatewayHost.MapStatus(ex), msg);
        }
        finally { if (acquired) gate.Release(); }
    }

    public async ValueTask DisposeAsync() { ready = false; lifetime.Cancel(); try { await GatewayHost.StopServerAsync(app); } finally { app = null; client.Replay.Clear(); http.Dispose(); } }
}
