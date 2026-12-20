using System.Diagnostics;

namespace EveProxy.Gateway;

public sealed class QingyanGateway : ILocalGateway
{
    private sealed class Slot(QingyanClient client) { public QingyanClient Client { get; } = client; public int State; public Queue<DateTimeOffset> Requests { get; } = new(); public SemaphoreSlim Gate { get; } = new(1, 1); public DateTimeOffset LastStart; }
    private sealed record Kept(Slot Slot, string Conversation, DateTimeOffset Used);
    private static readonly byte[] ModelsJson = JsonSerializer.SerializeToUtf8Bytes(new { @object = "list", data = new[] { new { id = "qingyan-default", @object = "model", owned_by = "qingyan-web", free = ModelCosts.ForChannel(Providers.Qingyan).ToFlag() } } });
    internal static TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(60);
    private readonly Settings settings; private readonly HttpClient http; private readonly List<Slot> slots;
    private readonly SemaphoreSlim gate = new(1, 1); private readonly Dictionary<string, Kept> kept = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new(); private readonly Action<string>? log;
    private TaskCompletionSource slotReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication? app; private bool ready; private int pending, cursor, total, success, failed;
    public bool IsRunning => app != null && !lifetime.IsCancellationRequested;

    public QingyanGateway(Settings settings, Action<string, string>? rotated = null, Action<string>? log = null, HttpMessageHandler? handler = null)
    {
        settings.Validate(); this.settings = settings.Clone(); this.log = log;
        http = CreateClient(settings.ProxyUrl, TimeSpan.FromMinutes(3), handler, 4 * 1024 * 1024);
        slots = this.settings.Accounts.Where(a => a.Enabled && a.Provider == Providers.Qingyan).Select(a => new Slot(new QingyanClient(http, a, rotated))).ToList();
    }

    public async Task StartAsync(CancellationToken cancellation = default)
    {
        if (app != null) throw new InvalidOperationException("清言服务已启动。");
        app = GatewayHost.BuildLoopbackServer(settings.Port, HandleAsync, GatewayImages.MaxRequestBytes);
        await app.StartAsync(cancellation);
        foreach (var slot in slots)
            try { await slot.Client.CheckAsync(cancellation); log?.Invoke("清言登录态校验通过；真实对话仍需单独测试。"); }
            catch (UpstreamException ex) { Volatile.Write(ref slot.State, ex.Status == 401 ? 3 : 2); log?.Invoke(ex.Message); }
            catch (Exception ex) when (ex is HttpRequestException or JsonException) { Volatile.Write(ref slot.State, 2); log?.Invoke("清言登录态校验失败，请检查网络或网页账号状态。"); }
        ready = true; log?.Invoke($"清言本地 API 已启动：{settings.BaseUrl}");
    }

    public JsonElement Status(string resource) => GatewayHost.FormatStatus(resource, Volatile.Read(ref total), Volatile.Read(ref success), Volatile.Read(ref failed),
        slots.Count(s => Volatile.Read(ref s.State) == 0), slots.Count(s => Volatile.Read(ref s.State) == 1), slots.Count(s => Volatile.Read(ref s.State) == 2), slots.Count(s => Volatile.Read(ref s.State) == 3));

