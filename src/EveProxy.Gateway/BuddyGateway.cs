using System.Text.Json;
using System.Text.Json.Nodes;
using EveProxy.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveProxy.Gateway;

public sealed class BuddyGateway : ILocalGateway
{
    private readonly Settings settings;
    private readonly HttpClient http;
    private readonly BuddyClient client;
    private readonly Action<string>? log;
    private readonly TimeSpan requestTimeout, queueTimeout;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Queue<DateTimeOffset> requests = new();
    private WebApplication? app;
    private IReadOnlyList<BuddyModel> models = [];
    private bool ready;
    private int state, total, success, failed, waiting;
    public bool IsRunning => app != null && !lifetime.IsCancellationRequested;

    public BuddyGateway(Settings settings, Action<string, BuddyTokens>? persist = null, Action<string>? log = null, HttpMessageHandler? handler = null, TimeSpan? requestTimeout = null, TimeSpan? queueTimeout = null)
    {
        settings.Validate();
        if (settings.Provider is not (Providers.CodeBuddy or Providers.WorkBuddy)) throw new ArgumentException("Buddy 服务需要选择 CodeBuddy 国内版或 WorkBuddy 国际版。");
        this.settings = settings.Clone(); this.log = log;
        this.requestTimeout = requestTimeout ?? TimeSpan.FromMinutes(3);
        this.queueTimeout = queueTimeout ?? TimeSpan.FromMinutes(3);
        if (this.requestTimeout <= TimeSpan.Zero || this.requestTimeout.TotalMilliseconds > uint.MaxValue - 1 || this.queueTimeout <= TimeSpan.Zero || this.queueTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout), "请求和排队超时必须为有效的正时间。");
        http = GatewayHttp.CreateClient(settings.ProxyUrl, TimeSpan.FromMinutes(3), handler);
        client = new(http, this.settings.Accounts.Single(a => a.Provider == settings.Provider && a.Enabled), persist);
    }

    public async Task StartAsync(CancellationToken cancellation = default)
    {
        if (app != null || lifetime.IsCancellationRequested) throw new InvalidOperationException("Buddy 服务已启动或已停止，请重新创建服务。");
        // Base64 images need a larger body than the 1 MB used by text-only gateways.
        app = GatewayHost.BuildLoopbackServer(settings.Port, HandleAsync, BuddyProtocol.MaxRequestBytes);
        try
        {
            await app.StartAsync(cancellation);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
            await client.EnsureAccessAsync(linked.Token); models = await client.FetchModelsAsync(linked.Token);
            if (models.Count == 0) throw new UpstreamException(502, "Buddy 没有返回当前账号的可用模型，请确认授权和模型权限。");
            ready = true; log?.Invoke($"{settings.ProviderName} 本地 API 已启动，模型目录已载入；启动未发送对话。");
        }
        catch { await DisposeAsync(); throw; }
    }

    public JsonElement Status(string resource) => GatewayHost.FormatSingleSlotStatus(resource, Volatile.Read(ref total), Volatile.Read(ref success), Volatile.Read(ref failed), Volatile.Read(ref state));
    public Task<BuddyBalance> BalanceAsync(CancellationToken cancellation = default) => client.FetchBalanceAsync(cancellation);

    private async Task HandleAsync(HttpContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token); cancellation.CancelAfter(queueTimeout);
        bool acquired = false, counted = false, queued = false;
        try
        {
            if (!await GatewayHost.CheckLocalAccessAsync(context, settings.ApiKey, ready, "Buddy 服务尚未就绪。", "buddy_error", cancellation.Token)) return;
            if (context.Request.Method == "GET" && context.Request.Path == "/v1/models")
            {
                await context.Response.WriteAsJsonAsync(new { @object = "list", data = models.Select(m => new { id = m.Id, @object = "model", owned_by = settings.Provider, name = m.Tier == null ? m.Name : $"{m.Name}（{m.Tier}）", tier = m.Tier, free = m.Cost.ToFlag(), max_input_tokens = m.MaxInputTokens, max_output_tokens = m.MaxOutputTokens, reasoning_efforts = m.ReasoningEfforts, supports_images = m.SupportsImages }).ToArray() }, cancellation.Token); return;
            }
            bool responses = context.Request.Path == "/v1/responses";
            if (context.Request.Method != "POST" || !responses && context.Request.Path != "/v1/chat/completions") { await ErrorAsync(context, 404, "不支持的接口。", cancellation.Token); return; }
            // The queue slot is taken before the body is read: a request that would be turned
            // away does not pay for parsing first, and at most 8 bodies of up to 32 MB are held
            // here besides the one running upstream.
            if (Interlocked.Increment(ref waiting) > 8) { Interlocked.Decrement(ref waiting); await ErrorAsync(context, 429, "Buddy 请求队列已满。", cancellation.Token); return; }
            queued = true;
            using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellation.Token);
            var input = document.RootElement;
            if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("请求应为 JSON 对象。");
            bool stream = BuddyProtocol.Streaming(input);
            var request = responses ? BuddyProtocol.Responses(input, models) : BuddyProtocol.Chat(input, models);
            if (Volatile.Read(ref state) == 3) { await ErrorAsync(context, 503, "Buddy 授权已失效，请停止服务并重新登录。", cancellation.Token); return; }
            await gate.WaitAsync(cancellation.Token); acquired = true;
            Interlocked.Decrement(ref waiting); queued = false;
            // Queuing must not consume the upstream request's execution window.
            cancellation.Token.ThrowIfCancellationRequested();
            cancellation.CancelAfter(requestTimeout);
            if (Volatile.Read(ref state) == 3) { await ErrorAsync(context, 503, "Buddy 授权已失效，请停止服务并重新登录。", cancellation.Token); return; }
            if (!GatewayHost.TryConsumeHourlyQuota(requests, settings.HourlyQuota)) { await ErrorAsync(context, 429, "已达到本机每账号每小时请求上限。", cancellation.Token); return; }
            Interlocked.Increment(ref total); counted = true; Volatile.Write(ref state, 1);

            string id = Guid.NewGuid().ToString("N"), completionId = "chatcmpl-" + id, model = request["model"]!.ToString();
            long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var result = new BuddyResult(); bool started = false;
            async Task StartStream()
            {
                if (started) return; started = true; OpenAiSse.PrepareStreamHeaders(context);
                if (!responses) await OpenAiSse.WriteChatChunkAsync(context, completionId, created, model, new { role = "assistant", content = "" }, null, cancellation.Token);
            }
            await foreach (var frame in client.EventsAsync(request, cancellation.Token))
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
                var response = BuddyProtocol.Response(reply, id, model, created);
                response["parallel_tool_calls"] = request["parallel_tool_calls"]?.DeepClone() ?? JsonValue.Create(true);
                if (stream) { await StartStream(); await OpenAiSse.WriteSynthesizedResponsesStreamAsync(context, response, cancellation.Token); }
                else await context.Response.WriteAsJsonAsync(response, cancellation.Token);
            }
            else
            {
                var calls = reply.Calls.Select(c => (c.Id, c.Name, c.Arguments)).ToArray();
                await OpenAiSse.WriteCompletedChatAsync(context, input, stream, StartStream, completionId, created, model, reply.Text, reply.Reasoning, calls, reply.FinishReason, reply.Usage, cancellation.Token);
            }
            Interlocked.Increment(ref success); Volatile.Write(ref state, 0);
        }
        catch (Exception ex)
        {
            if (counted) { Interlocked.Increment(ref failed); Volatile.Write(ref state, ex is UpstreamException { Status: 401 } ? 3 : ex is OperationCanceledException ? 0 : 2); }
            if (context.RequestAborted.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            int status = ex switch { UpstreamException upstream => upstream.Status, BadHttpRequestException bad => bad.StatusCode, JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException => 400, OperationCanceledException => 504, _ => 502 };
            string message = ex switch { UpstreamException or ArgumentException => ex.Message, OperationCanceledException => acquired ? "Buddy 上游请求超时。" : "Buddy 排队或读取请求超时。", JsonException or InvalidOperationException or KeyNotFoundException or FormatException => "请求字段或 JSON 格式无效。", BadHttpRequestException => $"请求体无效或超过 {BuddyProtocol.MaxRequestBytes / 1024 / 1024} MB。", _ => "Buddy 连接失败，请检查网络。" };
            if (counted) log?.Invoke(message);
            try { await ErrorAsync(context, status, message, context.RequestAborted); } catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
        }
        finally { if (queued) Interlocked.Decrement(ref waiting); if (acquired) gate.Release(); }
    }

    private static Task ErrorAsync(HttpContext context, int status, string message, CancellationToken cancellation) =>
        OpenAiSse.WriteErrorAsync(context, status, "buddy_error", message, cancellation);

    public async ValueTask DisposeAsync()
    {
        ready = false; lifetime.Cancel();
        try { await GatewayHost.StopServerAsync(app); }
        finally { app = null; http.Dispose(); }
    }
}
