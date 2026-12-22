using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EveProxy.Core;
using EveProxy.Gateway;

int checks = 0;
void Check(bool value, string message) { checks++; if (!value) throw new Exception(message); }
if (args.Length == 1 && args[0] == "--tools-only")
{
    await ToolBridgeChecks.RunAsync(Check);
    Console.WriteLine($"PASS: {checks} Qingyan tool bridge and mock Exa loop checks (no real accounts)");
    return;
}
// Automatic starts retry only failures a network or local proxy coming up later can cure.
Check(GatewayHttp.IsTransientStartFailure(new HttpRequestException("fixture: name not resolved")), "A connection that could not be made must be retried.");
Check(GatewayHttp.IsTransientStartFailure(new HttpRequestException("fixture", null, HttpStatusCode.BadGateway)), "A 5xx carried by HttpRequestException must be retried.");
Check(!GatewayHttp.IsTransientStartFailure(new HttpRequestException("fixture", null, HttpStatusCode.Unauthorized)), "A 4xx answer must not be retried: it would fail the same way again.");
Check(GatewayHttp.IsTransientStartFailure(new UpstreamException(502, "上游连接失败", inner: new HttpRequestException("fixture: connection reset"))), "A wrapped transport failure must be retried.");
Check(!GatewayHttp.IsTransientStartFailure(new UpstreamException(502, "上游返回 502")) && !GatewayHttp.IsTransientStartFailure(new UpstreamException(401, "授权失效")), "An upstream answer must not be retried.");
Check(!GatewayHttp.IsTransientStartFailure(new UpstreamException(502, "fixture", inner: new HttpRequestException("fixture", null, HttpStatusCode.Forbidden))), "A wrapped 4xx answer must not be retried.");
Check(GatewayHttp.IsTransientStartFailure(new UpstreamException(403, "not_available", exitBlocked: true)), "An exit network the upstream refused must be retried: the proxy may not be up yet.");
Check(!GatewayHttp.IsTransientStartFailure(new IOException("端口 22217 已被占用")) && !GatewayHttp.IsTransientStartFailure(new IOException("协议引擎已退出（代码 1）")), "Port conflicts and an exited DeepSeek engine must not be retried.");
Check(!GatewayHttp.IsTransientStartFailure(new InvalidOperationException("没有启用的账号")) && !GatewayHttp.IsTransientStartFailure(new IOException("启动已取消或超过 3 分钟")), "Settings errors and the 3-minute limit must not be retried.");
int Port() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
Settings SettingsFor(int quota = 30) => new() { Provider = Providers.Qingyan, Port = Port(), HourlyQuota = quota, Accounts = [new Account { Name = "本地模拟账号", Provider = Providers.Qingyan, RefreshToken = "fixture-refresh-only-0123456789" }] };
var settings = SettingsFor();
var upstream = new FakeUpstream();
string? rotated = null;
var logs = new List<string>();
await using var gateway = new QingyanGateway(settings, (old, next) => { Check(old == settings.Accounts[0].RefreshToken, "Rotation must identify the original saved account."); rotated = next; }, logs.Add, upstream);
await gateway.StartAsync();
Check(upstream.Refreshes == 1 && upstream.Chats == 0, "Startup must validate login without sending a chat.");
Check(rotated == "fixture-rotated-refresh-0123456789", "Rotated refresh tokens must be persisted by the host callback.");
using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(settings.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) };
using (var response = await http.GetAsync("models")) Check(response.StatusCode == HttpStatusCode.Unauthorized, "Models must require local authentication.");
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
using (var request = new HttpRequestMessage(HttpMethod.Get, "models"))
{
    request.Headers.Add("Origin", "https://untrusted.example");
    using var response = await http.SendAsync(request);
    Check(response.StatusCode == HttpStatusCode.Forbidden && !response.Headers.Contains("Access-Control-Allow-Origin"), "Browser origins must not be allowed even with a local key.");
}
using (var response = await http.GetAsync("models"))
{
    string listed = await response.Content.ReadAsStringAsync();
    Check(response.IsSuccessStatusCode && listed.Contains("qingyan-default"), "Model discovery must use the selected web platform alias.");
    using var models = JsonDocument.Parse(listed);
    Check(models.RootElement.GetProperty("data")[0].GetProperty("free").ValueKind == JsonValueKind.True, "The free Qingyan web mode must be listed as free.");
}
using (var response = await http.GetAsync("../admin/api/status")) Check(response.StatusCode == HttpStatusCode.NotFound, "Public API keys must not expose administrative routes.");
async Task<HttpResponseMessage> Chat(string json) => await http.PostAsync("chat/completions", new StringContent(json, Encoding.UTF8, "application/json"));
const string requestBody = """{"model":"qingyan-default","messages":[{"role":"user","content":"测试提问"}]}""";
using (var response = await Chat(requestBody))
{
    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check(response.IsSuccessStatusCode && body.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() == "你好，世界🐳！", "Non-streaming output must decode fragmented UTF-8, strip the prompt echo and deduplicate snapshots.");
}
using (var response = await Chat("""{"model":"qingyan-default","stream":true,"messages":[{"role":"system","content":"只用中文"},{"role":"user","content":"记住鲸鱼"},{"role":"assistant","content":"好的"},{"role":"user","content":[{"type":"text","text":"我说了什么"}]}]}"""))
{
    string body = await response.Content.ReadAsStringAsync();
    Check(response.Content.Headers.ContentType?.MediaType == "text/event-stream" && body.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal), "A successful stream must finish with the OpenAI DONE marker.");
    var content = new StringBuilder(); bool stopped = false, thought = false;
    foreach (var line in body.Split('\n').Where(l => l.StartsWith("data: {") ))
    {
        using var frame = JsonDocument.Parse(line[6..]);
        var choice = frame.RootElement.GetProperty("choices")[0];
        var delta = choice.GetProperty("delta");
        if (delta.TryGetProperty("content", out var text)) content.Append(text.GetString());
        thought |= delta.TryGetProperty("reasoning_content", out _);
        stopped |= choice.GetProperty("finish_reason").ToString() == "stop";
    }
    Check(content.ToString() == "你好，世界🐳！" && stopped && thought, "Streaming snapshots must not duplicate text or lose reasoning deltas.");
    Check(upstream.LastPrompt.Contains("[system]\n只用中文") && upstream.LastPrompt.Contains("[assistant]\n好的") && upstream.LastPrompt.Contains("我说了什么"), "Multi-turn text must carry all roles and history into the web prompt.");
}
await Until(() => upstream.Deletes == 2);
Check(upstream.Refreshes == 1 && upstream.Deletes == 2, "Reuse cached access tokens and delete each temporary conversation.");
using (var response = await Chat("""{"model":"qingyan-default","messages":[{"role":"user","content":"你好"}]}"""))
{
    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    Check(response.IsSuccessStatusCode && body.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() == "你好，世界🐳！", "A reply that starts with the prompt must retain its own text after the separate echoed question is removed.");
}
foreach (string invalid in new[] {
    """{"model":"qingyan-default","messages":[{"role":"user","content":"hi"}],"tools":[{}]}""",
    """{"model":"qingyan-default","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://example.test/a"}}]}]}""",
    """{"model":"deepseek-default","messages":[{"role":"user","content":"hi"}]}""",
    "{" })
{
    using var response = await Chat(invalid);
    Check(response.StatusCode == HttpStatusCode.BadRequest, "Unsupported features and invalid requests must fail explicitly before reaching upstream.");
}
Check(upstream.Chats == 3, "Rejected requests must not consume upstream calls.");
upstream.Mode = "truncated";
using (var response = await Chat(requestBody.Replace("\"messages\"", "\"stream\":true,\"messages\"")))
{
    string body = await response.Content.ReadAsStringAsync();
    Check(body.Contains("qingyan_error") && !body.Contains("[DONE]") && !body.Contains("\"finish_reason\":\"stop\""), "A truncated stream must return an error without a successful finish marker.");
}
upstream.Mode = "rate";
using (var response = await Chat(requestBody)) Check((int)response.StatusCode == 429, "Upstream rate limits must remain distinguishable.");
upstream.Mode = "bad-json";
using (var response = await Chat(requestBody)) Check((int)response.StatusCode == 502, "Malformed upstream frames must be protocol errors, not client request errors.");
upstream.Mode = "auth";
using (var response = await Chat(requestBody)) Check((int)response.StatusCode == 401, "Expired upstream login must invalidate the account.");
Check(gateway.Status("stats").GetProperty("success_requests").GetInt32() == 3 && gateway.Status("stats").GetProperty("failed_requests").GetInt32() == 4 && gateway.Status("status").GetProperty("invalid").GetInt32() == 1, "Statistics must distinguish real completions from truncation, transport errors and auth failures.");
Check(!string.Join('\n', logs).Contains("fixture-access") && !string.Join('\n', logs).Contains("fixture-refresh"), "Logs must never expose upstream credentials.");

