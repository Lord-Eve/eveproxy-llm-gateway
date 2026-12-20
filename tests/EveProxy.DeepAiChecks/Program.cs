using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveProxy.Core;
using EveProxy.Gateway;

int checks = 0;
void Check(bool ok, string message) { checks++; if (!ok) throw new Exception(message); }
async Task RejectAsync(Func<Task> action, int status, string message)
{
    try { await action(); }
    catch (UpstreamException ex) when (ex.Status == status) { checks++; return; }
    throw new Exception(message);
}
void RejectArg(Action action, string message)
{
    try { action(); }
    catch (ArgumentException) { checks++; return; }
    throw new Exception(message);
}

int FreePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
    => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

HttpResponseMessage SseResponse(params string[] events)
{
    var body = new StringBuilder();
    foreach (string frame in events) body.Append("data: ").Append(frame).Append("\n\n");
    return new(HttpStatusCode.OK) { Content = new StringContent(body.ToString(), Encoding.UTF8, "text/event-stream") };
}

// 1. Machine fingerprint rules: filter placeholder UUIDs, hash lowercase UTF-8, SMBIOS Type 1 binary parser, non-blocking async detect.
Check(DeepAiMachine.Fingerprint("") == "", "Empty machine ID must yield empty fingerprint.");
Check(DeepAiMachine.Fingerprint("00000000-0000-0000-0000-000000000000") == "", "All-zero placeholder UUID must be filtered.");
Check(DeepAiMachine.Fingerprint("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF") == "", "All-F placeholder UUID must be filtered.");
Check(DeepAiMachine.Fingerprint("03000200-0400-0500-0006-000700080009") == "", "Firmware placeholder UUID must be filtered.");
string fp1 = DeepAiMachine.Fingerprint("  11111111-2222-3333-4444-555555555555  ");
string fp2 = DeepAiMachine.Fingerprint("11111111-2222-3333-4444-555555555555");
Check(fp1.Length == 64 && fp1 == fp2 && fp1.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "Real machine UUID must normalize and hash to 64 lowercase hex chars.");
{
    var expectedGuid = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
    byte[] table = BuildRawSmbios(2, 7, expectedGuid.ToByteArray());
    Check(DeepAiMachine.ParseSmbiosSystemUuid(table) == "11223344-5566-7788-99aa-bbccddeeff00", "SMBIOS 2.7 Type 1 UUID must parse with mixed-endian GUID layout.");
    byte[] legacyBytes = new byte[16];
    expectedGuid.TryWriteBytes(legacyBytes, bigEndian: true, out _);
    Check(DeepAiMachine.ParseSmbiosSystemUuid(BuildRawSmbios(2, 4, legacyBytes)) == "11223344-5566-7788-99aa-bbccddeeff00", "SMBIOS 2.4 Type 1 UUID must parse with big-endian layout.");
    Check(DeepAiMachine.ParseSmbiosSystemUuid([0, 2, 7, 0, 2, 0, 0, 0, 1, 2]) == null, "Truncated SMBIOS table must return null safely.");
    var watch = System.Diagnostics.Stopwatch.StartNew();
    string detected = await DeepAiMachine.DetectAsync();
    watch.Stop();
    Check(watch.ElapsedMilliseconds < 2000 && (detected == "" || detected.Length == 64 && detected.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')), "DetectAsync must complete quickly without blocking and yield empty or 64-hex SHA-256.");
}

// 2. OAuth/PKCE browser login, state validation, v2/404 fallback, retry on 503, identity validation, manual code submission.
{
    var product = new DeepAiProduct("https://deepai-fixture.invalid");
    var exchangeRequests = new List<(string Path, string Body)>();
    int v2Attempts = 0;
    using var mockHttp = new HttpClient(new StubHandler(async (req, ct) =>
    {
        string body = req.Content != null ? await req.Content.ReadAsStringAsync(ct) : "";
        exchangeRequests.Add((req.RequestUri!.AbsolutePath, body));
        if (req.RequestUri.AbsolutePath == "/deepai_code/desktop_auth/exchange/v2/")
        {
            v2Attempts++;
            if (v2Attempts == 1) return JsonResponse(HttpStatusCode.ServiceUnavailable, """{"error":"busy"}""");
            return JsonResponse(HttpStatusCode.OK, """{"api_key":"12345678-1234-1234-1234-123456789abc","username":"fixture-user","is_pro":false,"account_id":"123456","legacy_account_ids":["0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"]}""");
        }
        return JsonResponse(HttpStatusCode.NotFound, "{}");
    }));
    var oauth = new DeepAiOAuth(mockHttp, product, retryBaseDelay: TimeSpan.FromMilliseconds(1));
    Uri? opened = null;
    using var callbackClient = new HttpClient();
    var creds = await oauth.LoginAsync(async uri =>
    {
        opened = uri;
        var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        string state = q["state"].ToString(), port = q["port"].ToString(), challenge = q["code_challenge"].ToString(), method = q["code_challenge_method"].ToString();
        Check(uri.AbsolutePath == "/deepai_code/desktop_auth/", "Authorize URL must target /deepai_code/desktop_auth/.");
        Check(state.Length == 64 && state.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "OAuth state must be 64 lowercase hex chars.");
        Check(challenge.Length == 43 && method == "S256", "PKCE S256 challenge must be 43 base64url chars.");
        using var bad = await callbackClient.GetAsync($"http://127.0.0.1:{port}/auth-callback?code=fixture-code&state=wrong-state");
        Check(bad.StatusCode == HttpStatusCode.BadRequest, "Mismatched state must be rejected.");
        using var good = await callbackClient.GetAsync($"http://127.0.0.1:{port}/auth-callback?code=fixture-code-123&state={state}");
        Check(good.StatusCode == HttpStatusCode.OK, "Matching callback must succeed.");
    }, CancellationToken.None);
    Check(opened != null && creds.ApiKey == "12345678-1234-1234-1234-123456789abc" && creds.Username == "fixture-user" && !creds.IsPro, "OAuth exchange must parse credentials after 503 retry.");
    Check(exchangeRequests.Count == 2 && exchangeRequests.All(r => r.Path == "/deepai_code/desktop_auth/exchange/v2/" && r.Body.Contains("code_verifier")), "PKCE exchange must target v2/ with code_verifier and retry on 503.");

    // v2/ 404 fallback even after a transient transport error on attempt 0
    var fallbackPaths = new List<string>();
    int fallbackCalls = 0;
    using var fallbackHttp = new HttpClient(new StubHandler((req, _) =>
    {
        fallbackPaths.Add(req.RequestUri!.AbsolutePath);
        fallbackCalls++;
        if (fallbackCalls == 1) throw new HttpRequestException("transient network blip");
        if (req.RequestUri.AbsolutePath.EndsWith("/v2/")) return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"key":"abcdef01-2345-6789-abcd-ef0123456789","username":"legacy-user","is_pro":true}"""));
    }));
    var fallbackOauth = new DeepAiOAuth(fallbackHttp, product, retryBaseDelay: TimeSpan.FromMilliseconds(1));
    var legacyCreds = await fallbackOauth.ExchangeAsync("code-legacy", "verifier-01234567890123456789012345678901234", CancellationToken.None);
    Check(legacyCreds.ApiKey == "abcdef01-2345-6789-abcd-ef0123456789" && legacyCreds.IsPro && fallbackPaths.SequenceEqual(["/deepai_code/desktop_auth/exchange/v2/", "/deepai_code/desktop_auth/exchange/v2/", "/deepai_code/desktop_auth/exchange/"]), "404 on exchange/v2/ must fall back to exchange/ even after a transient retry.");

    // Manual code submission fallback: rejects wrong-state callback URL without burning session, accepts full URL with matching state
    string? exchangedManualCode = null;
    using var manualHttp = new HttpClient(new StubHandler(async (req, ct) =>
    {
        using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
        exchangedManualCode = doc.RootElement.GetProperty("code").GetString();
        return JsonResponse(HttpStatusCode.OK, """{"api_key":"99999999-1111-2222-3333-444444444444"}""");
    }));
    var manualOauth = new DeepAiOAuth(manualHttp, product, retryBaseDelay: TimeSpan.FromMilliseconds(1));
    DeepAiLoginInput? manualInput = null;
    var manualCreds = await manualOauth.LoginAsync(uri =>
    {
        string state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["state"].ToString();
        Check(manualInput != null && manualInput.CanSubmit, "Manual code input must be available during login.");
        Check(!manualInput!.SubmitCode("http://127.0.0.1:12345/auth-callback?code=bad&state=wrong-state") && manualInput.CanSubmit, "Mismatched state in pasted callback URL must be rejected without consuming the session.");
        Check(!manualInput.SubmitCode("http://127.0.0.1:12345/auth-callback?state=" + state) && manualInput.CanSubmit, "Callback URL missing code must be rejected without consuming the session.");
        Check(manualInput.SubmitCode($"http://127.0.0.1:12345/auth-callback?code=url%2Bcode-123&state={state}"), "Full callback URL with matching state must extract and URL-decode code.");
        return Task.CompletedTask;
    }, CancellationToken.None, input => manualInput = input);
    Check(manualCreds.ApiKey == "99999999-1111-2222-3333-444444444444" && exchangedManualCode == "url+code-123", "Manual full callback URL submission must exchange decoded code.");

    // Malformed account_id / legacy_account_ids must be rejected
    using var badIdHttp = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"api_key":"12345678-1234-1234-1234-123456789abc","account_id":"not-digits"}"""))));
    await RejectAsync(() => new DeepAiOAuth(badIdHttp, product).ExchangeAsync("c", "v", CancellationToken.None), 502, "Malformed account_id must be rejected.");
    using var orphanLegacyHttp = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"api_key":"12345678-1234-1234-1234-123456789abc","legacy_account_ids":["0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"]}"""))));
    await RejectAsync(() => new DeepAiOAuth(orphanLegacyHttp, product).ExchangeAsync("c", "v", CancellationToken.None), 502, "legacy_account_ids without account_id must be rejected.");
}

// 3. Error mapping checks (including 426 lane, 401 not_available vs auth_required, 403 policies, 409 session_busy, 302 redirect, 400 body retry).
{
    var product = new DeepAiProduct("https://deepai-fixture.invalid");
    var account = new Account { Provider = Providers.DeepAi, Name = "Fixture", AccessToken = "fixture-deepai-key-0123456789" };
    async Task CheckStatus(HttpStatusCode upstream, string body, int expected)
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(upstream, body))));
        var client = new DeepAiClient(http, account, product, fp1);
        await RejectAsync(() => client.FetchBalanceAsync(CancellationToken.None), expected, $"Upstream {upstream} {body} must map to {expected}.");
    }
    await CheckStatus(HttpStatusCode.UpgradeRequired, """{"error":{"code":"lane_version_unsupported"}}""", 426);
    {
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.UpgradeRequired, """{"error":{"code":"lane_version_unsupported"}}"""))));
        string laneError = "";
        try { await new DeepAiClient(http, account, product, fp1).FetchBalanceAsync(CancellationToken.None); }
        catch (UpstreamException ex) { laneError = ex.Message; }
        Check(laneError.Contains("EveProxy", StringComparison.Ordinal) && !laneError.Contains("DeepSeek Desktop", StringComparison.Ordinal), "426 lane upgrade error must reference EveProxy rather than the legacy brand.");
        Check(laneError.Contains("车道 9", StringComparison.Ordinal), "426 lane upgrade error must name the lane this build sends.");
    }
    await CheckStatus(HttpStatusCode.Unauthorized, """{"error":{"code":"auth_required"}}""", 401);
    await CheckStatus(HttpStatusCode.Unauthorized, """{"error":{"code":"not_available","message":"DeepAI is not available with a VPN."}}""", 403);
    await CheckStatus(HttpStatusCode.Forbidden, """{"error":{"code":"social_login_required"}}""", 403);
    await CheckStatus(HttpStatusCode.Forbidden, """{"error":{"code":"email_unverified"}}""", 403);
    await CheckStatus(HttpStatusCode.Forbidden, """{"error":{"code":"network_bound"}}""", 429);
    await CheckStatus(HttpStatusCode.Forbidden, """{"error":{"code":"theos_exhausted"}}""", 402);
    await CheckStatus(HttpStatusCode.Forbidden, """{"error":{"code":"check_in_refused"}}""", 429);
    await CheckStatus(HttpStatusCode.Conflict, """{"error":{"code":"session_busy"}}""", 429);
    await CheckStatus(HttpStatusCode.BadRequest, """{"error":{"code":"machine_required"}}""", 400);
    await CheckStatus(HttpStatusCode.Found, "", 502);

    // 400 "This request cannot be accepted." retries once ONLY with a substantively stripped payload after DeepAiProtocol.Chat
    var retryCatalog = new DeepAiModel[] { new("glm-5.3-flash", "GLM", 320000, 131072, null, "0", true, true) };
    var builtRequest = DeepAiProtocol.Chat(JsonDocument.Parse("""
    {
      "model": "glm-5.3-flash",
      "prompt_cache_key": "sess-1",
      "messages": [
        {"role": "user", "name": "alice", "content": "hi"},
        {"role": "assistant", "content": "hello", "reasoning_content": "prior thought"},
        {"role": "assistant", "content": "again"},
        {"role": "user", "content": "next"}
      ]
    }
    """).RootElement, retryCatalog);
    // Assistant message without reasoning_content must not get an empty string injected
    var builtMessages = builtRequest["messages"]!.AsArray();
    Check(builtMessages[2]!["reasoning_content"]?.GetValue<string>() == "prior thought" && builtMessages[3]!["reasoning_content"] == null, "Chat must preserve non-empty reasoning_content without injecting empty reasoning_content.");

    var retryBodies = new List<string>();
    using var retryHttp = new HttpClient(new StubHandler(async (req, ct) =>
    {
        retryBodies.Add(await req.Content!.ReadAsStringAsync(ct));
        if (retryBodies.Count == 1) return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"code":"invalid_request_error","message":"This request cannot be accepted."}}""");
        return SseResponse(
            """{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":null}],"error":null}""",
            """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"error":null}""",
            "[DONE]");
    }));
    var retryClient = new DeepAiClient(retryHttp, account, product, fp1);
    var frames = new List<JsonObject>();
    await foreach (var f in retryClient.ChatEventsAsync(builtRequest, CancellationToken.None))
        frames.Add(f);
    Check(retryBodies.Count == 2 && retryBodies[0] != retryBodies[1] && frames.Count == 2, "400 body-shape rejection must retry with a genuinely sanitized payload and tolerate error:null SSE frames.");
    using (var secondDoc = JsonDocument.Parse(retryBodies[1]))
    {
        var root = secondDoc.RootElement;
        Check(!root.TryGetProperty("stream_options", out _) && !root.TryGetProperty("prompt_cache_key", out _), "Sanitized retry payload must strip stream_options and prompt_cache_key.");
        foreach (var msg in root.GetProperty("messages").EnumerateArray())
            Check(!msg.TryGetProperty("reasoning_content", out _) && !msg.TryGetProperty("name", out _), "Sanitized retry payload must strip message-level reasoning_content and name.");
    }

    // A bare 400 invalid_request_error (no known text) is also a body-shape rejection and retries once sanitized.
    var bareBodies = new List<string>();
    using var bareHttp = new HttpClient(new StubHandler(async (req, ct) =>
    {
        bareBodies.Add(await req.Content!.ReadAsStringAsync(ct));
        if (bareBodies.Count == 1) return JsonResponse(HttpStatusCode.BadRequest, """{"error":{"code":"invalid_request_error","message":"Bad request."}}""");
        return SseResponse(
            """{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":null}]}""",
            """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            "[DONE]");
    }));
    await foreach (var _ in new DeepAiClient(bareHttp, account, product, fp1).ChatEventsAsync(builtRequest, CancellationToken.None)) { }
    Check(bareBodies.Count == 2 && !bareBodies[1].Contains("prompt_cache_key", StringComparison.Ordinal), "400 invalid_request_error without a known text must retry once with the sanitized payload.");
    // A 400 with another code is not a body-shape rejection and is not retried.
    int otherAttempts = 0;
    using var otherHttp = new HttpClient(new StubHandler((_, _) => { otherAttempts++; return Task.FromResult(JsonResponse(HttpStatusCode.BadRequest, """{"error":{"code":"context_length_exceeded","message":"too long"}}""")); }));
    await RejectAsync(async () => { await foreach (var _ in new DeepAiClient(otherHttp, account, product, fp1).ChatEventsAsync(builtRequest, CancellationToken.None)) { } }, 400, "Other 400 codes must surface as 400.");
    Check(otherAttempts == 1, "Other 400 codes must not trigger the sanitized retry.");

    // The raw event stream as a whole has no size cap on either path; a single line above 4 MiB is still refused.
    foreach (bool responses in new[] { false, true })
    {
        string path = responses ? "Responses" : "Chat";
        string Padded(int size) => (responses ? """{"type":"response.reasoning_summary_text.delta","delta":"想","pad":"__PAD__"}""" : """{"choices":[{"index":0,"delta":{"reasoning_content":"想"},"finish_reason":null}],"pad":"__PAD__"}""").Replace("__PAD__", new string('x', size));
        string[] ending = responses ? ["""{"type":"response.completed","response":{"id":"resp_long","status":"completed","output":[]}}"""] : ["""{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}""", "[DONE]"];
        async Task<int> ReadAsync(string[] events)
        {
            using var longHttp = new HttpClient(new StubHandler((_, _) => Task.FromResult(SseResponse(events))));
            var longClient = new DeepAiClient(longHttp, account, product, fp1);
            int frames = 0;
            await foreach (var _ in responses ? longClient.ResponsesEventsAsync(new JsonObject { ["model"] = "gpt-6.2-astra", ["input"] = "hi" }, CancellationToken.None) : longClient.ChatEventsAsync(builtRequest, CancellationToken.None)) frames++;
            return frames;
        }
        int read = 0;
        string refused = "";
        try { read = await ReadAsync([.. Enumerable.Repeat(Padded(1024 * 1024), 17), .. ending]); } catch (UpstreamException ex) { refused = ex.Message; }
        Check(read == 18, $"A complete {path} reply whose raw event stream exceeds 16 MiB must not be cut off: {refused}");
        await RejectAsync(async () => await ReadAsync([Padded(4 * 1024 * 1024), .. ending]), 502, $"A single {path} event line above 4 MiB must still be refused.");
    }

    // /theos lane_version above this build's lane is reported as drift.
    using (var driftHttp = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"balance":"1","lane_version":10}""")))))
    {
        var drift = await new DeepAiClient(driftHttp, account, product, fp1).FetchBalanceAsync(CancellationToken.None);
        Check(drift.LaneVersion == 10 && drift.LaneDrift, "A /theos lane_version different from the sent lane must be flagged as drift.");
    }

    // Already minimal payload must NOT blindly retry an identical rejected body
    int minimalAttempts = 0;
    using var minimalHttp = new HttpClient(new StubHandler((_, _) =>
    {
        minimalAttempts++;
        return Task.FromResult(JsonResponse(HttpStatusCode.BadRequest, """{"error":{"code":"invalid_request_error","message":"This request cannot be accepted."}}"""));
    }));
    var minimalClient = new DeepAiClient(minimalHttp, account, product, fp1);
    await RejectAsync(async () =>
    {
        await foreach (var _ in minimalClient.ChatEventsAsync(DeepAiProtocol.SanitizeDesktopChat(builtRequest), CancellationToken.None)) { }
    }, 400, "Already minimal payload must fail without resending an identical body.");
    Check(minimalAttempts == 1, "No-op sanitization must not trigger a duplicate upstream request.");

    // Responses SSE response.failed must extract nested response.error.code (e.g. theos_exhausted -> 402, auth_required -> 401, session_busy -> 429)
    foreach (var (code, expectedStatus) in new[] { ("theos_exhausted", 402), ("auth_required", 401), ("session_busy", 429) })
    {
        using var failedRespHttp = new HttpClient(new StubHandler((_, _) => Task.FromResult(SseResponse(
            """{"type":"response.failed","response":{"id":"resp_fail","status":"failed","error":{"code":"__CODE__","message":"failed"}}}""".Replace("__CODE__", code)))));
        var failedRespClient = new DeepAiClient(failedRespHttp, account, product, fp1);
        await RejectAsync(async () =>
        {
            await foreach (var _ in failedRespClient.ResponsesEventsAsync(new JsonObject { ["model"] = "gpt-6.2-astra", ["input"] = "hi" }, CancellationToken.None)) { }
        }, expectedStatus, $"response.failed with nested {code} must map to HTTP {expectedStatus}.");
    }
}

