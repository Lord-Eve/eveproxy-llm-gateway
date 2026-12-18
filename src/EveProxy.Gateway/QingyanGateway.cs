using System.Text;
using System.Text.Json;
using EveProxy.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveProxy.Gateway;

public sealed class QingyanGateway : ILocalGateway
{
    private sealed class Slot(QingyanClient client)
    {
        public QingyanClient Client { get; } = client;
        public int State; // 0 ready, 1 busy, 2 transport/protocol error, 3 invalid auth
        public Queue<DateTimeOffset> Requests { get; } = new();
        // One request at a time per account; different accounts answer in parallel.
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset LastStart;
    }
    private sealed record Kept(Slot Slot, string Conversation, DateTimeOffset Used);
    private const int KeptLimit = 32;
    // A chat message that waited this long for its account would be answered after the conversation moved on.
    internal static TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan KeptLifetime = TimeSpan.FromMinutes(30);
    private readonly Settings settings;
    private readonly HttpClient http;
    private readonly List<Slot> slots;
    private readonly SemaphoreSlim gate = new(1, 1); // guards slot selection and quota bookkeeping only
    private readonly Dictionary<string, Kept> kept = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Action<string>? log;
    private WebApplication? app;
    private bool ready;
    private int pending, cursor, total, success, failed;
    public bool IsRunning => app != null && !lifetime.IsCancellationRequested;

    public QingyanGateway(Settings settings, Action<string, string>? rotated = null, Action<string>? log = null, HttpMessageHandler? handler = null)
    {
        settings.Validate();
        this.settings = settings.Clone();
        this.log = log;
        http = GatewayHttp.CreateClient(settings.ProxyUrl, TimeSpan.FromMinutes(3), handler, 4 * 1024 * 1024);
        slots = this.settings.Accounts.Where(a => a.Enabled && a.Provider == Providers.Qingyan).Select(a => new Slot(new QingyanClient(http, a, rotated))).ToList();
    }

    public async Task StartAsync(CancellationToken cancellation = default)
    {
        if (app != null) throw new InvalidOperationException("清言服务已启动。");
        app = GatewayHost.BuildLoopbackServer(settings.Port, HandleAsync, GatewayImages.MaxRequestBytes);
        await app.StartAsync(cancellation);
        // Bind the local port before any credential is transmitted. Startup validates tokens, sends no chat.
        foreach (var slot in slots)
        {
            try { await slot.Client.CheckAsync(cancellation); log?.Invoke("清言登录态校验通过；真实对话仍需单独测试。"); }
            catch (UpstreamException ex) { Volatile.Write(ref slot.State, ex.Status == 401 ? 3 : 2); log?.Invoke(ex.Message); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException) { Volatile.Write(ref slot.State, 2); log?.Invoke("清言登录态校验失败，请检查网络或网页账号状态。"); }
        }
        ready = true;
        log?.Invoke($"清言本地 API 已启动：{settings.BaseUrl}");
    }

    public JsonElement Status(string resource) => GatewayHost.FormatStatus(
        resource,
        Volatile.Read(ref total),
        Volatile.Read(ref success),
        Volatile.Read(ref failed),
        slots.Count(s => Volatile.Read(ref s.State) == 0),
        slots.Count(s => Volatile.Read(ref s.State) == 1),
        slots.Count(s => Volatile.Read(ref s.State) == 2),
        slots.Count(s => Volatile.Read(ref s.State) == 3));

