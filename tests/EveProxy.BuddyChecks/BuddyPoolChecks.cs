using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveProxy.Core;
using EveProxy.Gateway;

// Account pool and upstream error-code handling against scripted mock responses; no real account or model call.
internal static class BuddyPoolChecks
{
    private static readonly TimeZoneInfo Beijing = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");

    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool ok, string message) { checks++; if (!ok) throw new Exception(message); }

        // The pool stays off by default, and then a second enabled account is refused as before.
        Check(!new Settings().BuddyPool && !new Settings().BuddyRoundRobin, "The account pool and round robin must default to off.");
        var refused = Fixture(pool: false, enabledB: true);
        Check(Throws(() => refused.Validate()), "Without the pool, two enabled accounts on one Buddy platform must still be refused.");
        var pooled = Fixture(pool: true, enabledB: true); pooled.Validate();
        var twin = Fixture(pool: true, enabledB: true); twin.Accounts[1].BuddyUserId = twin.Accounts[0].BuddyUserId;
        Check(Throws(() => twin.Validate()), "Two enabled accounts of the same upstream user must be refused even with the pool on.");
        var restoredJson = JsonSerializer.Serialize(pooled, SettingsJsonContext.Default.Settings);
        var restored = JsonSerializer.Deserialize(restoredJson, SettingsJsonContext.Default.Settings)!;
        Check(restored.BuddyPool && !restored.BuddyRoundRobin, "The pool switches must survive a settings round trip.");

        // Pool off: only the enabled account is used, even when it cools down; the disabled one is never touched.
        {
            var settings = Fixture(pool: false, enabledB: false); var mock = new PoolBuddy();
            string reset = ResetText(TimeSpan.FromMinutes(40), out var resetAt);
            await using var gateway = new BuddyGateway(settings, handler: mock); await gateway.StartAsync(); using var api = Api(settings);
            using (var ok = await Send(api)) Check(ok.IsSuccessStatusCode && mock.Calls("a") == 1 && mock.Calls("b") == 0, "With the pool off, requests must go to the one enabled account as before.");
            mock.Script("a", RateLimit($"您的使用量已超出频率限制，将在 {reset} 重置"));
            using (var limited = await Send(api))
            {
                string body = await limited.Content.ReadAsStringAsync();
                Check((int)limited.StatusCode == 429 && mock.Calls("a") == 2 && mock.Calls("b") == 0, "With the pool off, 6004 must not move the request to a disabled account.");
                Check(body.Contains(BuddyGateway.FormatLocal(resetAt)) && limited.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.FromMinutes(38) && delta <= TimeSpan.FromMinutes(41),
                    "A cooled single account must answer 429 naming the upstream reset time, with a matching Retry-After: " + body);
            }
            using (var again = await Send(api))
                Check((int)again.StatusCode == 429 && mock.Calls("a") == 2 && (await again.Content.ReadAsStringAsync()).Contains("最早"), "A cooling account must not be asked again before its reset time.");
            using (var other = await Send(api, "glm-5.3"))
                Check(other.IsSuccessStatusCode && mock.Calls("a") == 3, "6004 cools the account only for the model it was refused for.");
            var state = gateway.Snapshot().Accounts.Single();
            Check(state.State == BuddyAccountState.Cooling && state.Cooldowns.Single().Model == Model && Math.Abs((state.Cooldowns.Single().Until - resetAt).TotalSeconds) < 1,
                "The account list must see the cooling model and its reset time.");
        }

        // 6004: cool this account and model until the upstream reset, then retry the same request on the next account.
        foreach (var shape in new[] { "http", "envelope", "frame" })
        {
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy();
            string reset = ResetText(TimeSpan.FromMinutes(25), out var resetAt, english: shape == "envelope");
            string text = shape == "envelope" ? $"usage exceeds frequency limit, but don't worry, your usage will reset at {reset} UTC+8" : $"将在 {reset} 重置";
            mock.Script("a", shape switch { "http" => RateLimit(text), "envelope" => Envelope(6004, text), _ => Frame(6004, text) });
            await using var gateway = new BuddyGateway(settings, handler: mock); await gateway.StartAsync(); using var api = Api(settings);
            using (var response = await Send(api))
                Check(response.IsSuccessStatusCode && mock.Calls("a") == 1 && mock.Calls("b") == 1 && (await Reply(response)) == "ok-b",
                    $"6004 ({shape}) must retry the same request once on the next available account.");
            var a = gateway.Snapshot().Accounts[0];
            Check(a.State == BuddyAccountState.Cooling && Math.Abs((a.Cooldowns.Single().Until - resetAt).TotalSeconds) < 1, $"6004 ({shape}) must cool the account until the reset time the upstream wrote.");
            using (var sticky = await Send(api)) Check(sticky.IsSuccessStatusCode && mock.Calls("a") == 1 && mock.Calls("b") == 2, "The next request must stay on the account that answered.");
            Check(gateway.Status("stats").GetProperty("total_requests").GetInt32() == 2 && gateway.Status("stats").GetProperty("failed_requests").GetInt32() == 0, "A retried request is one local request, not a failure.");
        }

        // 6004 without a readable reset time cools for one hour.
        {
            var now = DateTimeOffset.UtcNow;
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy();
            mock.Script("a", RateLimit("model usage limit exceeded"));
            await using var gateway = new BuddyGateway(settings, handler: mock, clock: () => now); await gateway.StartAsync(); using var api = Api(settings);
            using (var response = await Send(api)) Check(response.IsSuccessStatusCode && mock.Calls("b") == 1, "6004 without a reset time must still move to the next account.");
            Check(gateway.Snapshot().Accounts[0].Cooldowns.Single().Until == now + TimeSpan.FromHours(1), "6004 without a reset time must cool the account for one hour.");
        }

        // Every account cooling: 429 naming the earliest recovery.
        {
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy();
            string late = ResetText(TimeSpan.FromMinutes(50), out _), early = ResetText(TimeSpan.FromMinutes(20), out var earliest);
            mock.Script("a", RateLimit($"将在 {late} 重置")); mock.Script("b", RateLimit($"将在 {early} 重置"));
            await using var gateway = new BuddyGateway(settings, handler: mock); await gateway.StartAsync(); using var api = Api(settings);
            using (var response = await Send(api))
            {
                string body = await response.Content.ReadAsStringAsync();
                Check((int)response.StatusCode == 429 && mock.Calls("a") == 1 && mock.Calls("b") == 1 && body.Contains("所有可用账号") && body.Contains(BuddyGateway.FormatLocal(earliest)),
                    "When every account cools, the gateway must answer 429 with the earliest recovery time: " + body);
            }
            using (var again = await Send(api)) Check((int)again.StatusCode == 429 && mock.Calls("a") + mock.Calls("b") == 2, "No account may be asked while every account cools.");
        }

        // 11140 (403): restrict and disable that account, pause the whole pool for 30 minutes, do not retry on another account.
        {
            var now = DateTimeOffset.UtcNow; var restricted = new ConcurrentBag<string>();
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy();
            mock.Script("a", Json(new { code = 11140, msg = "request illegal", requestid = "fixture" }, HttpStatusCode.Forbidden));
            await using var gateway = new BuddyGateway(settings, handler: mock, restrict: restricted.Add, clock: () => now); await gateway.StartAsync(); using var api = Api(settings);
            using (var response = await Send(api))
            {
                string body = await response.Content.ReadAsStringAsync();
                Check((int)response.StatusCode == 403 && mock.Calls("b") == 0 && body.Contains("11140") && body.Contains("申诉") && body.Contains("request illegal"),
                    "11140 must be returned with the upstream wording and without retrying on another account: " + body);
            }
            Check(restricted.SingleOrDefault() == settings.Accounts[0].Id, "11140 must ask the desktop to disable exactly the restricted account.");
            var snapshot = gateway.Snapshot();
            Check(snapshot.Accounts[0].State == BuddyAccountState.Restricted && snapshot.Accounts[1].State == BuddyAccountState.Available && snapshot.PausedUntil == now + TimeSpan.FromMinutes(30),
                "11140 must mark the account restricted and pause the pool for 30 minutes.");
            using (var paused = await Send(api))
                Check((int)paused.StatusCode == 503 && mock.Calls("b") == 0 && (await paused.Content.ReadAsStringAsync()).Contains("暂停") && paused.Headers.RetryAfter?.Delta is { } wait && wait <= TimeSpan.FromMinutes(30) && wait > TimeSpan.FromMinutes(29),
                    "While the pool is paused, no account may be asked.");
            now += TimeSpan.FromMinutes(31);
            using (var resumed = await Send(api)) Check(resumed.IsSuccessStatusCode && mock.Calls("a") == 1 && mock.Calls("b") == 1, "After the pause the pool must continue with the remaining account, never the restricted one.");
            Check(gateway.Status("status").GetProperty("invalid").GetInt32() == 1 && gateway.Status("status").GetProperty("idle").GetInt32() == 1, "The status must count the restricted account as unusable.");
        }

        // 11140 with rate-limit or content-review wording (not 403) is not an account ban.
        {
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy(); var restricted = new ConcurrentBag<string>();
            mock.Script("a", Json(new { code = 11140, msg = "Content failed safety review. Please revise it" }, HttpStatusCode.BadRequest));
            await using var gateway = new BuddyGateway(settings, handler: mock, restrict: restricted.Add); await gateway.StartAsync(); using var api = Api(settings);
            using var response = await Send(api);
            Check((int)response.StatusCode == 400 && restricted.IsEmpty && gateway.Snapshot().PausedUntil == null && gateway.Snapshot().Accounts[0].State == BuddyAccountState.Available && (await response.Content.ReadAsStringAsync()).Contains("safety review"),
                "11140 without a restriction wording must pass its text through without disabling the account.");
        }

        // 11128: neither switch nor disable; the error goes back as it is, with the upstream text.
        {
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy(); var restricted = new ConcurrentBag<string>();
            mock.Script("a", Json(new { code = 11128, msg = "Illegal API invocation from an unapproved channel" }, HttpStatusCode.BadRequest));
            await using var gateway = new BuddyGateway(settings, handler: mock, restrict: restricted.Add); await gateway.StartAsync(); using var api = Api(settings);
            using (var response = await Send(api))
            {
                string body = await response.Content.ReadAsStringAsync();
                Check((int)response.StatusCode == 400 && mock.Calls("a") == 1 && mock.Calls("b") == 0 && body.Contains("11128") && body.Contains("unapproved channel"), "11128 must be returned without switching accounts: " + body);
            }
            Check(restricted.IsEmpty && gateway.Snapshot().Accounts.All(a => a.State == BuddyAccountState.Available), "11128 must not disable or cool any account.");
            using (var next = await Send(api)) Check(next.IsSuccessStatusCode && mock.Calls("a") == 2 && mock.Calls("b") == 0, "After 11128 the same account keeps serving.");
        }

        // 14003: wait the upstream retry_after once with the same account, never switch.
        {
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy();
            mock.Script("a", Json(new { code = 14003, msg = "too many requests", retry_after = 0.2, displayMsg = new { zh = "当前模型请求繁忙，请切换模型" } }, HttpStatusCode.TooManyRequests));
            await using var gateway = new BuddyGateway(settings, handler: mock); await gateway.StartAsync(); using var api = Api(settings);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using (var response = await Send(api))
                Check(response.IsSuccessStatusCode && mock.Calls("a") == 2 && mock.Calls("b") == 0 && watch.Elapsed >= TimeSpan.FromMilliseconds(180), "14003 must wait retry_after and retry once on the same account.");
            mock.Script("a", Json(new { code = 14003, msg = "too many requests", retry_after = 0 }, HttpStatusCode.TooManyRequests), Json(new { code = 14003, msg = "too many requests", retry_after = 0 }, HttpStatusCode.TooManyRequests));
            using (var busy = await Send(api))
            {
                string body = await busy.Content.ReadAsStringAsync();
                Check((int)busy.StatusCode == 429 && mock.Calls("a") == 4 && mock.Calls("b") == 0 && body.Contains("14003") && body.Contains("too many requests"), "A second 14003 must be returned with its text instead of another wait or a switch: " + body);
            }
            Check(gateway.Snapshot().Accounts[0].State == BuddyAccountState.Available, "14003 must not cool the account.");
            mock.Script("a", Json(new { code = 14003, msg = "too many requests", retry_after = 600 }, HttpStatusCode.TooManyRequests));
            using (var tooLong = await Send(api)) Check((int)tooLong.StatusCode == 429 && mock.Calls("a") == 5 && tooLong.Headers.RetryAfter?.Delta >= TimeSpan.FromSeconds(599), "A retry_after beyond the wait cap must be returned at once with Retry-After.");
        }

        // Rotation: off stays on one account; on alternates per request.
        foreach (bool roundRobin in new[] { false, true })
        {
            var settings = Fixture(pool: true, enabledB: true, roundRobin: roundRobin); var mock = new PoolBuddy();
            await using var gateway = new BuddyGateway(settings, handler: mock); await gateway.StartAsync(); using var api = Api(settings);
            var order = new List<string>();
            for (int i = 0; i < 4; i++) { using var response = await Send(api); Check(response.IsSuccessStatusCode, "Pool requests must succeed."); order.Add(await Reply(response)); }
            string expected = roundRobin ? "ok-a,ok-b,ok-a,ok-b" : "ok-a,ok-a,ok-a,ok-a";
            Check(string.Join(',', order) == expected, $"Round robin {(roundRobin ? "on" : "off")} must serve {expected}, not {string.Join(',', order)}.");
        }

        // A refused authorization at startup sets that account aside; the rest of the pool starts.
        {
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy { RefuseCatalogFor = "a" };
            await using var gateway = new BuddyGateway(settings, handler: mock); await gateway.StartAsync(); using var api = Api(settings);
            using var response = await Send(api);
            Check(response.IsSuccessStatusCode && mock.Calls("a") == 0 && mock.Calls("b") == 1 && gateway.Snapshot().Accounts[0].State == BuddyAccountState.Invalid, "An account refused at startup must be skipped, not stop the pool.");
        }

        // Unknown codes still keep their raw upstream text out of the answer.
        {
            var settings = Fixture(pool: true, enabledB: true); var mock = new PoolBuddy();
            mock.Script("a", Json(new { code = 11135, msg = "private upstream detail" }, HttpStatusCode.TooManyRequests));
            await using var gateway = new BuddyGateway(settings, handler: mock); await gateway.StartAsync(); using var api = Api(settings);
            using var response = await Send(api);
            Check((int)response.StatusCode == 429 && mock.Calls("b") == 0 && !(await response.Content.ReadAsStringAsync()).Contains("private upstream detail"), "Only the known codes may pass upstream wording through, and only 6004 switches accounts.");
        }
        return checks;
    }

    private const string Model = "deepseek-v4.1-flash";
    private static bool Throws(Action action) { try { action(); return false; } catch (ArgumentException) { return true; } }

    // A Beijing wall clock this far ahead, written the way the upstream writes it.
    private static string ResetText(TimeSpan ahead, out DateTimeOffset at, bool english = false)
    {
        var target = DateTimeOffset.UtcNow + ahead; target = target.AddTicks(-(target.Ticks % TimeSpan.TicksPerSecond));
        at = target;
        return TimeZoneInfo.ConvertTime(target, Beijing).ToString(english ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + (english ? "" : " UTC+8");
    }

    private static Settings Fixture(bool pool, bool enabledB, bool roundRobin = false) => new()
    {
        Provider = Providers.WorkBuddy, Port = Port(), HourlyQuota = 50, BuddyPool = pool, BuddyRoundRobin = roundRobin,
        Accounts = [Account("a", true), Account("b", enabledB)]
    };

    private static Account Account(string name, bool enabled) => new()
    {
        Provider = Providers.WorkBuddy, Name = "号池 " + name, Enabled = enabled, AccessToken = "fixture-pool-access-" + name, RefreshToken = "fixture-pool-refresh-" + name,
        TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), BuddyDomain = "www.workbuddy.ai", BuddyUserId = "fixture-user-" + name,
        BuddyRefreshExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()
    };

    private static int Port() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
    private static HttpClient Api(Settings settings) { var api = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(settings.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(15) }; api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey); return api; }
    private static Task<HttpResponseMessage> Send(HttpClient api, string model = Model) =>
        api.PostAsync("chat/completions", new StringContent(new JsonObject { ["model"] = model, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "号池检查" }) }.ToJsonString(), Encoding.UTF8, "application/json"));
    private static async Task<string> Reply(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!["choices"]![0]!["message"]!["content"]!.ToString();

    private static Func<HttpResponseMessage> Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        () => new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static Func<HttpResponseMessage> RateLimit(string message) => Json(new { code = 6004, msg = message }, HttpStatusCode.TooManyRequests);
    private static Func<HttpResponseMessage> Envelope(int code, string message) => Json(new { code, msg = message });
    private static Func<HttpResponseMessage> Frame(int code, string message) =>
        () => new(HttpStatusCode.OK) { Content = new StringContent("data: " + JsonSerializer.Serialize(new { code, msg = message }) + "\n\n", Encoding.UTF8, "text/event-stream") };

    private sealed class PoolBuddy : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<Func<HttpResponseMessage>>> scripts = new();
        private readonly ConcurrentDictionary<string, int> calls = new();
        public string? RefuseCatalogFor;
        public int Calls(string account) => calls.TryGetValue(account, out int count) ? count : 0;
        public void Script(string account, params Func<HttpResponseMessage>[] responses) { var queue = scripts.GetOrAdd(account, _ => new()); foreach (var response in responses) queue.Enqueue(response); }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            string token = request.Headers.Authorization?.Parameter ?? "";
            string account = token.StartsWith("fixture-pool-access-", StringComparison.Ordinal) ? token["fixture-pool-access-".Length..] : throw new Exception("Pool requests must carry one account's access token.");
            string path = request.RequestUri!.AbsolutePath;
            if (path is "/console/enterprises/personal/models" or "/v3/config")
            {
                if (account == RefuseCatalogFor) return Task.FromResult(Json(new { code = 401 }, HttpStatusCode.Unauthorized)());
                return Task.FromResult(Json(new { code = 0, data = new { models = new object[] { new { id = Model, name = "DeepSeek", maxOutputTokens = 128000 }, new { id = "glm-5.3", name = "GLM", maxOutputTokens = 128000 } } } })());
            }
            if (path == "/v2/plugin/auth/token/refresh") return Task.FromResult(Json(new { code = 401 }, HttpStatusCode.Unauthorized)());
            if (path != "/v2/chat/completions") throw new Exception("Unexpected pool-check request " + path);
            calls.AddOrUpdate(account, 1, (_, count) => count + 1);
            if (scripts.TryGetValue(account, out var queue) && queue.TryDequeue(out var scripted)) return Task.FromResult(scripted());
            string output = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok-" + account + "\"},\"finish_reason\":null}]}\n\ndata: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(output, Encoding.UTF8, "text/event-stream") });
        }
    }
}