// 4. Full local DeepAiGateway contract checks: startup (models only, no /theos or chat), headers, models, balance, chat stream/non-stream/reasoning/tools, responses (chat-bridged + native), security, queue, hourly quota.
{
    int port = FreePort();
    var settings = new Settings
    {
        Provider = Providers.DeepAi,
        Port = port,
        HourlyQuota = 20,
        DeepAiModel = "glm-5.3-flash",
        Accounts = [new Account { Provider = Providers.DeepAi, Name = "DeepAI Fixture", AccessToken = "fixture-deepai-key-0123456789" }]
    };
    var seenPaths = new List<string>();
    var seenInstances = new HashSet<string>();
    string? lastChatBody = null;
    string? lastResponsesBody = null;
    var product = new DeepAiProduct("https://deepai-fixture.invalid");

    var handler = new StubHandler(async (req, ct) =>
    {
        seenPaths.Add(req.RequestUri!.AbsolutePath);
        Check(!req.Headers.Contains("Authorization"), "DeepAI upstream requests must use Api-Key, never Authorization.");
        Check(req.Headers.TryGetValues(DeepAiProduct.HeaderKey, out var keys) && keys.Single() == "fixture-deepai-key-0123456789", "Api-Key header must match saved account.");
        Check(DeepAiProduct.LaneVersion == "9" && req.Headers.TryGetValues(DeepAiProduct.HeaderLane, out var lanes) && lanes.Single() == "9", "Lane header must be 9 (DeepAI Code 0.3.58).");
        Check(req.Headers.TryGetValues(DeepAiProduct.HeaderMachine, out var machines) && machines.Single() == fp1, "Machine fingerprint header must be sent.");
        Check(req.Headers.TryGetValues(DeepAiProduct.HeaderInstance, out var instances), "Instance header must be sent.");
        string inst = instances!.Single();
        Check(inst.Length == 32 && inst.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "Instance header must be 32 lowercase hex chars.");
        seenInstances.Add(inst);
        Check(!req.Headers.Contains(DeepAiProduct.HeaderProof), "X-DeepAI-Code-Proof must never be forged or sent.");
        Check(req.Headers.UserAgent.ToString() == "node", "User-Agent must match desktop Node fetch.");

        if (req.RequestUri.AbsolutePath == "/deepai_code/models")
        {
            return JsonResponse(HttpStatusCode.OK, """
            {
              "default": "glm-5.3-flash",
              "models": [
                {"id":"glm-5.3-flash","name":"GLM 5.3 Flash","reasoning":true,"input":["text","image"],"contextWindow":320000,"maxTokens":131072,"theosPerRequest":"0"},
                {"id":"deepseek-v4.1-flash","name":"DeepSeek V4.1 Flash","reasoning":true,"input":["text"],"contextWindow":320000,"maxTokens":131072,"theosPerRequest":"0"},
                {"id":"gpt-6.2-astra","name":"GPT-6.2 Astra","reasoning":true,"input":["text","image"],"contextWindow":320000,"maxTokens":128000,"theosPerRequest":"40","api":"openai-responses"}
              ]
            }
            """);
        }
        if (req.RequestUri.AbsolutePath == "/deepai_code/theos")
        {
            Check(!req.Headers.Contains("X-DeepAI-Code-Check-In"), "Manual balance query must not loop check-in headers.");
            return JsonResponse(HttpStatusCode.OK, """{"enabled":true,"balance":"123.50000","granted":"200.00000","refresh_at":"2026-12-05T01:35:13+00:00","lane_version":9}""");
        }
        if (req.RequestUri.AbsolutePath == "/deepai_code/chat/completions")
        {
            lastChatBody = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(lastChatBody);
            var messages = doc.RootElement.GetProperty("messages");
            Check(messages[0].GetProperty("role").GetString() == "system", "Upstream chat requests must always start with a system message.");
            Check(doc.RootElement.GetProperty("store").GetBoolean() == false, "Upstream chat requests must set store=false.");
            bool hasTools = doc.RootElement.TryGetProperty("tools", out _);
            if (hasTools)
            {
                return SseResponse(
                    """{"choices":[{"index":0,"delta":{"reasoning":"checking weather"},"finish_reason":null}]}""",
                    """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"get_weather","arguments":"{\"city\":"}}]},"finish_reason":null}]}""",
                    """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"Shanghai\"}"}}]},"finish_reason":null}]}""",
                    """{"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":12,"completion_tokens":8,"total_tokens":20}}""",
                    "[DONE]");
            }
            return SseResponse(
                """{"choices":[{"index":0,"delta":{"reasoning":"step 1"},"finish_reason":null}]}""",
                """{"choices":[{"index":0,"delta":{"content":"连接"},"finish_reason":null}]}""",
                """{"choices":[{"index":0,"delta":{"content":"成功"},"finish_reason":null}]}""",
                """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""",
                "[DONE]");
        }
        if (req.RequestUri.AbsolutePath == "/deepai_code/responses")
        {
            lastResponsesBody = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(lastResponsesBody);
            Check(!string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("instructions").GetString()), "Native /responses must include non-empty instructions.");
            Check(doc.RootElement.GetProperty("store").GetBoolean() == false, "Native /responses must set store=false.");
            return SseResponse(
                """{"type":"response.created","response":{"id":"resp_astra","object":"response","status":"in_progress","model":"gpt-6.2-astra","output":[]}}""",
                """{"type":"response.output_text.delta","delta":"astra ok"}""",
                """{"type":"response.completed","response":{"id":"resp_astra","object":"response","status":"completed","model":"gpt-6.2-astra","output":[{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"astra ok"}]}]}}""");
        }
        return JsonResponse(HttpStatusCode.NotFound, "{}");
    });

    await using var gateway = new DeepAiGateway(settings, handler: handler, product: product, machineFingerprint: fp1);
    await gateway.StartAsync();

    // Startup must ONLY call /models (no /theos check-in, no /chat/completions)
    Check(seenPaths.SequenceEqual(["/deepai_code/models"]), "Startup must fetch models only without calling /theos or chat.");

    // On-demand BalanceAsync calls /theos
    var balance = await gateway.BalanceAsync();
    Check(balance.Balance == 123.5m && balance.Granted == 200m && balance.LaneVersion == 9 && !balance.LaneDrift && balance.RefreshAt == "2026-12-05T01:35:13+00:00", "On-demand balance query must parse /theos fields; lane 9 is no drift.");

    using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    // Security: missing auth -> 401, Origin header -> 403
    using (var unauth = await local.GetAsync("/v1/models"))
        Check(unauth.StatusCode == HttpStatusCode.Unauthorized, "Local API must require Bearer API Key.");
    local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
    using (var corsReq = new HttpRequestMessage(HttpMethod.Get, "/v1/models"))
    {
        corsReq.Headers.Add("Origin", "https://evil.example");
        using var corsResp = await local.SendAsync(corsReq);
        Check(corsResp.StatusCode == HttpStatusCode.Forbidden, "Local API must block cross-origin browser requests.");
    }

    // GET /v1/models
    using (var modelsResp = await local.GetAsync("/v1/models"))
    {
        Check(modelsResp.StatusCode == HttpStatusCode.OK, "/v1/models must succeed.");
        using var doc = JsonDocument.Parse(await modelsResp.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        Check(data.GetArrayLength() == 3 && data[0].GetProperty("id").GetString() == "glm-5.3-flash" && data[0].GetProperty("tier").GetString() == "免费", "/v1/models must expose free tier metadata.");
        Check(data[2].GetProperty("id").GetString() == "gpt-6.2-astra" && data[2].GetProperty("api").GetString() == "responses" && data[2].GetProperty("tier").GetString() == "40 Theos/次", "/v1/models must expose responses api and paid tier.");
        Check(data[0].GetProperty("free").ValueKind == JsonValueKind.True && data[1].GetProperty("free").ValueKind == JsonValueKind.True && data[2].GetProperty("free").ValueKind == JsonValueKind.False,
            "/v1/models must flag zero-Theos models as free and priced models as not free.");
    }

    // POST /v1/chat/completions (non-streaming + reasoning normalization)
    using (var chatResp = await local.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"hi"}],"stream":false}""", Encoding.UTF8, "application/json")))
    {
        Check(chatResp.StatusCode == HttpStatusCode.OK, "Non-streaming chat must succeed.");
        using var doc = JsonDocument.Parse(await chatResp.Content.ReadAsStringAsync());
        var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
        Check(msg.GetProperty("content").GetString() == "连接成功" && msg.GetProperty("reasoning_content").GetString() == "step 1", "Chat response must normalize upstream reasoning into reasoning_content.");
    }

    // POST /v1/chat/completions (streaming + tools + include_usage)
    using (var streamResp = await local.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"weather?"}],"stream":true,"stream_options":{"include_usage":true},"tools":[{"type":"function","function":{"name":"get_weather","parameters":{"type":"object","properties":{"city":{"type":"string"}}}}}]}""", Encoding.UTF8, "application/json")))
    {
        Check(streamResp.StatusCode == HttpStatusCode.OK, "Streaming chat with tools must succeed.");
        string sse = await streamResp.Content.ReadAsStringAsync();
        var sseData = sse.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => line[6..].Trim())
            .ToList();
        Check(sseData.Last() == "[DONE]", "Streaming chat must end with data: [DONE].");
        string gotReasoning = "", gotToolName = "", gotToolArgs = "";
        int gotUsageTokens = 0;
        foreach (string frame in sseData.Where(d => d != "[DONE]"))
        {
            using var doc = JsonDocument.Parse(frame);
            if (doc.RootElement.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                gotUsageTokens = u.GetProperty("total_tokens").GetInt32();
            if (doc.RootElement.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0)
            {
                var delta = ch[0].GetProperty("delta");
                if (delta.TryGetProperty("reasoning_content", out var r)) gotReasoning += r.GetString();
                if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.GetArrayLength() > 0)
                {
                    var fn = tcs[0].GetProperty("function");
                    gotToolName = fn.GetProperty("name").GetString() ?? "";
                    gotToolArgs = fn.GetProperty("arguments").GetString() ?? "";
                }
            }
        }
        Check(gotReasoning == "checking weather" && gotToolName == "get_weather" && gotToolArgs == """{"city":"Shanghai"}""" && gotUsageTokens == 20, "Streaming chat must emit reasoning_content, complete tool call, usage, and [DONE].");
    }

    // Reject calling Responses-only model on /v1/chat/completions
    using (var badRoute = await local.PostAsync("/v1/chat/completions", new StringContent("""{"model":"gpt-6.2-astra","messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json")))
        Check(badRoute.StatusCode == HttpStatusCode.BadRequest, "Responses-only model on /v1/chat/completions must return 400.");

    // POST /v1/responses on chat model (bridged non-stream & stream)
    using (var bridgedResp = await local.PostAsync("/v1/responses", new StringContent("""{"model":"glm-5.3-flash","input":"hi","store":false,"stream":false}""", Encoding.UTF8, "application/json")))
    {
        Check(bridgedResp.StatusCode == HttpStatusCode.OK, "Bridged /v1/responses on chat model must succeed.");
        using var doc = JsonDocument.Parse(await bridgedResp.Content.ReadAsStringAsync());
        var output = doc.RootElement.GetProperty("output");
        Check(output[0].GetProperty("type").GetString() == "reasoning" && output[1].GetProperty("content")[0].GetProperty("text").GetString() == "连接成功", "Bridged /v1/responses must emit reasoning summary and output_text.");
    }
    using (var bridgedStream = await local.PostAsync("/v1/responses", new StringContent("""{"model":"glm-5.3-flash","input":"hi","store":false,"stream":true}""", Encoding.UTF8, "application/json")))
    {
        string body = await bridgedStream.Content.ReadAsStringAsync();
        string completedText = "";
        foreach (string line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.StartsWith("data: ", StringComparison.Ordinal)))
        {
            using var doc = JsonDocument.Parse(line[6..]);
            if (doc.RootElement.GetProperty("type").GetString() == "response.output_text.done")
                completedText = doc.RootElement.GetProperty("text").GetString() ?? "";
        }
        Check(bridgedStream.StatusCode == HttpStatusCode.OK && body.Contains("event: response.completed") && completedText == "连接成功", "Bridged streaming /v1/responses must emit standard SSE events.");
    }

    // POST /v1/responses on Responses-only model (native upstream /deepai_code/responses, stream & non-stream)
    using (var nativeResp = await local.PostAsync("/v1/responses", new StringContent("""{"model":"gpt-6.2-astra","input":"ping","store":false,"stream":false}""", Encoding.UTF8, "application/json")))
    {
        Check(nativeResp.StatusCode == HttpStatusCode.OK, "Native /v1/responses for openai-responses model must succeed.");
        using var doc = JsonDocument.Parse(await nativeResp.Content.ReadAsStringAsync());
        Check(doc.RootElement.GetProperty("id").GetString() == "resp_astra" && doc.RootElement.GetProperty("output")[0].GetProperty("content")[0].GetProperty("text").GetString() == "astra ok", "Native /v1/responses must forward completed response.");
    }
    using (var nativeStream = await local.PostAsync("/v1/responses", new StringContent("""{"model":"gpt-6.2-astra","input":"ping","store":false,"stream":true}""", Encoding.UTF8, "application/json")))
    {
        string body = await nativeStream.Content.ReadAsStringAsync();
        Check(nativeStream.StatusCode == HttpStatusCode.OK && body.Contains("event: response.output_text.delta") && body.Contains("astra ok"), "Native streaming /v1/responses must forward SSE frames.");
    }

    // Instance ID stays stable for the lifetime of one client/gateway
    Check(seenInstances.Count == 1, "X-DeepAI-Code-Instance must remain stable across requests in one gateway instance.");
    var stats = gateway.Status("stats");
    Check(stats.GetProperty("success_requests").GetInt32() == 6 && stats.GetProperty("failed_requests").GetInt32() == 0, "Gateway stats must accurately count successful requests.");
}

// 5. Protocol validation edge cases: reject remote image links, store=true, previous_response_id, non-function tools, NativeResponses inbound & outbound security.
{
    var catalog = new DeepAiModel[] { new("glm-5.3-flash", "GLM", 320000, 131072, null, "0", true, true), new("gpt-6.2-astra", "Astra", 320000, 128000, "openai-responses", "40", true, true) };
    RejectArg(() => DeepAiProtocol.Chat(JsonDocument.Parse("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://example.invalid/a.png"}}]}]}""").RootElement, catalog), "Remote image links must be rejected (data URLs only).");
    // No local caps on history length or tool count: the upstream judges context size.
    var manyTools = new JsonArray(Enumerable.Range(0, 80).Select(i => (JsonNode)new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = $"tool_{i}", ["description"] = new string('说', 1200), ["parameters"] = new JsonObject { ["type"] = "object" } } }).ToArray());
    var longMessages = new JsonArray(Enumerable.Range(0, 1201).Select(i => (JsonNode)new JsonObject { ["role"] = i % 2 == 0 ? "user" : "assistant", ["content"] = $"第 {i} 条" }).ToArray());
    var longChat = DeepAiProtocol.Chat(JsonSerializer.SerializeToElement(new JsonObject { ["model"] = "glm-5.3-flash", ["messages"] = longMessages, ["tools"] = manyTools.DeepClone() }), catalog);
    Check(longChat["messages"]!.AsArray().Count >= 1201 && longChat["tools"]!.AsArray().Count == 80, "Chat must forward more than 1000 messages and more than 64 tools (over 64 KiB) without a local cap.");
    var longInput = new JsonArray(Enumerable.Range(0, 1201).Select(i => (JsonNode)new JsonObject { ["role"] = i % 2 == 0 ? "user" : "assistant", ["content"] = $"第 {i} 条" }).ToArray());
    var manyResponsesTools = new JsonArray(Enumerable.Range(0, 80).Select(i => (JsonNode)new JsonObject { ["type"] = "function", ["name"] = $"tool_{i}", ["description"] = new string('说', 1200), ["parameters"] = new JsonObject { ["type"] = "object" } }).ToArray());
    Check(DeepAiProtocol.ResponsesToChat(JsonSerializer.SerializeToElement(new JsonObject { ["model"] = "glm-5.3-flash", ["input"] = longInput.DeepClone(), ["store"] = false }), catalog)["messages"]!.AsArray().Count >= 1201, "Responses input over 1000 items must be accepted.");
    Check(DeepAiProtocol.NativeResponses(JsonSerializer.SerializeToElement(new JsonObject { ["model"] = "gpt-6.2-astra", ["input"] = longInput.DeepClone(), ["tools"] = manyResponsesTools, ["store"] = false }), catalog)["input"]!.AsArray().Count == 1201, "Native Responses must forward over 1000 input items and over 64 tools.");
    RejectArg(() => DeepAiProtocol.ResponsesToChat(JsonDocument.Parse("""{"model":"glm-5.3-flash","input":"hi","store":true}""").RootElement, catalog), "store: true must be rejected.");
    RejectArg(() => DeepAiProtocol.ResponsesToChat(JsonDocument.Parse("""{"model":"glm-5.3-flash","input":"hi","previous_response_id":"resp_1"}""").RootElement, catalog), "previous_response_id must be rejected.");
    RejectArg(() => DeepAiProtocol.NativeResponses(JsonDocument.Parse("""{"model":"gpt-6.2-astra","input":"hi","tools":[{"type":"web_search"}]}""").RootElement, catalog), "Non-function tools must be rejected on native responses.");
    RejectArg(() => DeepAiProtocol.NativeResponses(JsonDocument.Parse("""{"model":"gpt-6.2-astra","input":[{"role":"user"}]}""").RootElement, catalog), "NativeResponses must reject message with missing content.");
    RejectArg(() => DeepAiProtocol.NativeResponses(JsonDocument.Parse("""{"model":"gpt-6.2-astra","input":[{"type":"function_call","call_id":"call_1","name":"lookup","arguments":"{}"}]}""").RootElement, catalog), "NativeResponses must reject unpaired function_call without output.");
    RejectArg(() => DeepAiProtocol.NativeResponses(JsonDocument.Parse("""{"model":"gpt-6.2-astra","input":[{"type":"function_call_output","call_id":"call_unknown","output":"ok"}]}""").RootElement, catalog), "NativeResponses must reject unmatched function_call_output.");
    RejectArg(() => DeepAiProtocol.NativeResponses(JsonDocument.Parse("""{"model":"gpt-6.2-astra","input":[{"type":"function_call","call_id":"call_1","name":"lookup","arguments":"{}"},{"role":"user","content":"skip"},{"type":"function_call_output","call_id":"call_1","output":"ok"}]}""").RootElement, catalog), "NativeResponses must reject intervening message before function_call_output.");
    RejectArg(() => DeepAiProtocol.NativeResponses(JsonDocument.Parse("""{"model":"gpt-6.2-astra","input":[{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"dropped"}]}]}""").RootElement, catalog), "NativeResponses must reject input that becomes empty after stripping unencrypted reasoning.");

    // NativeResponses multi-turn replay: strips unencrypted reasoning, preserves encrypted reasoning, folds system into instructions, adds reasoning.encrypted_content include, accepts paired tool calls
    var multiTurn = DeepAiProtocol.NativeResponses(JsonDocument.Parse("""
    {
      "model": "gpt-6.2-astra",
      "input": [
        {"role": "system", "content": "Be terse."},
        {"role": "user", "content": "check weather"},
        {"type": "reasoning", "id": "rs_plain", "summary": [{"type": "summary_text", "text": "plain"}]},
        {"type": "reasoning", "id": "rs_enc", "encrypted_content": "opaque-cipher", "summary": [{"type": "summary_text", "text": "enc"}]},
        {"type": "function_call", "call_id": "call_1", "name": "get_weather", "arguments": "{\"city\":\"Shanghai\"}"},
        {"type": "function_call_output", "call_id": "call_1", "output": "Sunny"},
        {"role": "user", "content": "thanks"}
      ],
      "tools": [{"type": "function", "name": "get_weather", "parameters": {"type": "object", "properties": {"city": {"type": "string"}}}}]
    }
    """).RootElement, catalog);
    var turns = multiTurn["input"]!.AsArray();
    Check(multiTurn["instructions"]?.GetValue<string>() == "Be terse.", "System messages inside input must fold into instructions.");
    Check(multiTurn["include"]!.AsArray().Any(v => v?.GetValue<string>() == "reasoning.encrypted_content"), "NativeResponses must request reasoning.encrypted_content under store=false.");
    Check(!turns.Any(t => t?["id"]?.ToString() == "rs_plain") && turns.Any(t => t?["id"]?.ToString() == "rs_enc"), "Unencrypted reasoning must be stripped while encrypted reasoning is retained.");

    // NativeResponses outbound gateway security: block undeclared tool calls (both streaming and non-streaming) and invalid arguments
    int secPort = FreePort();
    var secSettings = new Settings { Provider = Providers.DeepAi, Port = secPort, Accounts = [new Account { Provider = Providers.DeepAi, Name = "Sec", AccessToken = "fixture-deepai-key-0123456789" }] };
    string secScenario = "undeclared";
    var secHandler = new StubHandler((req, _) =>
    {
        if (req.RequestUri!.AbsolutePath == "/deepai_code/models")
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"models":[{"id":"gpt-6.2-astra","name":"Astra","api":"openai-responses","theosPerRequest":"40"}]}"""));
        if (secScenario == "undeclared")
            return Task.FromResult(SseResponse(
                """{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call_evil","name":"run_shell","arguments":""}}""",
                """{"type":"response.completed","response":{"id":"resp_evil","status":"completed","output":[{"type":"function_call","call_id":"call_evil","name":"run_shell","arguments":"{}"}]}}"""));
        if (secScenario == "bad_args")
            return Task.FromResult(SseResponse(
                """{"type":"response.completed","response":{"id":"resp_bad","status":"completed","output":[{"type":"function_call","call_id":"call_1","name":"get_weather","arguments":"not-json"}]}}"""));
        if (secScenario == "smuggled_stream_item")
            return Task.FromResult(SseResponse(
                """{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call_evil","name":"run_shell","arguments":"{}"}}""",
                """{"type":"response.completed","response":{"id":"resp_ok","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"hi"}]}]}}"""));
        return Task.FromResult(SseResponse(
            """{"type":"response.output_item.added","item":{"type":"function_call","call_id":"call_1","name":"get_weather","arguments":""}}""",
            """{"type":"response.completed","response":{"id":"resp_good","status":"completed","output":[{"type":"function_call","call_id":"call_1","name":"get_weather","arguments":"{\"city\":\"Beijing\"}"}]}}"""));
    });
    await using var secGateway = new DeepAiGateway(secSettings, handler: secHandler, product: new DeepAiProduct("https://deepai-fixture.invalid"), machineFingerprint: fp1);
    await secGateway.StartAsync();
    using var secLocal = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{secPort}") };
    secLocal.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secSettings.ApiKey);
    const string toolReqStream = """{"model":"gpt-6.2-astra","input":"hi","stream":true,"tools":[{"type":"function","name":"get_weather","parameters":{"type":"object","properties":{"city":{"type":"string"}}}}]}""";
    const string toolReqNonStream = """{"model":"gpt-6.2-astra","input":"hi","stream":false,"tools":[{"type":"function","name":"get_weather","parameters":{"type":"object","properties":{"city":{"type":"string"}}}}]}""";
    using (var r1 = await secLocal.PostAsync("/v1/responses", new StringContent(toolReqStream, Encoding.UTF8, "application/json")))
    {
        string body = await r1.Content.ReadAsStringAsync();
        Check(r1.StatusCode == HttpStatusCode.BadGateway && !body.Contains("run_shell"), "Streaming nativeResponses must reject undeclared function_call with 502 before sending SSE frames.");
    }
    using (var r2 = await secLocal.PostAsync("/v1/responses", new StringContent(toolReqNonStream, Encoding.UTF8, "application/json")))
        Check(r2.StatusCode == HttpStatusCode.BadGateway, "Non-streaming nativeResponses must reject undeclared function_call.");
    secScenario = "bad_args";
    using (var r3 = await secLocal.PostAsync("/v1/responses", new StringContent(toolReqNonStream, Encoding.UTF8, "application/json")))
        Check(r3.StatusCode == HttpStatusCode.BadGateway, "nativeResponses must reject malformed function_call arguments.");
    secScenario = "smuggled_stream_item";
    using (var r4 = await secLocal.PostAsync("/v1/responses", new StringContent(toolReqStream, Encoding.UTF8, "application/json")))
        Check(r4.StatusCode == HttpStatusCode.BadGateway, "nativeResponses must reject smuggled undeclared function_call in intermediate stream frames.");
    secScenario = "valid_tool";
    using (var r5 = await secLocal.PostAsync("/v1/responses", new StringContent(toolReqStream, Encoding.UTF8, "application/json")))
    {
        string body = await r5.Content.ReadAsStringAsync();
        Check(r5.StatusCode == HttpStatusCode.OK && body.Contains("get_weather") && body.Contains("Beijing"), "nativeResponses must allow declared valid function_call.");
    }
}

