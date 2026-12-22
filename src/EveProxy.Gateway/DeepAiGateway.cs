namespace EveProxy.Gateway;

public sealed class DeepAiGateway : ILocalGateway
{
    private readonly Settings settings;
    private readonly HttpClient http;
    private readonly DeepAiClient client;
    private readonly Action<string>? log;
    private readonly TimeSpan requestTimeout, queueTimeout;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Queue<DateTimeOffset> requests = new();
    private WebApplication? app;
    private IReadOnlyList<DeepAiModel> models = [];
    private byte[] modelsJson = [];
    private bool ready;
    private int state, total, success, failed, waiting;
    public bool IsRunning => app != null && !lifetime.IsCancellationRequested;

    public DeepAiGateway(Settings settings, Action<string>? log = null, HttpMessageHandler? handler = null, DeepAiProduct? product = null, string? machineFingerprint = null, TimeSpan? requestTimeout = null, TimeSpan? queueTimeout = null)
    {
        settings.Validate(); Arg(settings.Provider == Providers.DeepAi, "DeepAI Code 服务需要选择 DeepAI Code 平台。");
        this.settings = settings.Clone(); this.log = log;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromMinutes(3); this.queueTimeout = queueTimeout ?? TimeSpan.FromMinutes(3);
        GatewayHost.ValidateTimeouts(this.requestTimeout, this.queueTimeout);
        http = CreateClient(settings.ProxyUrl, TimeSpan.FromMinutes(3), handler);
        client = new(http, this.settings.Accounts.Single(a => a.Provider == Providers.DeepAi && a.Enabled), product, machineFingerprint, log);
    }

    public async Task StartAsync(CancellationToken cancellation = default)
    {
        if (app != null || lifetime.IsCancellationRequested) throw new InvalidOperationException("DeepAI Code 服务已启动或已停止，请重新创建服务。");
        app = GatewayHost.BuildLoopbackServer(settings.Port, HandleAsync, GatewayImages.MaxRequestBytes);
        try
        {
            await app.StartAsync(cancellation);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
            // Startup fetches only the model catalog; never sends chat or /theos check-in.
            models = await client.FetchModelsAsync(linked.Token);
            if (models.Count == 0) throw new UpstreamException(502, "DeepAI Code 没有返回当前账号的可用模型，请确认 Api-Key 与网络状态。");
            modelsJson = JsonSerializer.SerializeToUtf8Bytes(new { @object = "list", data = models.Select(m => new { id = m.Id, @object = "model", owned_by = Providers.DeepAi, name = m.Tier == null ? m.Name : $"{m.Name}（{m.Tier}）", tier = m.Tier, free = m.Cost.ToFlag(), api = m.IsResponsesOnly ? "responses" : "chat", context_window = m.ContextWindow, max_output_tokens = m.MaxOutputTokens, supports_images = m.SupportsImages }).ToArray() });
            ready = true; log?.Invoke("DeepAI Code 本地 API 已启动，模型目录已载入；启动未发送对话或签到。");
        }
        catch { await DisposeAsync(); throw; }
    }

    public JsonElement Status(string resource) => GatewayHost.FormatSingleSlotStatus(resource, Volatile.Read(ref total), Volatile.Read(ref success), Volatile.Read(ref failed), Volatile.Read(ref state));
    public Task<DeepAiBalance> BalanceAsync(CancellationToken ct = default) => client.FetchBalanceAsync(ct);