    private async Task HandleAsync(HttpContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token); cancellation.CancelAfter(TimeSpan.FromMinutes(3));
        bool acquired = false, counted = false, stored = false; Slot? selected = null; QingyanTurn? turn = null; Kept? resume = null;
        try
        {
            if (!await GatewayHost.CheckLocalAccessAsync(context, settings.ApiKey, ready, "清言登录态正在校验，请稍候。", "qingyan_error", cancellation.Token)) return;
            var (handled, _) = await GatewayHost.TryRouteAsync(context, ModelsJson, false, "qingyan_error", cancellation.Token); if (handled) return;
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellation.Token);
            var input = body.RootElement; var tools = QingyanTools.Prepare(input);
            bool stream = input.TryGetProperty("stream", out var st) && st.GetBoolean(), reuse = settings.QingyanReuseConversation; int from = 0;
            bool search = !tools.Enabled && (Prop(input, "web_search_options", JsonValueKind.Object, out var so) && so.TryGetProperty("search_context_size", out var ss) ? ss.ToString() != "none" : settings.SearchEnabled);
            if (reuse) lock (kept) for (int j = tools.Count - 2; j >= 0 && resume == null; j--) if (tools.Role(j) == "assistant" && kept.Remove(tools.Key(j + 1), out var found)) { if (found.Used > DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30)) { resume = found; from = j + 1; } else _ = found.Slot.Client.DeleteAsync(found.Conversation); }
            if (Interlocked.Increment(ref pending) > 8) { Interlocked.Decrement(ref pending); if (resume != null) { _ = resume.Slot.Client.DeleteAsync(resume.Conversation); resume = null; } await OpenAiSse.WriteErrorAsync(context, 429, "qingyan_error", "清言请求队列已满，请稍后重试。", cancellation.Token); return; }
            try
            {
                var queued = Stopwatch.StartNew();
                while (selected == null)
                {
                    bool available = false; DateTimeOffset? nextQuota = null; var waitSignal = Volatile.Read(ref slotReleased).Task; await gate.WaitAsync(cancellation.Token);
                    try
                    {
                        bool Usable(Slot s) { var now = DateTimeOffset.UtcNow; while (s.Requests.TryPeek(out var t) && t <= now.AddHours(-1)) s.Requests.Dequeue(); if (Volatile.Read(ref s.State) == 3) return false; if (s.Requests.Count < settings.HourlyQuota) return true; if (s.Requests.TryPeek(out var o)) { var f = o.AddHours(1); if (nextQuota == null || f < nextQuota) nextQuota = f; } return false; }
                        if (resume != null && !Usable(resume.Slot)) { _ = resume.Slot.Client.DeleteAsync(resume.Conversation); resume = null; }
                        if (resume != null) { available = true; if (resume.Slot.Gate.Wait(0)) selected = resume.Slot; }
                        else for (int i = 0; i < slots.Count && selected == null; i++) { var s = slots[(cursor + i) % slots.Count]; if (!Usable(s)) continue; available = true; if (s.Gate.Wait(0)) { selected = s; cursor = (cursor + i + 1) % slots.Count; } }
                        if (selected != null) selected.Requests.Enqueue(DateTimeOffset.UtcNow);
                    }
                    finally { gate.Release(); }
                    if (!available) { await OpenAiSse.WriteErrorAsync(context, slots.All(s => Volatile.Read(ref s.State) == 3) ? 503 : 429, "qingyan_error", "清言账号不可用或已达到本机每小时请求上限。", cancellation.Token); return; }
                    if (selected == null) { var rem = QueueTimeout - queued.Elapsed; if (rem <= TimeSpan.Zero) { if (resume != null) { _ = resume.Slot.Client.DeleteAsync(resume.Conversation); resume = null; } log?.Invoke($"清言账号正忙，一条请求排队超过 {QueueTimeout.TotalSeconds:0} 秒，已放弃。"); await OpenAiSse.WriteErrorAsync(context, 503, "qingyan_error", $"清言账号正忙，排队超过 {QueueTimeout.TotalSeconds:0} 秒，已放弃本条请求，避免之后回复过时的消息。", cancellation.Token); return; } var wait = rem; if (nextQuota is { } q) { var qd = q - DateTimeOffset.UtcNow; wait = qd <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(5) : qd < wait ? qd : wait; } try { await waitSignal.WaitAsync(wait, cancellation.Token); } catch (TimeoutException) { } }
                }
                acquired = true;
            }
            finally { Interlocked.Decrement(ref pending); }

            var delay = selected.LastStart.AddMilliseconds(1500) - DateTimeOffset.UtcNow; if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation.Token);
            selected.LastStart = DateTimeOffset.UtcNow; Volatile.Write(ref selected.State, 1); Interlocked.Increment(ref total); counted = true;
            string id = "chatcmpl-" + Guid.NewGuid().ToString("N"); long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            byte[] prefix = stream ? OpenAiSse.ChunkPrefix(id, created, "qingyan-default") : [];
            var text = new StringBuilder(); var reasoning = new StringBuilder(); bool started = false, plain = !tools.Enabled; int sent = 0;
            void Begin() { if (started) return; started = true; OpenAiSse.PrepareStreamHeaders(context); OpenAiSse.WriteRoleChunk(context.Response.BodyWriter, prefix); }
            for (int attempt = 0; ; attempt++)
            {
                bool cont = resume != null && attempt == 0, received = false;
                turn = new QingyanTurn(cont ? tools.Continuation(from) : tools.Prompt, search, settings.QingyanThinking, cont ? resume!.Conversation : "", reuse);
                try
                {
                    await foreach (var delta in selected.Client.ChatAsync(turn, cancellation.Token))
                    {
                        received = true; text.Append(delta.Text); reasoning.Append(delta.Reasoning); if (text.Length + reasoning.Length > 1024 * 1024) throw new UpstreamException(502, "清言回复过长，已中止本次请求。");
                        if (!stream) continue;
                        if (delta.Reasoning.Length > 0) { Begin(); OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"reasoning_content\":"u8, delta.Reasoning); await OpenAiSse.FlushAsync(context, cancellation.Token); }
                        plain = plain || tools.StreamsAsText(text);
                        if (plain && text.Length > sent) { Begin(); OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"content\":"u8, text.ToString(sent, text.Length - sent)); sent = text.Length; await OpenAiSse.FlushAsync(context, cancellation.Token); }
                    }
                    break;
                }
                catch (UpstreamException ex) when (cont && !received && ex.Status is not (401 or 429 or 504)) { log?.Invoke("续接清言会话未成功，已改用新会话重新发送完整历史。"); _ = selected.Client.DeleteAsync(resume!.Conversation); }
            }
            string reply = turn.Reply.Length > 0 ? turn.Reply : text.ToString(), images = ""; IReadOnlyList<QingyanToolCall> calls = [];
            if (tools.Enabled)
            {
                var cands = new[] { reply, text.ToString() }.Where(c => c.Length > 0).Distinct().ToArray(); UpstreamException? failure = null;
                foreach (string c in cands) { try { calls = tools.Parse(c); reply = c; failure = null; break; } catch (UpstreamException ex) { failure ??= ex; } }
                if (failure != null) { foreach (string c in cands) log?.Invoke("清言工具调用格式无法识别，原始回复（前 800 字）：" + LogRedactor.Redact((c.Length > 800 ? c[..800] + "…" : c).Replace("\r", "").Replace("\n", "⏎"), settings, "")); throw failure; }
            }
            if (turn.DrewImage && calls.Count == 0) { if (tools.Enabled) throw new UpstreamException(502, "清言使用了网页内置画图，没有调用客户端提供的画图工具，本次按失败处理。请重试，或改用其他模型通道画图。"); images = string.Concat(turn.Images.Select(url => "\n\n![图像](" + url + ")")); reply += images; }
            if (reuse && turn.Conversation.Length > 0) { lock (kept) { string key = tools.ReplyKey(reply, calls); if (kept.Remove(key, out var rep) && rep.Conversation != turn.Conversation) _ = rep.Slot.Client.DeleteAsync(rep.Conversation); kept[key] = new(selected, turn.Conversation, DateTimeOffset.UtcNow); while (kept.Count > 32) { var old = kept.MinBy(k => k.Value.Used); kept.Remove(old.Key); _ = old.Value.Slot.Client.DeleteAsync(old.Value.Conversation); } } stored = true; }
            if (stream) { Begin(); if (calls.Count == 0 && sent == 0 && reply.Length > 0) OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"content\":"u8, reply); else if (calls.Count == 0 && sent > 0) { if (text.Length > sent) OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"content\":"u8, text.ToString(sent, text.Length - sent)); if (images.Length > 0) OpenAiSse.WriteDelta(context.Response.BodyWriter, prefix, "\"content\":"u8, images); } }
            await OpenAiSse.WriteCompletedChatAsync(context, false, stream, Begin, prefix, id, created, "qingyan-default", calls.Count > 0 ? "" : reply, reasoning.ToString(), calls.Select(c => (c.Id, c.Name, c.Arguments)).ToArray(), calls.Count > 0 ? "tool_calls" : "stop", null, cancellation.Token);
            Interlocked.Increment(ref success); Volatile.Write(ref selected.State, 0);
        }
        catch (Exception ex)
        {
            if (turn is { Keep: true, Conversation.Length: > 0 } && !stored && selected != null) _ = selected.Client.DeleteAsync(turn.Conversation); else if (turn == null && resume != null) _ = resume.Slot.Client.DeleteAsync(resume.Conversation);
            if (counted) Interlocked.Increment(ref failed); if (selected != null) Volatile.Write(ref selected.State, ex is UpstreamException { Status: 401 } ? 3 : ex is OperationCanceledException ? 0 : 2);
            if (context.RequestAborted.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            string msg = GatewayHost.ErrorMessage(ex, "清言", acquired, "清言响应超时。", "清言连接失败，请检查网络或网页账号状态。"); if (counted) log?.Invoke(msg);
            await GatewayHost.WriteSafeErrorAsync(context, "qingyan_error", GatewayHost.MapStatus(ex), msg);
        }
        finally { if (acquired) { selected!.Gate.Release(); Interlocked.Exchange(ref slotReleased, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(); } }
    }

    public async ValueTask DisposeAsync() { ready = false; lifetime.Cancel(); Kept[] leftovers; lock (kept) { leftovers = kept.Values.ToArray(); kept.Clear(); } if (leftovers.Length > 0) await Task.WhenAll(leftovers.Select(k => k.Slot.Client.DeleteAsync(k.Conversation, 3))); try { await GatewayHost.StopServerAsync(app); } finally { app = null; http.Dispose(); } }
}