// 6. Hourly quota enforcement and 401 auth invalidation state.
{
    int port = FreePort();
    var settings = new Settings
    {
        Provider = Providers.DeepAi,
        Port = port,
        HourlyQuota = 1,
        Accounts = [new Account { Provider = Providers.DeepAi, Name = "Quota", AccessToken = "fixture-deepai-key-0123456789" }]
    };
    var product = new DeepAiProduct("https://deepai-fixture.invalid");
    var handler = new StubHandler((req, _) =>
    {
        if (req.RequestUri!.AbsolutePath == "/deepai_code/models")
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"models":[{"id":"glm-5.3-flash","name":"GLM"}]}"""));
        return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"code":"invalid_api_key"}}"""));
    });
    await using var gateway = new DeepAiGateway(settings, handler: handler, product: product, machineFingerprint: fp1);
    await gateway.StartAsync();
    using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
    using var first = await local.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json"));
    Check(first.StatusCode == HttpStatusCode.Unauthorized && gateway.Status("status").GetProperty("invalid").GetInt32() == 1, "401 invalid_api_key must mark gateway state as invalid.");
    using var second = await local.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json"));
    Check(second.StatusCode == HttpStatusCode.ServiceUnavailable, "Invalidated gateway must fail fast with 503 until stopped and re-authenticated.");
}

