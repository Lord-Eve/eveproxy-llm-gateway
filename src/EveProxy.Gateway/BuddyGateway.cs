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
    private readonly Slot[] slots;
    private readonly Action<string>? log, restrict;
    private readonly TimeSpan requestTimeout, queueTimeout, busyWaitCap;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object poolLock = new();
    private readonly Func<DateTimeOffset> clock;
    private WebApplication? app;
    private IReadOnlyList<BuddyModel> models = [];
    private bool ready;
    private int cursor, total, success, failed, waiting;
    private DateTimeOffset pausedUntil;
    public bool IsRunning => app != null && !lifetime.IsCancellationRequested;
    // 6004 without a readable reset time, and the pause after 11140, as the work order sets them.
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromHours(1), RestrictionPause = TimeSpan.FromMinutes(30);

    // restrict receives the id of an account the upstream restricted (11140); the caller disables it and saves that.
    public BuddyGateway(Settings settings, Action<string, BuddyTokens>? persist = null, Action<string>? log = null, HttpMessageHandler? handler = null, TimeSpan? requestTimeout = null, TimeSpan? queueTimeout = null,
        Action<string>? restrict = null, Func<DateTimeOffset>? clock = null, TimeSpan? busyWaitCap = null)
    {
        settings.Validate();
        if (settings.Provider is not (Providers.CodeBuddy or Providers.WorkBuddy)) throw new ArgumentException("Buddy 服务需要选择 CodeBuddy 国内版或 WorkBuddy 国际版。");
        this.settings = settings.Clone(); this.restrict = restrict;
        // Upstream wording now reaches the log (6004, 14003, 11140, 11128); it passes the same redaction as
        // engine logs. The accounts are this gateway's own copies, so rotated tokens are redacted too.
        this.log = log == null ? null : line => log(LogRedactor.Redact(line, this.settings, "")); this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.requestTimeout = requestTimeout ?? TimeSpan.FromMinutes(3);
        this.queueTimeout = queueTimeout ?? TimeSpan.FromMinutes(3);
        this.busyWaitCap = busyWaitCap ?? TimeSpan.FromSeconds(60);
        if (this.requestTimeout <= TimeSpan.Zero || this.requestTimeout.TotalMilliseconds > uint.MaxValue - 1 || this.queueTimeout <= TimeSpan.Zero || this.queueTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout), "请求和排队超时必须为有效的正时间。");
        http = GatewayHttp.CreateClient(settings.ProxyUrl, TimeSpan.FromMinutes(3), handler);
        // Validate() allows several enabled accounts only with the pool on; without it this is the one account.
        slots = this.settings.Accounts.Where(a => a.Provider == settings.Provider && a.Enabled)
            .Select(a => new Slot(new BuddyClient(http, a, persist))).ToArray();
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
            // The catalog comes from the first account whose authorization works; the others are refreshed on use.
            // An account whose authorization was refused is set aside; any other failure stops the start.
            UpstreamException? refused = null;
            foreach (var slot in slots)
            {
                try { await slot.Client.EnsureAccessAsync(linked.Token); models = await slot.Client.FetchModelsAsync(linked.Token); break; }
                catch (UpstreamException ex) when (ex.Status == 401 && slots.Length > 1) { refused = ex; slot.Invalid = true; log?.Invoke($"账号「{slot.Client.Account.Name}」授权已失效，号池跳过该账号。"); }
            }
            if (slots.All(slot => slot.Invalid)) throw refused ?? new UpstreamException(401, settings.ProviderName + "授权已失效，请重新登录。");
            if (models.Count == 0) throw new UpstreamException(502, "Buddy 没有返回当前账号的可用模型，请确认授权和模型权限。");
            ready = true; log?.Invoke($"{settings.ProviderName} 本地 API 已启动，模型目录已载入" + (slots.Length > 1 ? $"，号池 {slots.Length} 个账号（{(settings.BuddyRoundRobin ? "轮询" : "用满再换")}）" : "") + "；启动未发送对话。");
        }
        catch { await DisposeAsync(); throw; }
    }

    public JsonElement Status(string resource)
    {
        int idle = 0, busy = 0, error = 0, invalid = 0;
        lock (poolLock)
            foreach (var slot in slots)
                if (slot.Invalid || slot.Restricted) invalid++;
                else if (slot.State == 1) busy++;
                else if (slot.State == 2) error++;
                else idle++;
        return GatewayHost.FormatStatus(resource, Volatile.Read(ref total), Volatile.Read(ref success), Volatile.Read(ref failed), idle, busy, error, invalid);
    }

    // The first account's balance, as before the pool; the desktop queries other accounts itself.
    public Task<BuddyBalance> BalanceAsync(CancellationToken cancellation = default) => slots[0].Client.FetchBalanceAsync(cancellation);

    // Per-account state for the account list: available, cooling for some models, restricted or refused authorization.
    public BuddyPoolSnapshot Snapshot()
    {
        var now = clock();
        lock (poolLock)
            return new(pausedUntil > now ? pausedUntil : null, slots.Select(slot => new BuddyAccountStatus(slot.Client.Account.Id,
                slot.Restricted ? BuddyAccountState.Restricted : slot.Invalid ? BuddyAccountState.Invalid : slot.Cooldowns.Values.Any(until => until > now) ? BuddyAccountState.Cooling : BuddyAccountState.Available,
                slot.Cooldowns.Where(pair => pair.Value > now).OrderBy(pair => pair.Value).Select(pair => new BuddyCooldown(pair.Key, pair.Value)).ToArray())).ToArray());
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token); cancellation.CancelAfter(queueTimeout);
        bool acquired = false, counted = false, queued = false;
        Slot? current = null;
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
            await gate.WaitAsync(cancellation.Token); acquired = true;
            Interlocked.Decrement(ref waiting); queued = false;
            // Queuing must not consume the upstream request's execution window.
            cancellation.Token.ThrowIfCancellationRequested();
            cancellation.CancelAfter(requestTimeout);

            string id = Guid.NewGuid().ToString("N"), completionId = "chatcmpl-" + id, model = request["model"]!.ToString();
            long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool started = false;
            async Task StartStream()
            {
                if (started) return; started = true; OpenAiSse.PrepareStreamHeaders(context);
                if (!responses) await OpenAiSse.WriteChatChunkAsync(context, completionId, created, model, new { role = "assistant", content = "" }, null, cancellation.Token);
            }
            Slot? pinned = null; bool waitedBusy = false; HashSet<Slot>? tried = null;
            // Each pass either ends the request or sets an account aside (6004 cools it for this model and records
            // it in tried), apart from one wait on 14003 with the same account, so the loop is strictly bounded by
            // the number of accounts even if wall-clock time advances past an earlier account's resetAt.
            while (true)
            {
                var slot = Take(model, pinned, tried);
                if (!counted) { Interlocked.Increment(ref total); counted = true; }
                current = slot; lock (poolLock) slot.State = 1;
                var result = new BuddyResult();
                try
                {
                    await foreach (var frame in slot.Client.EventsAsync(request, cancellation.Token))
                    {
                        var delta = result.Add(frame);
                        if (!stream || responses || delta.Text.Length == 0 && delta.Reasoning.Length == 0) continue;
                        await StartStream();
                        if (delta.Text.Length > 0) await OpenAiSse.WriteChatChunkAsync(context, completionId, created, model, new { content = delta.Text }, null, cancellation.Token);
                        if (delta.Reasoning.Length > 0) await OpenAiSse.WriteChatChunkAsync(context, completionId, created, model, new { reasoning_content = delta.Reasoning }, null, cancellation.Token);
                    }
                }
                catch (BuddyUpstreamException refusal) when (!cancellation.IsCancellationRequested)
                {
                    lock (poolLock) slot.State = 0;
                    var wait = refusal.RetryAfter ?? TimeSpan.FromSeconds(5);
                    bool retry = React(slot, model, refusal) && !started
                        && (refusal.Code != BuddyHttp.ModelBusy || !waitedBusy && wait <= busyWaitCap);
                    if (!retry) throw;
                    if (refusal.Code == BuddyHttp.ModelBusy)
                    {
                        waitedBusy = true; pinned = slot;
                        log?.Invoke($"{settings.ProviderName}模型 {model} 繁忙（14003），{Math.Ceiling(wait.TotalSeconds)} 秒后用同一账号重试一次。");
                        await Task.Delay(wait, cancellation.Token);
                    }
                    else
                    {
                        (tried ??= []).Add(slot);
                        pinned = null;
                    }
                    continue;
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
                break;
            }
            Interlocked.Increment(ref success); lock (poolLock) current.State = 0;
        }
        catch (Exception ex)
        {
            if (counted) Interlocked.Increment(ref failed);
            if (current != null)
                lock (poolLock)
                {
                    if (ex is UpstreamException { Status: 401 } and not BuddyUpstreamException) current.Invalid = true;
                    current.State = ex is OperationCanceledException or BuddyUpstreamException or PoolRefusal ? 0 : 2;
                }
            if (context.RequestAborted.IsCancellationRequested || lifetime.IsCancellationRequested) return;
            var retryAt = ex switch { PoolRefusal pool => pool.RetryAt, BuddyUpstreamException upstream => upstream.ResetAt ?? (upstream.RetryAfter is { } after ? clock() + after : null), _ => null };
            if (retryAt is { } at && !context.Response.HasStarted)
                context.Response.Headers.RetryAfter = Math.Max(1, (long)Math.Ceiling((at - clock()).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            int status = ex switch { UpstreamException upstream => upstream.Status, BadHttpRequestException bad => bad.StatusCode, JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException => 400, OperationCanceledException => 504, _ => 502 };
            string message = ex switch { UpstreamException => LogRedactor.Redact(ex.Message, settings, ""), ArgumentException => ex.Message, OperationCanceledException => acquired ? "Buddy 上游请求超时。" : "Buddy 排队或读取请求超时。", JsonException or InvalidOperationException or KeyNotFoundException or FormatException => "请求字段或 JSON 格式无效。", BadHttpRequestException => $"请求体无效或超过 {BuddyProtocol.MaxRequestBytes / 1024 / 1024} MB。", _ => "Buddy 连接失败，请检查网络。" };
            if (counted) log?.Invoke(message);
            try { await ErrorAsync(context, status, message, context.RequestAborted); } catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
        }
        finally { if (queued) Interlocked.Decrement(ref waiting); if (acquired) gate.Release(); }
    }

    // Chooses the account for one upstream attempt and takes its hourly allowance, or refuses the request.
    private Slot Take(string model, Slot? pinned, HashSet<Slot>? tried)
    {
        var now = clock(); string name = settings.ProviderName;
        lock (poolLock)
        {
            if (slots.All(slot => slot.Invalid || slot.Restricted))
                throw slots.Any(slot => slot.Restricted)
                    ? new PoolRefusal(403, $"{name}启用的账号都已受限（上游代码 11140），需要向官方申诉；该账号已停用。", null)
                    : new PoolRefusal(503, "Buddy 授权已失效，请停止服务并重新登录。", null);
            if (pausedUntil > now)
                throw new PoolRefusal(503, $"{name}有账号受限（上游代码 11140），号池暂停到 {FormatLocal(pausedUntil)}，期间不发送对话，以免连带其他账号。", pausedUntil);
            var order = pinned != null ? [pinned] : Enumerable.Range(0, slots.Length).Select(i => slots[(cursor + i) % slots.Length]).ToArray();
            DateTimeOffset? earliest = null; bool cooling = false, capped = false;
            foreach (var slot in order)
            {
                if (slot.Invalid || slot.Restricted) continue;
                if (pinned == null && tried != null && tried.Contains(slot))
                {
                    cooling = true;
                    if (slot.Cooldowns.TryGetValue(model, out var triedUntil) && triedUntil > now)
                        earliest = earliest is { } e && e < triedUntil ? e : triedUntil;
                    continue;
                }
                if (slot.Cooldowns.TryGetValue(model, out var until))
                {
                    if (until > now) { cooling = true; earliest = earliest is { } e && e < until ? e : until; continue; }
                    slot.Cooldowns.Remove(model);
                }
                // A 14003 retry on the same account belongs to the request already counted against its hour.
                if (pinned == null && !GatewayHost.TryConsumeHourlyQuota(slot.Requests, settings.HourlyQuota))
                {
                    capped = true; var free = slot.Requests.Peek().AddHours(1);
                    earliest = earliest is { } e && e < free ? e : free; continue;
                }
                int index = Array.IndexOf(slots, slot);
                // Sticky: stay on this account until it cools down. Round robin: the next request starts after it.
                cursor = settings.BuddyRoundRobin ? (index + 1) % slots.Length : index;
                return slot;
            }
            if (!cooling) throw new PoolRefusal(429, "已达到本机每账号每小时请求上限。", earliest);
            var recoverAt = earliest ?? now + TimeSpan.FromSeconds(1);
            string which = slots.Length > 1 ? "所有可用账号" : "当前账号";
            throw new PoolRefusal(429, $"{name}{which}的模型 {model} 都在冷却{(capped ? "或已达本机每小时请求上限" : "")}（上游代码 6004），最早 {FormatLocal(recoverAt)} 恢复。", recoverAt);
        }
    }

    // Bookkeeping for a refusal the pool acts on; true when the same request may be sent again.
    private bool React(Slot slot, string model, BuddyUpstreamException refusal)
    {
        var now = clock(); var account = slot.Client.Account;
        switch (refusal.Code)
        {
            case BuddyHttp.RateLimited:
                var until = refusal.ResetAt ?? now + DefaultCooldown;
                lock (poolLock) slot.Cooldowns[model] = until;
                log?.Invoke($"账号「{account.Name}」的模型 {model} 达到上游频率或额度上限（6004），冷却到 {FormatLocal(until)}{(refusal.ResetAt == null ? "（上游未给重置时刻，按 1 小时）" : "")}。");
                return true;
            case BuddyHttp.ModelBusy:
                return true;
            case BuddyHttp.AccountRestricted when refusal.Restricted:
                lock (poolLock) { slot.Restricted = true; pausedUntil = now + RestrictionPause; }
                log?.Invoke($"账号「{account.Name}」被上游限制（11140），已停用并标记为需申诉；号池暂停到 {FormatLocal(now + RestrictionPause)}。");
                try { restrict?.Invoke(account.Id); } catch (Exception) { log?.Invoke("受限账号的停用状态未能保存，请停止服务后手动停用该账号。"); }
                return false;
            default:
                return false;
        }
    }

    // Local wall clock for messages and the account list: HH:mm today, MM-dd HH:mm on another day.
    public static string FormatLocal(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return local.Date == DateTimeOffset.Now.Date ? local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) : local.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class Slot(BuddyClient client)
    {
        public BuddyClient Client { get; } = client;
        public Queue<DateTimeOffset> Requests { get; } = new();
        public Dictionary<string, DateTimeOffset> Cooldowns { get; } = new(StringComparer.Ordinal);
        public bool Invalid, Restricted;
        public int State; // 0 idle, 1 busy, 2 last request failed
    }

    private sealed class PoolRefusal(int status, string message, DateTimeOffset? retryAt) : UpstreamException(status, message)
    {
        public DateTimeOffset? RetryAt { get; } = retryAt;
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

public enum BuddyAccountState { Available, Cooling, Restricted, Invalid }
public sealed record BuddyCooldown(string Model, DateTimeOffset Until);
public sealed record BuddyAccountStatus(string AccountId, BuddyAccountState State, IReadOnlyList<BuddyCooldown> Cooldowns);
public sealed record BuddyPoolSnapshot(DateTimeOffset? PausedUntil, IReadOnlyList<BuddyAccountStatus> Accounts);
