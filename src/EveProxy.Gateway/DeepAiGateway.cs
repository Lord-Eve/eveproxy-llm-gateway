using System.Text.Json;
using System.Text.Json.Nodes;
using EveProxy.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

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
    private bool ready;
    private int state, total, success, failed, waiting;
    public bool IsRunning => app != null && !lifetime.IsCancellationRequested;

    public DeepAiGateway(Settings settings, Action<string>? log = null, HttpMessageHandler? handler = null, DeepAiProduct? product = null, string? machineFingerprint = null, TimeSpan? requestTimeout = null, TimeSpan? queueTimeout = null)
    {
        settings.Validate();
        if (settings.Provider != Providers.DeepAi) throw new ArgumentException("DeepAI Code 服务需要选择 DeepAI Code 平台。");
        this.settings = settings.Clone();
        this.log = log;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromMinutes(3);
        this.queueTimeout = queueTimeout ?? TimeSpan.FromMinutes(3);
        if (this.requestTimeout <= TimeSpan.Zero || this.requestTimeout.TotalMilliseconds > uint.MaxValue - 1 || this.queueTimeout <= TimeSpan.Zero || this.queueTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout), "请求和排队超时必须为有效的正时间。");
        http = GatewayHttp.CreateClient(settings.ProxyUrl, TimeSpan.FromMinutes(3), handler);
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
            ready = true;
            log?.Invoke("DeepAI Code 本地 API 已启动，模型目录已载入；启动未发送对话或签到。");
        }
        catch { await DisposeAsync(); throw; }
    }

    public JsonElement Status(string resource) => GatewayHost.FormatSingleSlotStatus(resource, Volatile.Read(ref total), Volatile.Read(ref success), Volatile.Read(ref failed), Volatile.Read(ref state));
    public Task<DeepAiBalance> BalanceAsync(CancellationToken cancellation = default) => client.FetchBalanceAsync(cancellation);

    private async Task HandleAsync(HttpContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token);
        cancellation.CancelAfter(queueTimeout);
        bool acquired = false, counted = false, queued = false;
        try
        {
            if (!await GatewayHost.CheckLocalAccessAsync(context, settings.ApiKey, ready, "DeepAI Code 服务尚未就绪。", "deepai_error", cancellation.Token)) return;
            if (context.Request.Method == "GET" && context.Request.Path == "/v1/models")
            {
                await context.Response.WriteAsJsonAsync(new
                {
                    @object = "list",
                    data = models.Select(m => new
                    {
                        id = m.Id,
                        @object = "model",
                        owned_by = Providers.DeepAi,
                        name = m.Tier == null ? m.Name : $"{m.Name}（{m.Tier}）",
                        tier = m.Tier,
                        free = m.Cost.ToFlag(),
                        api = m.IsResponsesOnly ? "responses" : "chat",
                        context_window = m.ContextWindow,
                        max_output_tokens = m.MaxOutputTokens,
                        supports_images = m.SupportsImages
                    }).ToArray()
                }, cancellation.Token);
                return;
            }
            bool responses = context.Request.Path == "/v1/responses";
            if (context.Request.Method != "POST" || !responses && context.Request.Path != "/v1/chat/completions")
            {
                await ErrorAsync(context, 404, "不支持的接口。", cancellation.Token);
                return;
            }
            // The queue slot is taken before the body is read: a request that would be turned
            // away does not pay for parsing first, and at most 8 bodies of up to 32 MB are held
            // here besides the one running upstream.
            if (Interlocked.Increment(ref waiting) > 8)
            {
                Interlocked.Decrement(ref waiting);
                await ErrorAsync(context, 429, "DeepAI Code 请求队列已满。", cancellation.Token);
                return;
            }
            queued = true;
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellation.Token);
            var input = document.RootElement;
            if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("请求应为 JSON 对象。");
            bool stream = DeepAiProtocol.Streaming(input);
            var targetModel = DeepAiProtocol.RequireModel(input, models);
            bool nativeResponses = responses && targetModel.IsResponsesOnly;
            var request = nativeResponses
                ? DeepAiProtocol.NativeResponses(input, models)
                : responses
                    ? DeepAiProtocol.ResponsesToChat(input, models)
                    : DeepAiProtocol.Chat(input, models);

            if (Volatile.Read(ref state) == 3)
            {
                await ErrorAsync(context, 503, "DeepAI Code 授权已失效，请停止服务并重新登录或更新 Api-Key。", cancellation.Token);
                return;
            }
            await gate.WaitAsync(cancellation.Token); acquired = true;
            Interlocked.Decrement(ref waiting); queued = false;
            cancellation.Token.ThrowIfCancellationRequested();
            cancellation.CancelAfter(requestTimeout);
            if (Volatile.Read(ref state) == 3)
            {
                await ErrorAsync(context, 503, "DeepAI Code 授权已失效，请停止服务并重新登录或更新 Api-Key。", cancellation.Token);
                return;
            }
            if (!GatewayHost.TryConsumeHourlyQuota(requests, settings.HourlyQuota))
            {
                await ErrorAsync(context, 429, "已达到本机每账号每小时请求上限。", cancellation.Token);
                return;
            }
            Interlocked.Increment(ref total);
            counted = true;
            Volatile.Write(ref state, 1);

            if (nativeResponses)
            {
                var frames = stream ? new List<JsonObject>() : null;
                JsonObject? completedResponse = null;
                await foreach (var frame in client.ResponsesEventsAsync(request, cancellation.Token))
                {
                    string? type = frame["type"]?.ToString();
                    if (type is "response.completed" or "response.incomplete")
                    {
                        if (frame["response"] is not JsonObject finalResponse)
                            throw new UpstreamException(502, "DeepAI Code Responses 完成事件缺少回复对象。");
                        completedResponse = finalResponse;
                    }
                    frames?.Add(frame);
                }
                if (completedResponse == null) throw new UpstreamException(502, "DeepAI Code Responses 缺少完整回复。");
                // Validate tool calls, tool_choice, and arguments before delivering any native frames to the client.
                DeepAiProtocol.ValidateNativeResponse(request, completedResponse, frames);
                if (stream)
                {
                    OpenAiSse.PrepareStreamHeaders(context);
                    foreach (var frame in frames!)
                        await OpenAiSse.WriteFrameAsync(context, frame, cancellation.Token, frame["type"]?.ToString());
                }
                else
                {
                    await context.Response.WriteAsJsonAsync(completedResponse, cancellation.Token);
                }
            }
            else
            {
                string id = Guid.NewGuid().ToString("N"), completionId = "chatcmpl-" + id, model = request["model"]!.ToString();
                long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var result = new DeepAiResult();
                bool started = false;
                async Task StartStream()
                {
                    if (started) return;
                    started = true;
                    OpenAiSse.PrepareStreamHeaders(context);
                    if (!responses) await OpenAiSse.WriteChatChunkAsync(context, completionId, created, model, new { role = "assistant", content = "" }, null, cancellation.Token);
                }
                await foreach (var frame in client.ChatEventsAsync(request, cancellation.Token))
                {
                    var delta = result.Add(frame);
                    if (!stream || responses || delta.Text.Length == 0 && delta.Reasoning.Length == 0) continue;
                    await StartStream();
                    if (delta.Text.Length > 0) await OpenAiSse.WriteChatChunkAsync(context, completionId, created, model, new { content = delta.Text }, null, cancellation.Token);
                    if (delta.Reasoning.Length > 0) await OpenAiSse.WriteChatChunkAsync(context, completionId, created, model, new { reasoning_content = delta.Reasoning }, null, cancellation.Token);
                }
                var reply = result.Complete(request);
                if (responses)
                {
                    var response = DeepAiProtocol.Response(reply, id, model, created);
                    response["parallel_tool_calls"] = request["parallel_tool_calls"]?.DeepClone() ?? JsonValue.Create(true);
                    if (stream) { await StartStream(); await OpenAiSse.WriteSynthesizedResponsesStreamAsync(context, response, cancellation.Token); }
                    else await context.Response.WriteAsJsonAsync(response, cancellation.Token);
                }
                else
                {
                    var calls = reply.Calls.Select(c => (c.Id, c.Name, c.Arguments)).ToArray();
                    await OpenAiSse.WriteCompletedChatAsync(context, input, stream, StartStream, completionId, created, model, reply.Text, reply.Reasoning, calls, reply.FinishReason, reply.Usage, cancellation.Token);
                }
            }
            Interlocked.Increment(ref success);
            Volatile.Write(ref state, 0);
        }
        catch (Exception ex)
        {
            if (counted)
            {
                Interlocked.Increment(ref failed);
                Volatile.Write(ref state, ex is UpstreamException { Status: 401 } ? 3 : ex is UpstreamException { ExitBlocked: true } ? 4 : ex is OperationCanceledException ? 0 : 2);
            }
            if (context.RequestAborted.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            int status = ex switch
            {
                UpstreamException upstream => upstream.Status,
                BadHttpRequestException bad => bad.StatusCode,
                JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException => 400,
                OperationCanceledException => 504,
                _ => 502
            };
            string message = ex switch
            {
                UpstreamException or ArgumentException => ex.Message,
                OperationCanceledException => acquired ? "DeepAI Code 上游请求超时。" : "DeepAI Code 排队或读取请求超时。",
                JsonException or InvalidOperationException or KeyNotFoundException or FormatException => "请求字段或 JSON 格式无效。",
                BadHttpRequestException => $"请求体无效或超过 {GatewayImages.MaxRequestBytes / 1024 / 1024} MB。",
                _ => "DeepAI Code 连接失败，请检查网络。"
            };
            if (counted) log?.Invoke(message);
            try { await ErrorAsync(context, status, message, context.RequestAborted); }
            catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
        }
        finally { if (queued) Interlocked.Decrement(ref waiting); if (acquired) gate.Release(); }
    }

    private static Task ErrorAsync(HttpContext context, int status, string message, CancellationToken cancellation) =>
        OpenAiSse.WriteErrorAsync(context, status, "deepai_error", message, cancellation);

    public async ValueTask DisposeAsync()
    {
        ready = false;
        lifetime.Cancel();
        try { await GatewayHost.StopServerAsync(app); }
        finally { app = null; http.Dispose(); }
    }
}