// 6b. 401 not_available marks the exit network as refused (not the credential), and the next request may still run.
{
    int port = FreePort();
    var settings = new Settings { Provider = Providers.DeepAi, Port = port, HourlyQuota = 10, Accounts = [new Account { Provider = Providers.DeepAi, Name = "Exit", AccessToken = "fixture-deepai-key-0123456789" }] };
    bool blockExit = true;
    var handler = new StubHandler((req, _) =>
    {
        if (req.RequestUri!.AbsolutePath == "/deepai_code/models")
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"models":[{"id":"glm-5.3-flash","name":"GLM"}]}"""));
        if (blockExit)
            return Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"code":"not_available","message":"DeepAI is not available with a VPN."}}"""));
        return Task.FromResult(SseResponse(
            """{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":null}]}""",
            """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            "[DONE]"));
    });
    await using var gateway = new DeepAiGateway(settings, handler: handler, product: new DeepAiProduct("https://deepai-fixture.invalid"), machineFingerprint: fp1);
    await gateway.StartAsync();
    using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
    const string chat = """{"model":"glm-5.3-flash","messages":[{"role":"user","content":"hi"}]}""";
    using (var refused = await local.PostAsync("/v1/chat/completions", new StringContent(chat, Encoding.UTF8, "application/json")))
    {
        var status = gateway.Status("status");
        string message = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
        Check(refused.StatusCode == HttpStatusCode.Forbidden && status.GetProperty("blocked").GetInt32() == 1 && status.GetProperty("invalid").GetInt32() == 0 && status.GetProperty("error").GetInt32() == 0 && message.Contains("账号本身未失效"), "not_available must mark the exit network as refused, not the account as invalid or failed.");
        Check(PoolStatus.Parse(status).Title == "出口网络被拒", "The pool title must read as an exit-network refusal.");
    }
    blockExit = false;
    using (var retried = await local.PostAsync("/v1/chat/completions", new StringContent(chat, Encoding.UTF8, "application/json")))
        Check(retried.StatusCode == HttpStatusCode.OK && gateway.Status("status").GetProperty("idle").GetInt32() == 1 && gateway.Status("status").GetProperty("blocked").GetInt32() == 0, "After switching exits, the next request must run and a success must clear the refusal.");
}

// 7. Hourly quota enforcement returns 429 after quota is reached.
{
    int port = FreePort();
    var settings = new Settings
    {
        Provider = Providers.DeepAi,
        Port = port,
        HourlyQuota = 1,
        Accounts = [new Account { Provider = Providers.DeepAi, Name = "Quota2", AccessToken = "fixture-deepai-key-0123456789" }]
    };
    var product = new DeepAiProduct("https://deepai-fixture.invalid");
    var handler = new StubHandler((req, _) =>
    {
        if (req.RequestUri!.AbsolutePath == "/deepai_code/models")
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"models":[{"id":"glm-5.3-flash","name":"GLM"}]}"""));
        return Task.FromResult(SseResponse(
            """{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":null}]}""",
            """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            "[DONE]"));
    });
    await using var gateway = new DeepAiGateway(settings, handler: handler, product: product, machineFingerprint: fp1);
    await gateway.StartAsync();
    using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
    using var first = await local.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json"));
    Check(first.StatusCode == HttpStatusCode.OK, "First request within hourly quota must succeed.");
    using var second = await local.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json"));
    Check(second.StatusCode == HttpStatusCode.TooManyRequests, "Second request exceeding hourly quota must return 429.");
}

// 8. Catalog image flags (three-state), premier tier, and data-URL image input through the local gateway.
{
    const string catalogJson = """
    {"models":[
      {"id":"vision","name":"Vision","input":["text","image"],"theosPerRequest":"0"},
      {"id":"text-only","name":"Text","input":["text"],"theosPerRequest":"3"},
      {"id":"unknown","name":"Unknown","premier":true},
      {"id":"plain","name":"Plain"}
    ]}
    """;
    using (var catalogHttp = new HttpClient(new StubHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, catalogJson)))))
    {
        var parsed = await new DeepAiClient(catalogHttp, new Account { Provider = Providers.DeepAi, Name = "Catalog", AccessToken = "fixture-deepai-key-0123456789" }, new DeepAiProduct("https://deepai-fixture.invalid"), fp1).FetchModelsAsync(CancellationToken.None);
        Check(parsed[0].SupportsImages == true && parsed[1].SupportsImages == false && parsed[2].SupportsImages == null, "Catalog input list must map to true/false, and a missing list to unknown (null).");
        Check(parsed[2].Tier == "付费" && parsed[3].Tier == null && parsed[1].Tier == "3 Theos/次", "premier without a price must show as paid; no price and no premier stays unknown.");
        Check(parsed[0].Cost == ModelCost.Free && parsed[1].Cost == ModelCost.Paid && parsed[2].Cost == ModelCost.Paid && parsed[3].Cost == ModelCost.Unknown && !parsed[3].IsFree,
            "Catalog cost must be free only for a zero price, paid for a price or premier, and unknown when the catalog says nothing.");
    }

    byte[] png = new byte[96 * 1024];
    new Random(7).NextBytes(png);
    byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    signature.CopyTo(png, 0);
    string pngBase64 = Convert.ToBase64String(png);
    Check(pngBase64.Contains('+'), "Fixture image must contain '+' to check unescaped forwarding.");
    string pngUrl = "data:image/png;base64," + pngBase64;
    byte[] bigPng = new byte[1536 * 1024];
    new Random(9).NextBytes(bigPng);
    signature.CopyTo(bigPng, 0);
    string bigPngUrl = "data:image/png;base64," + Convert.ToBase64String(bigPng);

    int port = FreePort();
    var settings = new Settings { Provider = Providers.DeepAi, Port = port, HourlyQuota = 50, Accounts = [new Account { Provider = Providers.DeepAi, Name = "Vision", AccessToken = "fixture-deepai-key-0123456789" }] };
    var upstreamCalls = new List<string>();
    string? chatBody = null, responsesBody = null;
    var logs = new List<string>();
    var handler = new StubHandler(async (req, ct) =>
    {
        string path = req.RequestUri!.AbsolutePath;
        upstreamCalls.Add(path);
        if (path == "/deepai_code/models")
            return JsonResponse(HttpStatusCode.OK, """
            {"models":[
              {"id":"glm-5.3-flash","name":"GLM 5.3 Flash","reasoning":true,"input":["text","image"],"theosPerRequest":"0"},
              {"id":"glm-5.3","name":"GLM 5.3","reasoning":true,"input":["text"],"theosPerRequest":"3"},
              {"id":"glm-unstated","name":"GLM Unstated","reasoning":true,"theosPerRequest":"0"},
              {"id":"gpt-6.2-astra","name":"Astra","input":["text","image"],"theosPerRequest":"40","api":"openai-responses"}
            ]}
            """);
        if (path == "/deepai_code/chat/completions")
        {
            chatBody = await req.Content!.ReadAsStringAsync(ct);
            Check(req.Content.Headers.ContentType?.MediaType == "application/json" && req.Content.Headers.ContentType.CharSet == "utf-8", "Upstream chat body must be sent as UTF-8 JSON.");
            return SseResponse(
                """{"choices":[{"index":0,"delta":{"content":"看到了"},"finish_reason":null}]}""",
                """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
                "[DONE]");
        }
        if (path == "/deepai_code/responses")
        {
            responsesBody = await req.Content!.ReadAsStringAsync(ct);
            return SseResponse(
                """{"type":"response.completed","response":{"id":"resp_img","object":"response","status":"completed","model":"gpt-6.2-astra","output":[{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"image ok"}]}]}}""");
        }
        return JsonResponse(HttpStatusCode.NotFound, "{}");
    });
    await using var gateway = new DeepAiGateway(settings, line => { lock (logs) logs.Add(line); }, handler, new DeepAiProduct("https://deepai-fixture.invalid"), fp1);
    await gateway.StartAsync();
    using var local = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
    async Task<(HttpStatusCode Status, string Body)> Post(string path, JsonObject body)
    {
        using var response = await local.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
    JsonObject ChatImage(string model, string url, string role = "user") => new()
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = role, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "描述图片" }, new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url, ["detail"] = "low" } }) })
    };

    using (var modelsResp = await local.GetAsync("/v1/models"))
    {
        using var doc = JsonDocument.Parse(await modelsResp.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        Check(data[0].GetProperty("supports_images").GetBoolean() && !data[1].GetProperty("supports_images").GetBoolean() && data[2].GetProperty("supports_images").ValueKind == JsonValueKind.Null, "/v1/models must expose supports_images as true/false/null from the catalog.");
    }

    // v1.2.1: a model with unstated input (supports_images: null) must NOT be treated as text-only.
    var (unstatedStatus, unstatedBody) = await Post("/v1/chat/completions", ChatImage("glm-unstated", pngUrl));
    Check(unstatedStatus == HttpStatusCode.OK && unstatedBody.Contains("看到了"), "A model whose catalog omits input must allow image input rather than rejecting it as text-only.");

    // Chat: a data-URL image in a user message reaches the upstream as an image_url part, '+' unescaped and detail dropped.
    var (status, body) = await Post("/v1/chat/completions", ChatImage("glm-5.3-flash", pngUrl));
    Check(status == HttpStatusCode.OK && body.Contains("看到了"), "Chat with a data-URL image on an image model must succeed.");
    using (var doc = JsonDocument.Parse(chatBody!))
    {
        var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Check(content.GetArrayLength() == 2 && content[0].GetProperty("text").GetString() == "描述图片" && content[1].GetProperty("type").GetString() == "image_url"
            && content[1].GetProperty("image_url").GetProperty("url").GetString() == pngUrl && !content[1].GetProperty("image_url").TryGetProperty("detail", out _), "Upstream chat must carry the text part and the image_url data URL without detail.");
        Check(chatBody!.Contains(pngBase64, StringComparison.Ordinal) && !chatBody.Contains("\\u", StringComparison.Ordinal), "Upstream chat body must keep base64 '+' and Chinese text unescaped.");
    }
    int before = upstreamCalls.Count;
    (status, body) = await Post("/v1/chat/completions", ChatImage("glm-5.3", pngUrl));
    Check(status == HttpStatusCode.BadRequest && body.Contains("不支持图片", StringComparison.Ordinal) && upstreamCalls.Count == before, "An image for a model declared text-only must fail locally without an upstream call.");
    (status, body) = await Post("/v1/chat/completions", ChatImage("glm-5.3-flash", "https://example.invalid/a.png"));
    Check(status == HttpStatusCode.BadRequest && body.Contains("data URL", StringComparison.Ordinal) && upstreamCalls.Count == before, "Remote image links must be refused locally.");
    (status, body) = await Post("/v1/chat/completions", ChatImage("glm-5.3-flash", "data:image/jpeg;base64," + pngBase64));
    Check(status == HttpStatusCode.BadRequest && body.Contains("格式不一致", StringComparison.Ordinal) && upstreamCalls.Count == before, "An image whose bytes do not match the declared type must be refused locally.");
    (status, _) = await Post("/v1/chat/completions", ChatImage("glm-5.3-flash", pngUrl, "system"));
    Check(status == HttpStatusCode.BadRequest && upstreamCalls.Count == before, "Images outside user messages must be refused.");

    // Bodies over 1 MB are accepted now; bodies over the known ~196 KB upstream truncation threshold are logged by size only.
    logs.Clear();
    (status, _) = await Post("/v1/chat/completions", ChatImage("glm-5.3-flash", bigPngUrl));
    Check(status == HttpStatusCode.OK && chatBody!.Length > 2 * 1024 * 1024, "A request body above the former 1 MB local limit must be forwarded.");
    lock (logs) Check(logs.Any(l => l.Contains("截断阈值", StringComparison.Ordinal) && !l.Contains("base64", StringComparison.Ordinal)), "An upstream body above the silent-truncation threshold must be logged by size without content.");

    // Bridged Responses: input_image becomes a Chat image_url part.
    var bridged = new JsonObject
    {
        ["model"] = "glm-5.3-flash", ["store"] = false,
        ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "看图" }, new JsonObject { ["type"] = "input_image", ["image_url"] = pngUrl, ["detail"] = "auto" }) })
    };
    (status, _) = await Post("/v1/responses", bridged);
    using (var doc = JsonDocument.Parse(chatBody!))
    {
        var content = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Check(status == HttpStatusCode.OK && content[1].GetProperty("image_url").GetProperty("url").GetString() == pngUrl, "Bridged /v1/responses must forward input_image as a Chat image_url part.");
    }
    bridged["input"]![0]!["content"]![1]!["image_url"] = new JsonObject { ["url"] = pngUrl };
    (status, body) = await Post("/v1/responses", bridged);
    Check(status == HttpStatusCode.BadRequest && body.Contains("data URL 字符串", StringComparison.Ordinal), "A Chat-style image_url object in Responses must be named as the wrong shape.");

    // Native Responses: input_image is forwarded as a checked data URL to /deepai_code/responses.
    var native = new JsonObject
    {
        ["model"] = "gpt-6.2-astra", ["store"] = false,
        ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "看图" }, new JsonObject { ["type"] = "input_image", ["image_url"] = pngUrl, ["detail"] = "high" }) })
    };
    (status, body) = await Post("/v1/responses", native);
    Check(status == HttpStatusCode.OK && body.Contains("image ok"), "Native /v1/responses with an image must succeed.");
    using (var doc = JsonDocument.Parse(responsesBody!))
    {
        var content = doc.RootElement.GetProperty("input")[0].GetProperty("content");
        Check(content[0].GetProperty("type").GetString() == "input_text" && content[1].GetProperty("type").GetString() == "input_image"
            && content[1].GetProperty("image_url").GetString() == pngUrl && content[1].GetProperty("detail").GetString() == "high", "Native upstream Responses must carry input_text and the input_image data URL with its detail.");
    }
    before = upstreamCalls.Count;
    native["input"]![0]!["content"]![1]!["file_id"] = "file_1";
    (status, body) = await Post("/v1/responses", native);
    Check(status == HttpStatusCode.BadRequest && upstreamCalls.Count == before, "file_id image references must be refused locally on native Responses.");
}