var limitedSettings = SettingsFor(1); var limitedUpstream = new FakeUpstream();
await using (var limited = new QingyanGateway(limitedSettings, handler: limitedUpstream))
{
    await limited.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(limitedSettings.BaseUrl + "/") };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", limitedSettings.ApiKey);
    using var first = await client.PostAsync("chat/completions", new StringContent(requestBody, Encoding.UTF8, "application/json"));
    using var second = await client.PostAsync("chat/completions", new StringContent(requestBody, Encoding.UTF8, "application/json"));
    Check(first.IsSuccessStatusCode && (int)second.StatusCode == 429 && limitedUpstream.Chats == 1, "The configured hourly quota must prevent an extra upstream call.");
}
var invalidUpstream = new FakeUpstream { Mode = "invalid-refresh" };
await using (var invalid = new QingyanGateway(SettingsFor(), handler: invalidUpstream))
{
    await invalid.StartAsync();
    Check(invalid.Status("status").GetProperty("invalid").GetInt32() == 1 && invalid.Status("status").GetProperty("idle").GetInt32() == 0, "Business status 40102 must never be shown as a ready account.");
}
var cancelSettings = SettingsFor(); var cancelUpstream = new FakeUpstream { Mode = "wait" };
await using (var canceled = new QingyanGateway(cancelSettings, handler: cancelUpstream))
{
    await canceled.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(cancelSettings.BaseUrl + "/") };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cancelSettings.ApiKey);
    var pending = client.PostAsync("chat/completions", new StringContent(requestBody, Encoding.UTF8, "application/json"));
    await cancelUpstream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var watch = Stopwatch.StartNew(); await canceled.DisposeAsync();
    try { using var response = await pending; } catch (HttpRequestException) { }
    Check(watch.Elapsed < TimeSpan.FromSeconds(6), "Stopping must cancel active upstream requests and release the local listener.");
    var listener = new TcpListener(IPAddress.Loopback, cancelSettings.Port); listener.Start(); listener.Stop();
    Check(true, "The stopped local API port must be reusable.");
}
var occupiedSettings = SettingsFor(); var occupiedUpstream = new FakeUpstream();
var occupiedPort = new TcpListener(IPAddress.Loopback, occupiedSettings.Port); occupiedPort.Start();
await using (var occupied = new QingyanGateway(occupiedSettings, handler: occupiedUpstream))
{
    bool rejected = false;
    try { await occupied.StartAsync(); } catch (IOException) { rejected = true; }
    finally { occupiedPort.Stop(); }
    Check(rejected && occupiedUpstream.Refreshes == 0, "An occupied local port must fail before transmitting credentials.");
}
async Task<(QingyanGateway Gateway, HttpClient Client)> Open(Settings value, FakeUpstream fake)
{
    var opened = new QingyanGateway(value, handler: fake);
    await opened.StartAsync();
    var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(value.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(20) };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", value.ApiKey);
    return (opened, client);
}
Task<HttpResponseMessage> Post(HttpClient client, string json) => client.PostAsync("chat/completions", new StringContent(json, Encoding.UTF8, "application/json"));
async Task Until(Func<bool> condition) { for (int i = 0; i < 50 && !condition(); i++) await Task.Delay(100); }