    private async Task HandleAsync(HttpContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token);
        cancellation.CancelAfter(TimeSpan.FromMinutes(3));
        bool acquired = false, counted = false, stored = false;
        Slot? selected = null;
        QingyanTurn? turn = null;
        Kept? resume = null;
        try
        {
            if (!await GatewayHost.CheckLocalAccessAsync(context, settings.ApiKey, ready, "清言登录态正在校验，请稍候。", "qingyan_error", cancellation.Token)) return;
            if (context.Request.Method == "GET" && context.Request.Path == "/v1/models")
            {
                await context.Response.WriteAsJsonAsync(new { @object = "list", data = new[] { new { id = "qingyan-default", @object = "model", owned_by = "qingyan-web", free = ModelCosts.ForChannel(Providers.Qingyan).ToFlag() } } }, cancellation.Token); return;
            }
            if (context.Request.Method != "POST" || context.Request.Path != "/v1/chat/completions") { await ErrorAsync(context, 404, "不支持的接口。", cancellation.Token); return; }
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellation.Token);
            var input = body.RootElement;
            var tools = QingyanTools.Prepare(input);
            string prompt = tools.Prompt;
            bool stream = input.TryGetProperty("stream", out var streaming) && streaming.GetBoolean();
            bool search = settings.SearchEnabled;
            if (input.TryGetProperty("web_search_options", out var searchOptions) && searchOptions.ValueKind == JsonValueKind.Object && searchOptions.TryGetProperty("search_context_size", out var searchSize)) search = searchSize.ToString() != "none";
            if (tools.Enabled) search = false; // External tools belong to the client; do not substitute built-in search.
            bool reuse = settings.QingyanReuseConversation;
            int from = 0;
            if (reuse)
                lock (kept)
                    // Continue the conversation whose stored history this request extends; each entry is used once.
                    for (int j = tools.Count - 2; j >= 0 && resume == null; j--)
                        if (tools.Role(j) == "assistant" && kept.Remove(tools.Key(j + 1), out var found))
                        {
                            if (found.Used > DateTimeOffset.UtcNow - KeptLifetime) { resume = found; from = j + 1; }
                            else _ = found.Slot.Client.DeleteAsync(found.Conversation);
                        }
            if (Interlocked.Increment(ref pending) > 8) { Interlocked.Decrement(ref pending); if (resume != null) { _ = resume.Slot.Client.DeleteAsync(resume.Conversation); resume = null; } await ErrorAsync(context, 429, "清言请求队列已满，请稍后重试。", cancellation.Token); return; }
            try
            {
                var queued = System.Diagnostics.Stopwatch.StartNew();
                while (selected == null)
                {
                    bool available = false;
                    await gate.WaitAsync(cancellation.Token);
                    try
                    {
                        bool Usable(Slot slot)
                        {
                            while (slot.Requests.TryPeek(out var time) && time <= DateTimeOffset.UtcNow.AddHours(-1)) slot.Requests.Dequeue();
                            return Volatile.Read(ref slot.State) != 3 && slot.Requests.Count < settings.HourlyQuota;
                        }
                        if (resume != null && !Usable(resume.Slot)) { _ = resume.Slot.Client.DeleteAsync(resume.Conversation); resume = null; }
                        if (resume != null) { available = true; if (resume.Slot.Gate.Wait(0)) selected = resume.Slot; }
                        else for (int i = 0; i < slots.Count && selected == null; i++)
                        {
                            var slot = slots[(cursor + i) % slots.Count];
                            if (!Usable(slot)) continue;
                            available = true;
                            if (slot.Gate.Wait(0)) { selected = slot; cursor = (cursor + i + 1) % slots.Count; }
                        }
                        selected?.Requests.Enqueue(DateTimeOffset.UtcNow);
                    }
                    finally { gate.Release(); }
                    if (!available) { await ErrorAsync(context, slots.All(s => Volatile.Read(ref s.State) == 3) ? 503 : 429, "清言账号不可用或已达到本机每小时请求上限。", cancellation.Token); return; }
                    if (selected == null && queued.Elapsed > QueueTimeout)
                    {
                        if (resume != null) { _ = resume.Slot.Client.DeleteAsync(resume.Conversation); resume = null; }
                        log?.Invoke($"清言账号正忙，一条请求排队超过 {QueueTimeout.TotalSeconds:0} 秒，已放弃。");
                        await ErrorAsync(context, 503, $"清言账号正忙，排队超过 {QueueTimeout.TotalSeconds:0} 秒，已放弃本条请求，避免之后回复过时的消息。", cancellation.Token); return;
                    }
                    if (selected == null) await Task.Delay(100, cancellation.Token);
                }
                acquired = true;
            }
            finally { Interlocked.Decrement(ref pending); }
            // Space requests on the same account; other accounts are not delayed.
            var delay = selected.LastStart.AddMilliseconds(1500) - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation.Token);
            selected.LastStart = DateTimeOffset.UtcNow;
            Volatile.Write(ref selected.State, 1);
            Interlocked.Increment(ref total); counted = true;
            string id = "chatcmpl-" + Guid.NewGuid().ToString("N");
            long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var text = new StringBuilder(); var reasoning = new StringBuilder();
            bool started = false, plain = !tools.Enabled;
            int sent = 0;
            async Task BeginAsync()
            {
                if (started) return;
                started = true;
                OpenAiSse.PrepareStreamHeaders(context);
                await ChunkAsync(context, id, created, new { role = "assistant", content = "" }, null, cancellation.Token);
            }
            for (int attempt = 0; ; attempt++)
            {
                bool continuing = resume != null && attempt == 0;
                turn = new QingyanTurn(continuing ? tools.Continuation(from) : prompt, search, settings.QingyanThinking, continuing ? resume!.Conversation : "", reuse);
                bool received = false;
                try
                {
                    await foreach (var delta in selected.Client.ChatAsync(turn, cancellation.Token))
                    {
                        received = true;
                        text.Append(delta.Text); reasoning.Append(delta.Reasoning);
                        if (text.Length + reasoning.Length > 1024 * 1024) throw new UpstreamException(502, "清言回复过长，已中止本次请求。");
                        if (!stream) continue;
                        if (delta.Reasoning.Length > 0) { await BeginAsync(); await ChunkAsync(context, id, created, new { reasoning_content = delta.Reasoning }, null, cancellation.Token); }
                        // Tool replies stay buffered until they can no longer be a tool block.
                        plain = plain || tools.StreamsAsText(text.ToString());
                        if (plain && text.Length > sent) { await BeginAsync(); await ChunkAsync(context, id, created, new { content = text.ToString(sent, text.Length - sent) }, null, cancellation.Token); sent = text.Length; }
                    }
                    break;
                }
                catch (UpstreamException ex) when (continuing && !received && ex.Status is not (401 or 429 or 504))
                {
                    // The kept conversation may have expired upstream; resend the full history once.
                    log?.Invoke("续接清言会话未成功，已改用新会话重新发送完整历史。");
                    _ = selected.Client.DeleteAsync(resume!.Conversation);
                }
            }
            // Upstream frames are full snapshots, so the last one is the reply. Concatenated deltas can
            // differ when the web page rewrote text it already sent; they remain a parsing fallback.
            string reply = turn.Reply.Length > 0 ? turn.Reply : text.ToString();
            IReadOnlyList<QingyanToolCall> calls = [];
            if (tools.Enabled)
            {
                var candidates = new[] { reply, text.ToString() }.Where(c => c.Length > 0).Distinct().ToArray();
                UpstreamException? failure = null;
                foreach (string candidate in candidates)
                {
                    try { calls = tools.Parse(candidate); reply = candidate; failure = null; break; }
                    catch (UpstreamException ex) { failure ??= ex; }
                }
                if (failure != null)
                {
                    // The raw reply is the only way to see which format the web model produced. Kept local and redacted.
                    foreach (string candidate in candidates)
                    {
                        string sample = candidate.Length > 800 ? candidate[..800] + "…" : candidate;
                        log?.Invoke("清言工具调用格式无法识别，原始回复（前 800 字）：" + LogRedactor.Redact(sample.Replace("\r", "").Replace("\n", "⏎"), settings, ""));
                    }
                    // A text reply that later embeds a tool block also ends here, with an error frame if streaming began.
                    throw failure;
                }
            }
            string images = "";
            if (turn.DrewImage && calls.Count == 0)
            {
                // The web model drew with its built-in generator instead of calling the client's tool.
                // Returning only its text would let the client claim an image it never received.
                if (tools.Enabled) throw new UpstreamException(502, "清言使用了网页内置画图，没有调用客户端提供的画图工具，本次按失败处理。请重试，或改用其他模型通道画图。");
                images = string.Concat(turn.Images.Select(url => "\n\n![图像](" + url + ")"));
                reply += images;
            }
            string finish = calls.Count > 0 ? "tool_calls" : "stop";
            if (reuse && turn.Conversation.Length > 0)
            {
                lock (kept)
                {
                    // Identical requests can end in identical replies; keep the newer conversation and delete the other.
                    string key = tools.ReplyKey(reply, calls);
                    if (kept.Remove(key, out var replaced) && replaced.Conversation != turn.Conversation) _ = replaced.Slot.Client.DeleteAsync(replaced.Conversation);
                    kept[key] = new(selected, turn.Conversation, DateTimeOffset.UtcNow);
                    while (kept.Count > KeptLimit)
                    {
                        var oldest = kept.MinBy(k => k.Value.Used);
                        kept.Remove(oldest.Key); _ = oldest.Value.Slot.Client.DeleteAsync(oldest.Value.Conversation);
                    }
                }
                stored = true;
            }
            if (stream)
            {
                await BeginAsync();
                if (calls.Count == 0 && sent == 0 && reply.Length > 0) await ChunkAsync(context, id, created, new { content = reply }, null, cancellation.Token);
                else if (calls.Count == 0 && sent > 0)
                {
                    if (text.Length > sent) await ChunkAsync(context, id, created, new { content = text.ToString(sent, text.Length - sent) }, null, cancellation.Token);
                    if (images.Length > 0) await ChunkAsync(context, id, created, new { content = images }, null, cancellation.Token);
                }
                for (int i = 0; i < calls.Count; i++)
                {
                    var call = calls[i];
                    await ChunkAsync(context, id, created, new { tool_calls = new[] { new { index = i, id = call.Id, type = "function", function = new { name = call.Name, arguments = call.Arguments } } } }, null, cancellation.Token);
                }
                await ChunkAsync(context, id, created, new { }, finish, cancellation.Token);
                await context.Response.WriteAsync("data: [DONE]\n\n", cancellation.Token);
            }
            else
            {
                var message = new System.Collections.Generic.Dictionary<string, object?> { ["role"] = "assistant", ["content"] = calls.Count > 0 ? null : reply, ["reasoning_content"] = reasoning.ToString() };
                if (calls.Count > 0) message["tool_calls"] = calls.Select(c => new { id = c.Id, type = "function", function = new { name = c.Name, arguments = c.Arguments } }).ToArray();
                await context.Response.WriteAsJsonAsync(new { id, @object = "chat.completion", created, model = "qingyan-default", choices = new[] { new { index = 0, message, finish_reason = finish } } }, cancellation.Token);
            }
            Interlocked.Increment(ref success); Volatile.Write(ref selected.State, 0);
        }
        catch (Exception ex)
        {
            if (turn is { Keep: true, Conversation.Length: > 0 } && !stored && selected != null) _ = selected.Client.DeleteAsync(turn.Conversation);
            // A kept conversation taken for this request but never sent (the client left while it waited) is not kept any more.
            else if (turn == null && resume != null) _ = resume.Slot.Client.DeleteAsync(resume.Conversation);
            if (counted) Interlocked.Increment(ref failed);
            if (selected != null) Volatile.Write(ref selected.State, ex is UpstreamException { Status: 401 } ? 3 : ex is OperationCanceledException ? 0 : 2);
            if (context.RequestAborted.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            int status = ex switch { UpstreamException upstream => upstream.Status, BadHttpRequestException bad => bad.StatusCode, JsonException or ArgumentException or InvalidOperationException => 400, OperationCanceledException => 504, _ => 502 };
            string message = ex switch { UpstreamException or ArgumentException => ex.Message, JsonException or InvalidOperationException => "请求 JSON 或字段格式无效。", BadHttpRequestException => $"请求体无效或超过 {GatewayImages.MaxRequestBytes / 1024 / 1024} MB。", OperationCanceledException => "清言响应超时。", _ => "清言连接失败，请检查网络或网页账号状态。" };
            if (counted) log?.Invoke(message);
            try { await ErrorAsync(context, status, message, context.RequestAborted); } catch (Exception failure) when (failure is OperationCanceledException or IOException) { }
        }
        finally { if (acquired) selected!.Gate.Release(); }
    }

    public static string ParsePrompt(JsonElement input) => QingyanTools.Prepare(input).Prompt;

    private static Task ChunkAsync(HttpContext context, string id, long created, object delta, string? finish, CancellationToken cancellation) =>
        OpenAiSse.WriteChatChunkAsync(context, id, created, "qingyan-default", delta, finish, cancellation);

    private static Task ErrorAsync(HttpContext context, int status, string message, CancellationToken cancellation) =>
        OpenAiSse.WriteErrorAsync(context, status, "qingyan_error", message, cancellation);

    public async ValueTask DisposeAsync()
    {
        ready = false; lifetime.Cancel();
        Kept[] leftovers;
        lock (kept) { leftovers = kept.Values.ToArray(); kept.Clear(); }
        // Best effort: remove kept web conversations before the HTTP client goes away.
        if (leftovers.Length > 0) await Task.WhenAll(leftovers.Select(k => k.Slot.Client.DeleteAsync(k.Conversation, 3)));
        try { await GatewayHost.StopServerAsync(app); }
        finally { app = null; http.Dispose(); }
    }
}