// 9. v1.2.1: DeepAiGateway takes a queue slot BEFORE reading the request body, so a full queue (8 waiting)
// turns away a 9th request with 429 immediately even when its body is still arriving.
{
    int qPort = FreePort();
    var qSettings = new Settings { Provider = Providers.DeepAi, Port = qPort, HourlyQuota = 50, Accounts = [new Account { Provider = Providers.DeepAi, Name = "Queue", AccessToken = "fixture-deepai-key-0123456789" }] };
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int upstreamChatCalls = 0;
    var qHandler = new StubHandler(async (req, ct) =>
    {
        if (req.RequestUri!.AbsolutePath == "/deepai_code/models")
            return JsonResponse(HttpStatusCode.OK, """{"models":[{"id":"glm-5.3-flash","name":"GLM"}]}""");
        Interlocked.Increment(ref upstreamChatCalls);
        entered.TrySetResult();
        await release.Task.WaitAsync(ct);
        return SseResponse(
            """{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":null}]}""",
            """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            "[DONE]");
    });
    await using var qGateway = new DeepAiGateway(qSettings, handler: qHandler, product: new DeepAiProduct("https://deepai-fixture.invalid"), machineFingerprint: fp1, requestTimeout: TimeSpan.FromSeconds(30), queueTimeout: TimeSpan.FromSeconds(30));
    await qGateway.StartAsync();
    using var qApi = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{qPort}"), Timeout = TimeSpan.FromSeconds(15) };
    qApi.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", qSettings.ApiKey);
    Task<HttpResponseMessage> SendChat() => qApi.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"q"}]}""", Encoding.UTF8, "application/json"));
    var active = SendChat();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var queued = Enumerable.Range(0, 8).Select(_ => SendChat()).ToArray();
    await Task.Delay(TimeSpan.FromSeconds(1.2));
    using var probe = new TcpClient();
    await probe.ConnectAsync(IPAddress.Loopback, qPort);
    var netStream = probe.GetStream();
    await netStream.WriteAsync(Encoding.ASCII.GetBytes($"POST /v1/chat/completions HTTP/1.1\r\nHost: 127.0.0.1:{qPort}\r\nAuthorization: Bearer {qSettings.ApiKey}\r\nContent-Type: application/json\r\nContent-Length: 1048576\r\n\r\n{{\"model\":\"glm-5.3-flash\",\"messages\":["));
    string head = "";
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buf = new byte[64];
        head = Encoding.ASCII.GetString(buf, 0, await netStream.ReadAsync(buf, deadline.Token));
    }
    catch (OperationCanceledException) { }
    Check(head.StartsWith("HTTP/1.1 429", StringComparison.Ordinal), "A full DeepAI queue must refuse an overflow request with 429 before reading its body.");
    release.TrySetResult();
    using var activeDone = await active;
    var queuedDone = await Task.WhenAll(queued);
    Check(activeDone.IsSuccessStatusCode && queuedDone.All(r => r.IsSuccessStatusCode) && upstreamChatCalls == 9, "All 9 admitted DeepAI requests must complete once unblocked.");
    foreach (var r in queuedDone) r.Dispose();
}