// Two accounts answer in parallel; one account still answers one request at a time.
foreach (int accounts in new[] { 2, 1 })
{
    var parallelSettings = SettingsFor();
    if (accounts == 2) parallelSettings.Accounts.Add(new Account { Name = "第二个模拟账号", Provider = Providers.Qingyan, RefreshToken = "fixture-refresh-only-0123456789-second" });
    var slow = new FakeUpstream { Mode = "slow" };
    var (opened, client) = await Open(parallelSettings, slow);
    await using (opened) using (client)
    {
        var watch = Stopwatch.StartNew();
        var replies = await Task.WhenAll(Post(client, requestBody), Post(client, requestBody));
        Check(replies.All(r => r.IsSuccessStatusCode), "Concurrent requests must both succeed.");
        Check(accounts == 2 ? slow.MaxActive == 2 && watch.Elapsed < TimeSpan.FromSeconds(1.9) : slow.MaxActive == 1, accounts == 2 ? "Separate accounts must answer concurrently." : "One account must never receive overlapping chats.");
        foreach (var reply in replies) reply.Dispose();
    }
}
// Conversation cleanup must not hold back the reply.
var cleanupUpstream = new FakeUpstream { Mode = "slow-delete" };
var (cleanupGateway, cleanupClient) = await Open(SettingsFor(), cleanupUpstream);
await using (cleanupGateway) using (cleanupClient)
{
    var watch = Stopwatch.StartNew();
    using var response = await Post(cleanupClient, requestBody);
    Check(response.IsSuccessStatusCode && watch.Elapsed < TimeSpan.FromSeconds(2), "Deleting the temporary web conversation must happen after the reply is returned.");
}
// Conversation reuse: an extended history continues the kept conversation and sends only new turns.
var reuseSettings = SettingsFor(); reuseSettings.QingyanReuseConversation = true;
var reuseUpstream = new FakeUpstream();
var (reuseGateway, reuseClient) = await Open(reuseSettings, reuseUpstream);
await using (reuseGateway) using (reuseClient)
{
    using (var first = await Post(reuseClient, """{"model":"qingyan-default","messages":[{"role":"system","content":"只用中文"},{"role":"user","content":"记住鲸鱼"}]}""")) Check(first.IsSuccessStatusCode && reuseUpstream.LastConversation == "", "The first turn must open a new conversation.");
    using (var second = await Post(reuseClient, """{"model":"qingyan-default","messages":[{"role":"system","content":"只用中文"},{"role":"user","content":"记住鲸鱼"},{"role":"assistant","content":"你好，世界🐳！"},{"role":"user","content":"我说了什么"}]}"""))
        Check(second.IsSuccessStatusCode && reuseUpstream.LastConversation == "fixture-conversation" && reuseUpstream.LastPrompt == "我说了什么", "A request extending the kept history must continue it with only the new message.");
    Check(reuseUpstream.Deletes == 0, "Kept conversations must not be deleted while they can still be continued.");
    using (var changed = await Post(reuseClient, """{"model":"qingyan-default","messages":[{"role":"system","content":"换一个人设"},{"role":"user","content":"记住鲸鱼"},{"role":"assistant","content":"你好，世界🐳！"},{"role":"user","content":"我说了什么"}]}"""))
        Check(changed.IsSuccessStatusCode && reuseUpstream.LastConversation == "" && reuseUpstream.LastPrompt.Contains("[system]\n换一个人设"), "A changed history must start a new conversation with the full transcript.");
    reuseUpstream.Mode = "reject-continue";
    using (var retried = await Post(reuseClient, """{"model":"qingyan-default","messages":[{"role":"system","content":"只用中文"},{"role":"user","content":"记住鲸鱼"},{"role":"assistant","content":"你好，世界🐳！"},{"role":"user","content":"我说了什么"},{"role":"assistant","content":"你好，世界🐳！"},{"role":"user","content":"再说一遍"}]}"""))
        Check(retried.IsSuccessStatusCode && reuseUpstream.LastConversation == "" && reuseUpstream.LastPrompt.Contains("[user]\n再说一遍") && reuseUpstream.LastPrompt.Contains("[system]\n只用中文"), "A rejected continuation must fall back to a new conversation with the full history.");
}
Check(reuseUpstream.Deletes >= 3, "Stopping must delete conversations that were kept for reuse.");
// A continuation takes its kept conversation out of the reuse table. If its client leaves while it waits
// for a busy account, nothing else refers to that conversation any more (verification/tla/QingyanScheduler.tla).
var leftSettings = SettingsFor(); leftSettings.QingyanReuseConversation = true;
var leftUpstream = new FakeUpstream();
var (leftGateway, leftClient) = await Open(leftSettings, leftUpstream);
await using (leftGateway) using (leftClient)
{
    using (var first = await Post(leftClient, """{"model":"qingyan-default","messages":[{"role":"user","content":"记住鲸鱼"}]}""")) Check(first.IsSuccessStatusCode && leftUpstream.Deletes == 0, "The first reply must be kept for reuse.");
    leftUpstream.Mode = "wait";
    var blocker = Post(leftClient, """{"model":"qingyan-default","messages":[{"role":"user","content":"另一个话题"}]}""");
    await Until(() => leftUpstream.Chats == 2);
    using (var leaving = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
    {
        try { using var abandoned = await leftClient.PostAsync("chat/completions", new StringContent("""{"model":"qingyan-default","messages":[{"role":"user","content":"记住鲸鱼"},{"role":"assistant","content":"你好，世界🐳！"},{"role":"user","content":"我说了什么"}]}""", Encoding.UTF8, "application/json"), leaving.Token); }
        catch (OperationCanceledException) { }
    }
    await Until(() => leftUpstream.Deletes == 1);
    Check(leftUpstream.Chats == 2 && leftUpstream.Deletes == 1, "A continuation abandoned while its account was busy must delete the kept conversation it took.");
    await leftGateway.DisposeAsync();
    try { using var ignored = await blocker; } catch (HttpRequestException) { }
}
// Second half of v1.0.3 kept-conversation leak (QingyanScheduler.tla): two identical requests
// producing identical replies under distinct upstream conversation IDs collide on the same reuse
// key; storing the newer conversation must delete the replaced older one instead of leaking it.
var dupSettings = SettingsFor(); dupSettings.QingyanReuseConversation = true;
var dupUpstream = new FakeUpstream { SequentialConversations = true };
var (dupGateway, dupClient) = await Open(dupSettings, dupUpstream);
await using (dupGateway) using (dupClient)
{
    using (var first = await Post(dupClient, requestBody)) Check(first.IsSuccessStatusCode && dupUpstream.Deletes == 0, "The first identical request must keep its conversation.");
    using (var second = await Post(dupClient, requestBody)) Check(second.IsSuccessStatusCode, "The second identical request must succeed.");
    await Until(() => dupUpstream.Deletes == 1);
    Check(dupUpstream.Deletes == 1 && dupUpstream.DeletedIds.Contains("fixture-conversation-1"), "Overwriting a kept reuse key with a newer conversation must delete the replaced conversation.");
}
await Until(() => dupUpstream.Deletes == 2);
Check(dupUpstream.Deletes == 2 && dupUpstream.DeletedIds.Contains("fixture-conversation-2"), "Stopping must delete the remaining kept conversation too.");
// An overloaded web service holds requests for minutes; the gateway must give up early instead of
// answering long after the chat moved on.
QingyanClient.FirstFrameTimeout = TimeSpan.FromSeconds(1); QingyanClient.IdleTimeout = TimeSpan.FromSeconds(1);
try
{
    foreach (var (mode, expected, label) in new[] { ("wait", "没有开始回复", "no first frame"), ("stall", "停顿", "a stalled stream") })
    {
        var hung = new FakeUpstream { Mode = mode };
        var (hungGateway, hungClient) = await Open(SettingsFor(), hung);
        await using (hungGateway) using (hungClient)
        {
            var watch = Stopwatch.StartNew();
            using var response = await Post(hungClient, requestBody);
            string body = await response.Content.ReadAsStringAsync();
            Check((int)response.StatusCode == 504 && body.Contains(expected) && watch.Elapsed < TimeSpan.FromSeconds(5), "Upstream with " + label + " must fail within the watchdog time.");
        }
    }
    // v0.6.7: a kept continuation that times out (504) must NOT retry in a new conversation.
    var contTimeoutSettings = SettingsFor(); contTimeoutSettings.QingyanReuseConversation = true;
    var contTimeoutUpstream = new FakeUpstream();
    var (contTimeoutGateway, contTimeoutClient) = await Open(contTimeoutSettings, contTimeoutUpstream);
    await using (contTimeoutGateway) using (contTimeoutClient)
    {
        using (var first = await Post(contTimeoutClient, """{"model":"qingyan-default","messages":[{"role":"user","content":"记住鲸鱼"}]}""")) Check(first.IsSuccessStatusCode, "First turn must be kept.");
        contTimeoutUpstream.Mode = "wait";
        int chatsBefore = contTimeoutUpstream.Chats;
        using var contResp = await Post(contTimeoutClient, """{"model":"qingyan-default","messages":[{"role":"user","content":"记住鲸鱼"},{"role":"assistant","content":"你好，世界🐳！"},{"role":"user","content":"继续"}]}""");
        Check((int)contResp.StatusCode == 504 && contTimeoutUpstream.Chats == chatsBefore + 1, "A continuation that times out (504) must not fall back to a second upstream request with a new conversation.");
    }
    QingyanClient.FirstFrameTimeout = TimeSpan.FromSeconds(10); QingyanGateway.QueueTimeout = TimeSpan.FromSeconds(1);
    var busy = new FakeUpstream { Mode = "wait" };
    var (busyGateway, busyClient) = await Open(SettingsFor(), busy);
    await using (busyGateway) using (busyClient)
    {
        var first = Post(busyClient, requestBody);
        await busy.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var watch = Stopwatch.StartNew();
        using var queued = await Post(busyClient, requestBody);
        Check((int)queued.StatusCode == 503 && (await queued.Content.ReadAsStringAsync()).Contains("排队超过") && watch.Elapsed < TimeSpan.FromSeconds(4) && busy.Chats == 1, "A request queued behind a busy account must be dropped instead of being answered minutes later.");
        await busyGateway.DisposeAsync();
        try { using var ignored = await first; } catch (HttpRequestException) { }
    }
}
finally { QingyanClient.FirstFrameTimeout = TimeSpan.FromSeconds(45); QingyanClient.IdleTimeout = TimeSpan.FromSeconds(60); QingyanGateway.QueueTimeout = TimeSpan.FromSeconds(60); }
foreach (var (mode, code) in new[] { ("bad-gateway", 502), ("service-unavailable", 503), ("gateway-timeout", 504) })
{
    var overloaded = new FakeUpstream { Mode = mode };
    var (overloadedGateway, overloadedClient) = await Open(SettingsFor(), overloaded);
    await using (overloadedGateway) using (overloadedClient)
    {
        using var response = await Post(overloadedClient, requestBody);
        Check((int)response.StatusCode == 502 && (await response.Content.ReadAsStringAsync()).Contains($"繁忙或超时（HTTP {code}）"), $"An upstream {code} must be reported as a busy web service.");
    }
}
// v1.5.1 regression: Qingyan local gateway raises Kestrel body limit above 1 MB (to 32 MB).
{
    var largeUpstream = new FakeUpstream();
    var (largeGateway, largeClient) = await Open(SettingsFor(), largeUpstream);
    await using (largeGateway) using (largeClient)
    {
        string largeBody = JsonSerializer.Serialize(new { model = "qingyan-default", stream = false, messages = new[] { new { role = "user", content = new string('b', 1_200_000) } } });
        using var largeResp = await Post(largeClient, largeBody);
        Check(largeResp.StatusCode == HttpStatusCode.OK && (await largeResp.Content.ReadAsStringAsync()).Contains("你好，世界"), $"Qingyan local gateway must accept request bodies larger than 1 MB (got {(int)largeResp.StatusCode}).");
    }
}
// Fix #2 regression: QingyanClient must never silently use an unsaved rotated refresh token after a transient save failure,
// and must retry persistence with the original persisted token before touching upstream again.
{
    int refreshCalls = 0;
    using var rotHttp = new HttpClient(new StubQingyanRefresh(req =>
    {
        refreshCalls++;
        string bearer = req.Headers.Authorization?.Parameter ?? "";
        if (bearer is not ("fixture-refresh-only-0123456789" or "fixture-rotated-refresh-0123456789"))
            throw new Exception("Unexpected Qingyan refresh token: " + bearer);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"code":0,"result":{"access_token":"fixture-access-only","refresh_token":"fixture-rotated-refresh-0123456789"}}""", Encoding.UTF8, "application/json")
        };
    }));
    var rotAccount = new Account { Provider = Providers.Qingyan, Name = "轮换落盘测试", RefreshToken = "fixture-refresh-only-0123456789" };
    int saveCalls = 0; string savedOld = "", savedNext = "";
    var rotClient = new QingyanClient(rotHttp, rotAccount, (oldTok, nextTok) =>
    {
        saveCalls++;
        if (saveCalls <= 2) throw new IOException("simulated transient DPAPI write failure");
        savedOld = oldTok; savedNext = nextTok;
    });
    int firstStatus = 0, secondStatus = 0;
    try { await rotClient.CheckAsync(CancellationToken.None); } catch (UpstreamException ex) { firstStatus = ex.Status; }
    try { await rotClient.CheckAsync(CancellationToken.None); } catch (UpstreamException ex) { secondStatus = ex.Status; }
    int refreshesAfterFailedRetry = refreshCalls;
    await rotClient.CheckAsync(CancellationToken.None);
    Check(firstStatus == 503 && secondStatus == 503 && saveCalls == 3 && refreshesAfterFailedRetry == 1
        && savedOld == "fixture-refresh-only-0123456789" && savedNext == "fixture-rotated-refresh-0123456789",
        $"QingyanClient must keep retrying unsaved rotation with the original persisted token before touching upstream (first={firstStatus}, second={secondStatus}, saves={saveCalls}, refreshesAfter2={refreshesAfterFailedRetry}, old={savedOld}).");
}
// PR #30 review regressions: invalid UTF-8 SSE replacement and quota-recovery wakeup for queued multi-account requests.
{
    var utf8Upstream = new FakeUpstream { Mode = "invalid-utf8" };
    var (utf8Gateway, utf8Client) = await Open(SettingsFor(), utf8Upstream);
    await using (utf8Gateway) using (utf8Client)
    {
        using var resp = await Post(utf8Client, requestBody);
        using var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        string content = body.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        Check(resp.IsSuccessStatusCode && content.StartsWith("你好", StringComparison.Ordinal) && content.Contains('\uFFFD'),
            $"Invalid UTF-8 bytes in Qingyan SSE must be replaced with U+FFFD instead of failing with 400 (status={(int)resp.StatusCode}).");
    }

    var quotaWakeSettings = SettingsFor(quota: 2);
    quotaWakeSettings.Accounts.Add(new Account { Name = "第二个模拟账号", Provider = Providers.Qingyan, RefreshToken = "fixture-refresh-only-0123456789-second" });
    var quotaWakeUpstream = new FakeUpstream { Mode = "block-first" };
    QingyanGateway.QueueTimeout = TimeSpan.FromSeconds(10);
    try
    {
        var (qwGateway, qwClient) = await Open(quotaWakeSettings, quotaWakeUpstream);
        await using (qwGateway) using (qwClient)
        {
            var slotsField = typeof(QingyanGateway).GetField("slots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var slotList = (System.Collections.IList)slotsField.GetValue(qwGateway)!;
            var reqQueue = (Queue<DateTimeOffset>)slotList[0]!.GetType().GetProperty("Requests")!.GetValue(slotList[0])!;
            // Cap slot 0 right now, with its oldest request expiring in ~250ms.
            reqQueue.Enqueue(DateTimeOffset.UtcNow.AddHours(-1).AddMilliseconds(250));
            reqQueue.Enqueue(DateTimeOffset.UtcNow);
            var blocked = Post(qwClient, requestBody);
            await quotaWakeUpstream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var watch = Stopwatch.StartNew();
            using var wokenResp = await Post(qwClient, requestBody);
            watch.Stop();
            Check(wokenResp.IsSuccessStatusCode && watch.Elapsed < TimeSpan.FromSeconds(4) && quotaWakeUpstream.Chats == 2,
                $"Queued Qingyan request must wake when a capped account's hourly quota recovers (status={(int)wokenResp.StatusCode}, elapsed={watch.ElapsedMilliseconds}ms, chats={quotaWakeUpstream.Chats}).");
            await qwGateway.DisposeAsync();
            try { using var ignored = await blocked; } catch (HttpRequestException) { }
        }
    }
    finally { QingyanGateway.QueueTimeout = TimeSpan.FromSeconds(60); }
}
await ToolBridgeChecks.RunAsync(Check);
Console.WriteLine($"PASS: {checks} Qingyan gateway and mock upstream checks (no real accounts)");

sealed class FakeUpstream : HttpMessageHandler
{
    public int Refreshes, Chats, Deletes, Active, MaxActive;
    public bool SequentialConversations;
    public List<string> DeletedIds { get; } = [];
    public string Mode = "normal", LastPrompt = "", LastConversation = "";
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        if (request.RequestUri?.Host != "chatglm.cn" || request.RequestUri.Scheme != "https") throw new Exception("Credentials must only be sent to the fixed HTTPS origin.");
        if (!request.Headers.Contains("X-Sign") || !request.Headers.Contains("X-Timestamp")) throw new Exception("Signed web headers are required.");
        string path = request.RequestUri.AbsolutePath;
        if (path.EndsWith("/refresh"))
        {
            Interlocked.Increment(ref Refreshes);
            if (request.Headers.Authorization?.Parameter?.StartsWith("fixture-refresh-only-0123456789") != true) throw new Exception("Refresh must use the account refresh token.");
            return Json(Mode == "invalid-refresh" ? """{"status":40102,"message":"unauthorized"}""" : """{"code":0,"result":{"access_token":"fixture-access-only","refresh_token":"fixture-rotated-refresh-0123456789"}}""");
        }
        if (request.Headers.Authorization?.Parameter != "fixture-access-only") throw new Exception("Chat and cleanup must use an access token, not the refresh token.");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellation));
        if (path.EndsWith("/delete"))
        {
            if (!body.RootElement.TryGetProperty("assistant_id", out _) || !body.RootElement.TryGetProperty("conversation_id", out _)) throw new Exception("Cleanup requires both IDs.");
            if (Mode == "slow-delete") await Task.Delay(3000, cancellation);
            lock (DeletedIds) DeletedIds.Add(body.RootElement.GetProperty("conversation_id").GetString() ?? "");
            Interlocked.Increment(ref Deletes); return Json("{\"code\":0}");
        }
        int chatNumber = Interlocked.Increment(ref Chats); Entered.TrySetResult();
        LastConversation = body.RootElement.GetProperty("conversation_id").GetString()!;
        if (Mode == "reject-continue" && LastConversation.Length > 0) return Json("""{"status":10001,"message":"conversation not found"}""");
        if (Mode == "wait" || Mode == "block-first" && chatNumber == 1) await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        if (Mode == "slow")
        {
            int now = Interlocked.Increment(ref Active);
            lock (this) MaxActive = Math.Max(MaxActive, now);
            await Task.Delay(1000, cancellation);
            Interlocked.Decrement(ref Active);
        }
        if (Mode == "rate") return new(HttpStatusCode.TooManyRequests) { Content = new StringContent("upstream detail must stay private") };
        if (Mode == "bad-gateway") return new(HttpStatusCode.BadGateway) { Content = new StringContent("<html>502</html>") };
        if (Mode == "service-unavailable") return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("<html>503</html>") };
        if (Mode == "gateway-timeout") return new(HttpStatusCode.GatewayTimeout) { Content = new StringContent("<html>504</html>") };
        if (Mode == "stall") return new(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(new { conversation_id = "fixture-conversation", status = "processing", parts = new[] { new { content = new[] { new { type = "text", text = "开头" } } } } }) + "\n\n"))) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } };
        if (Mode == "auth") return new(HttpStatusCode.Unauthorized) { Content = new StringContent("fixture-access-only") };
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        if (content.ValueKind != JsonValueKind.Array) throw new Exception("Web content must use content blocks.");
        LastPrompt = content[0].GetProperty("text").GetString()!;
        string convId = SequentialConversations ? $"fixture-conversation-{Chats}" : "fixture-conversation";
        string Frame(string text, string state) => "data: " + JsonSerializer.Serialize(new { conversation_id = convId, status = state, parts = new object[] { new { content = new[] { new { type = "text", text = LastPrompt } } }, new { content = new[] { new { type = "text", text } } }, new { content = new[] { new { type = "text", text } } }, new { content = new[] { new { type = "think", think = "模拟思考" } } } } }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\r\n\r\n";
        if (Mode == "invalid-utf8")
        {
            byte[] raw = [.. Encoding.UTF8.GetBytes("data: {\"conversation_id\":\"fixture-conversation\",\"status\":\"finish\",\"parts\":[{\"content\":[{\"type\":\"text\",\"text\":\"你好"), 0xFF, 0xFE, .. Encoding.UTF8.GetBytes("\"}]}]}\n\n")];
            return new(HttpStatusCode.OK) { Content = new StreamContent(new FragmentedStream(raw)) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } };
        }
        string sse = Mode == "bad-json" ? "data: {bad\n\n" : Frame("你好", "processing") + (Mode == "truncated" ? "" : Frame("你", "processing") + Frame("你好，世界🐳！", "finish"));
        // Emit literal UTF-8 and split even within multi-byte scalars.
        return new(HttpStatusCode.OK) { Content = new StreamContent(new FragmentedStream(Encoding.UTF8.GetBytes(sse))) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } };
    }
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
}

// Sends its bytes, then never sends more: an upstream that stops mid-reply.
sealed class StallingStream(byte[] bytes) : MemoryStream(bytes)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await base.ReadAsync(buffer, cancellationToken);
        if (read > 0) return read;
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
}

sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => base.ReadAsync(buffer, offset, Math.Min(count, 1), cancellationToken);
}

sealed class StubQingyanRefresh(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(handler(request));
}