    private async Task HandleAsync(HttpContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token); cancellation.CancelAfter(queueTimeout);
        bool acquired = false, counted = false, queued = false;
        try
        {
            if (!await GatewayHost.CheckLocalAccessAsync(context, settings.ApiKey, ready, "DeepAI Code 服务尚未就绪。", "deepai_error", cancellation.Token)) return;
            var (handled, responses) = await GatewayHost.TryRouteAsync(context, modelsJson, true, "deepai_error", cancellation.Token);
            if (handled) return;
            // The queue slot is taken before the body is read: a request that would be turned
            // away does not pay for parsing first, and at most 8 bodies of up to 32 MB are held
            // here besides the one running upstream.
            if (Interlocked.Increment(ref waiting) > 8) { Interlocked.Decrement(ref waiting); await OpenAiSse.WriteErrorAsync(context, 429, "deepai_error", "DeepAI Code 请求队列已满。", cancellation.Token); return; }
            queued = true; int hint = (int)Math.Min((context.Request.ContentLength ?? 512) + 256, GatewayImages.MaxRequestBytes);
            var input = await OpenAiProtocol.ParseBodyAsync(context, cancellation.Token);
            bool stream = OpenAiProtocol.Streaming(input), includeUsage = OpenAiSse.RequestsStreamUsage(input), nativeResponses = responses && DeepAiProtocol.RequireModel(input, models).IsResponsesOnly;
            var request = nativeResponses ? DeepAiProtocol.NativeResponses(input, models) : responses ? DeepAiProtocol.ResponsesToChat(input, models) : DeepAiProtocol.Chat(input, models);
            if (Volatile.Read(ref state) == 3) { await OpenAiSse.WriteErrorAsync(context, 503, "deepai_error", "DeepAI Code 授权已失效，请停止服务并重新登录或更新 Api-Key。", cancellation.Token); return; }
            await gate.WaitAsync(cancellation.Token); acquired = true; Interlocked.Decrement(ref waiting); queued = false;
            // Queuing must not consume the upstream request's execution window.
            cancellation.Token.ThrowIfCancellationRequested(); cancellation.CancelAfter(requestTimeout);
            // Re-check after acquiring the gate: a concurrent request may have invalidated the slot while we waited.
            if (Volatile.Read(ref state) == 3) { await OpenAiSse.WriteErrorAsync(context, 503, "deepai_error", "DeepAI Code 授权已失效，请停止服务并重新登录或更新 Api-Key。", cancellation.Token); return; }
            if (!GatewayHost.TryConsumeHourlyQuota(requests, settings.HourlyQuota)) { await OpenAiSse.WriteErrorAsync(context, 429, "deepai_error", "已达到本机每账号每小时请求上限。", cancellation.Token); return; }
            Interlocked.Increment(ref total); counted = true; Volatile.Write(ref state, 1);

            if (nativeResponses)
            {
                var frames = stream ? new List<JsonObject>() : null; JsonObject? completed = null;
                await foreach (var f in client.ResponsesEventsAsync(request, cancellation.Token)) { if (f["type"]?.ToString() is "response.completed" or "response.incomplete") completed = f["response"] as JsonObject ?? throw new UpstreamException(502, "DeepAI Code Responses 完成事件缺少回复对象。"); frames?.Add(f); }
                if (completed == null) throw new UpstreamException(502, "DeepAI Code Responses 缺少完整回复。");
                // Validate tool calls, tool_choice, and arguments before delivering any native frames to the client.
                DeepAiProtocol.ValidateNativeResponse(request, completed, frames);
                if (stream) { OpenAiSse.PrepareStreamHeaders(context); foreach (var f in frames!) OpenAiSse.WriteFrame(context.Response.BodyWriter, f, f["type"]?.ToString()); await OpenAiSse.FlushAsync(context, cancellation.Token); }
                else await OpenAiSse.WriteJsonObjectAsync(context, completed, cancellation.Token);
            }
            else
            {
                var result = new OpenAiStreamResult("DeepAI Code", acceptBareReasoning: true);
                var bridge = new SseBridge(context, stream, responses, request["model"]!.ToString(), cancellation.Token);
                await client.StreamChatIntoAsync(request, hint, result, bridge.OnDelta, bridge.FlushHook, cancellation.Token);
                await bridge.FinishAsync(includeUsage, request, result.Complete(request));
            }
            Interlocked.Increment(ref success); Volatile.Write(ref state, 0);
        }
        catch (Exception ex)
        {
            if (counted) { Interlocked.Increment(ref failed); Volatile.Write(ref state, ex is UpstreamException { Status: 401 } ? 3 : ex is UpstreamException { ExitBlocked: true } ? 4 : ex is OperationCanceledException ? 0 : 2); }
            if (context.RequestAborted.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            string msg = GatewayHost.ErrorMessage(ex, "DeepAI Code", acquired);
            if (counted) log?.Invoke(msg);
            await GatewayHost.WriteSafeErrorAsync(context, "deepai_error", GatewayHost.MapStatus(ex), msg);
        }
        finally { if (queued) Interlocked.Decrement(ref waiting); if (acquired) gate.Release(); }
    }

    public async ValueTask DisposeAsync() { ready = false; lifetime.Cancel(); try { await GatewayHost.StopServerAsync(app); } finally { app = null; http.Dispose(); } }
}