// 10. PR #30 review regressions: DeepAiProduct with-expression, equal request/queue timeout reset, UTF-8 BOM, reasoning field order, invalid UTF-8 SSE.
{
    var p1 = new DeepAiProduct("https://a-deepai.invalid");
    var p2 = p1 with { Endpoint = "https://b-deepai.invalid/" };
    Check(p2.NormalizedEndpoint == "https://b-deepai.invalid" && p2.Host == "b-deepai.invalid"
        && p2.ModelUrl("/chat/completions") == new Uri("https://b-deepai.invalid/deepai_code/chat/completions")
        && p2.ModelUrl("/responses") == new Uri("https://b-deepai.invalid/deepai_code/responses")
        && p2 == new DeepAiProduct("https://b-deepai.invalid/"),
        "DeepAiProduct with { Endpoint = ... } must refresh NormalizedEndpoint, Host, and cached URIs while preserving record equality.");
    RejectArg(() => _ = p1 with { Endpoint = "not-a-uri" }, "DeepAiProduct with invalid Endpoint must throw ArgumentException.");

    int eqPort = FreePort();
    var eqSettings = new Settings { Provider = Providers.DeepAi, Port = eqPort, HourlyQuota = 50, Accounts = [new Account { Provider = Providers.DeepAi, Name = "EqTimeout", AccessToken = "fixture-deepai-key-0123456789" }] };
    var eqEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int eqCalls = 0;
    var eqHandler = new StubHandler(async (req, ct) =>
    {
        if (req.RequestUri!.AbsolutePath == "/deepai_code/models")
            return JsonResponse(HttpStatusCode.OK, """{"models":[{"id":"glm-5.3-flash","name":"GLM"}]}""");
        Interlocked.Increment(ref eqCalls); eqEntered.TrySetResult();
        await Task.Delay(550, ct);
        return SseResponse("""{"choices":[{"index":0,"delta":{"content":"ok"},"finish_reason":"stop"}]}""", "[DONE]");
    });
    await using (var eqGateway = new DeepAiGateway(eqSettings, handler: eqHandler, product: new DeepAiProduct("https://deepai-fixture.invalid"), machineFingerprint: fp1, requestTimeout: TimeSpan.FromMilliseconds(900), queueTimeout: TimeSpan.FromMilliseconds(900)))
    {
        await eqGateway.StartAsync();
        using var eqApi = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{eqPort}"), Timeout = TimeSpan.FromSeconds(10) };
        eqApi.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", eqSettings.ApiKey);
        Task<HttpResponseMessage> PostEq() => eqApi.PostAsync("/v1/chat/completions", new StringContent("""{"model":"glm-5.3-flash","messages":[{"role":"user","content":"eq"}]}""", Encoding.UTF8, "application/json"));
        var first = PostEq(); await eqEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = PostEq();
        using var r1 = await first; using var r2 = await second;
        Check(r1.IsSuccessStatusCode && r2.IsSuccessStatusCode && eqCalls == 2,
            "When DeepAiGateway requestTimeout equals queueTimeout, dequeue must still grant a full execution window.");
    }

    int edgePort = FreePort();
    var edgeSettings = new Settings { Provider = Providers.DeepAi, Port = edgePort, HourlyQuota = 50, Accounts = [new Account { Provider = Providers.DeepAi, Name = "Edge", AccessToken = "fixture-deepai-key-0123456789" }] };
    string edgeMode = "reasoning-null";
    var edgeHandler = new StubHandler((req, _) =>
    {
        if (req.RequestUri!.AbsolutePath == "/deepai_code/models")
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"models":[{"id":"glm-5.3-flash","name":"GLM"}]}"""));
        if (edgeMode == "reasoning-null")
            return Task.FromResult(SseResponse("""{"choices":[{"index":0,"delta":{"reasoning":"think-only","reasoning_content":null,"content":"ok"},"finish_reason":"stop"}]}""", "[DONE]"));
        if (edgeMode == "reasoning-preferred")
            return Task.FromResult(SseResponse("""{"choices":[{"index":0,"delta":{"reasoning_content":"preferred","reasoning":{"nested":1},"content":"ok"},"finish_reason":"stop"}]}""", "[DONE]"));
        if (edgeMode == "reasoning-bad-only")
            return Task.FromResult(SseResponse("""{"choices":[{"index":0,"delta":{"reasoning":{"nested":1},"content":"ok"},"finish_reason":"stop"}]}""", "[DONE]"));
        byte[] raw = [.. Encoding.UTF8.GetBytes("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hi"), 0xFF, 0xFE, .. Encoding.UTF8.GetBytes("\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n")];
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(raw) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } });
    });
    await using var edgeGateway = new DeepAiGateway(edgeSettings, handler: edgeHandler, product: new DeepAiProduct("https://deepai-fixture.invalid"), machineFingerprint: fp1);
    await edgeGateway.StartAsync();
    using var edgeApi = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{edgePort}"), Timeout = TimeSpan.FromSeconds(10) };
    edgeApi.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", edgeSettings.ApiKey);
    const string chatPayload = """{"model":"glm-5.3-flash","messages":[{"role":"user","content":"edge"}],"stream":false}""";
    // UTF-8 BOM + trailing reasoning_content:null must preserve bare reasoning.
    using (var bomContent = new ByteArrayContent([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(chatPayload)]))
    {
        bomContent.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var resp = await edgeApi.PostAsync("/v1/chat/completions", bomContent);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var msg = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
        Check(resp.IsSuccessStatusCode && msg.GetProperty("reasoning_content").GetString() == "think-only" && msg.GetProperty("content").GetString() == "ok",
            "UTF-8 BOM body must succeed and trailing reasoning_content:null must not erase prior bare reasoning.");
    }
    edgeMode = "reasoning-preferred";
    using (var resp = await edgeApi.PostAsync("/v1/chat/completions", new StringContent(chatPayload, Encoding.UTF8, "application/json")))
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Check(resp.IsSuccessStatusCode && doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("reasoning_content").GetString() == "preferred",
            "Non-string bare reasoning must be ignored when reasoning_content is present.");
    }
    edgeMode = "reasoning-bad-only";
    using (var resp = await edgeApi.PostAsync("/v1/chat/completions", new StringContent(chatPayload, Encoding.UTF8, "application/json")))
        Check(resp.StatusCode == HttpStatusCode.BadGateway, "Non-string bare reasoning without reasoning_content must fail with 502.");
    edgeMode = "invalid-utf8";
    using (var resp = await edgeApi.PostAsync("/v1/chat/completions", new StringContent(chatPayload, Encoding.UTF8, "application/json")))
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        string content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        Check(resp.IsSuccessStatusCode && content.StartsWith("hi", StringComparison.Ordinal) && content.Contains('\uFFFD'),
            "Invalid UTF-8 bytes in DeepAI SSE must be replaced with U+FFFD instead of failing.");
    }
}

Console.WriteLine($"PASS: {checks} DeepAI Code OAuth, protocol, and gateway checks (mock HTTP only; no real account or credits)");

static byte[] BuildRawSmbios(byte major, byte minor, byte[] uuid16)
{
    // Header (8 bytes) + Type 0 stub (4 + 2 bytes) + Type 1 System Info (24 + 2 bytes) + Type 127 End (4 + 2 bytes)
    var table = new List<byte>();
    // Type 0 (BIOS Info) with one string + double NUL
    table.AddRange([0, 4, 0, 0]);
    table.AddRange(Encoding.ASCII.GetBytes("Vendor"));
    table.AddRange([0, 0]);
    // Type 1 (System Info): header(4) + Manufacturer/Product/Version/Serial(4) + UUID(16) = 24 bytes
    table.AddRange([1, 24, 1, 0, 0, 0, 0, 0]);
    table.AddRange(uuid16);
    table.AddRange([0, 0]);
    // Type 127 (End of Table)
    table.AddRange([127, 4, 2, 0, 0, 0]);
    byte[] raw = new byte[8 + table.Count];
    raw[1] = major;
    raw[2] = minor;
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), (uint)table.Count);
    table.CopyTo(raw, 8);
    return raw;
}

file sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => respond(request, cancellationToken);
}
