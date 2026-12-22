using Microsoft.AspNetCore.WebUtilities;

namespace EveProxy.Gateway;

public sealed class DeepAiLoginInput : OAuthCodeInput
{
    private readonly string expectedState;
    internal DeepAiLoginInput(CancellationToken token, string expectedState = "") : base(token) => this.expectedState = expectedState;
    public bool SubmitCode(string raw)
    {
        string text = (raw ?? "").Trim(); if (text.Length is 0 or > 8192) return false;
        if (text.Contains("://", StringComparison.Ordinal) || text.Contains('?') || text.Contains("code=", StringComparison.OrdinalIgnoreCase))
        {
            string q = Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.Query : text.IndexOf('?') is int qi and >= 0 ? text[qi..] : "?" + text.TrimStart('?');
            var parsed = QueryHelpers.ParseQuery(q); if (!parsed.TryGetValue("code", out var cv)) return false;
            if (parsed.TryGetValue("state", out var sv) && expectedState.Length > 0) { byte[] g = Encoding.UTF8.GetBytes(sv.ToString().Trim()), e = Encoding.UTF8.GetBytes(expectedState); if (g.Length != e.Length || !CryptographicOperations.FixedTimeEquals(g, e)) return false; }
            text = cv.ToString().Trim();
        }
        return IsAsciiToken(text, 1, 4096) && TryComplete(text);
    }
    internal void Reject() => Fail("DeepAI Code 登录未获授权，请重试。");
}

// Browser OAuth + PKCE (RFC 8252 loopback callback) matching DeepAI Code 0.3.45-0.3.56.
public sealed class DeepAiOAuth(HttpClient http, DeepAiProduct? product = null, int callbackPort = 0, TimeSpan? retryBaseDelay = null)
{
    private static readonly Regex IdPattern = new("^[1-9][0-9]{0,19}$", RegexOptions.CultureInvariant), LegacyPattern = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
    private readonly DeepAiProduct product = product ?? new DeepAiProduct();
    private readonly TimeSpan retryBase = retryBaseDelay ?? TimeSpan.FromMilliseconds(500);
    public static string Challenge(string verifier) => LoopbackOAuth.Challenge(verifier);

    public async Task<DeepAiCredentials> ExchangeAsync(string code, string verifier, CancellationToken ct)
    {
        code = (code ?? "").Trim(); if (!IsAsciiToken(code, 1, 4096)) throw new UpstreamException(400, "DeepAI Code 授权码格式无效。");
        bool v2 = !string.IsNullOrEmpty(verifier);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(v2 ? new Dictionary<string, string> { ["code"] = code, ["code_verifier"] = verifier } : new Dictionary<string, string> { ["code"] = code });
        for (int tries = 0; ;)
        {
            ct.ThrowIfCancellationRequested();
            using var req = new HttpRequestMessage(HttpMethod.Post, product.ModelUrl(v2 ? "/desktop_auth/exchange/v2/" : "/desktop_auth/exchange/")) { Content = JsonBody(body) };
            req.Headers.TryAddWithoutValidation("User-Agent", "node"); req.Headers.TryAddWithoutValidation("Accept", "*/*"); req.Headers.TryAddWithoutValidation("Accept-Language", "*"); req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            HttpResponseMessage resp;
            try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); } catch (HttpRequestException ex) { if (v2 && tries < 2) { await BackoffAsync(tries++, ct); continue; } throw new UpstreamException(502, "DeepAI Code 登录服务连接失败，请检查网络。", inner: ex); }
            using (resp)
            {
                if (v2 && resp.StatusCode == HttpStatusCode.NotFound) { v2 = false; continue; }
                if (v2 && tries < 2 && resp.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout) { await BackoffAsync(tries++, ct); continue; }
                if (!resp.IsSuccessStatusCode) throw (await DeepAiHttp.ReadErrorAsync(resp, ct)).Exception;
                using var json = await DeepAiHttp.ReadJsonAsync(resp, ct); return ParseCredentials(json.RootElement);
            }
        }
    }

    private Task BackoffAsync(int a, CancellationToken ct) => retryBase <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(TimeSpan.FromMilliseconds(Math.Min(2000, retryBase.TotalMilliseconds * (a + 1))), ct);

    private static DeepAiCredentials ParseCredentials(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new UpstreamException(502, "DeepAI Code 登录响应格式无效。");
        string key = (Text(root, "api_key") is { Length: > 0 } k ? k : Text(root, "key")).Trim();
        if (!IsAsciiToken(key, 16, 512)) throw new UpstreamException(502, "DeepAI Code 登录响应缺少有效的 Api-Key。");
        bool hasId = root.TryGetProperty("account_id", out var idn) && idn.ValueKind != JsonValueKind.Null;
        if (hasId && (idn.ValueKind != JsonValueKind.String || !IdPattern.IsMatch(idn.GetString()!))) throw new UpstreamException(502, "DeepAI Code 登录响应中的账号标识格式无效。");
        if (root.TryGetProperty("legacy_account_ids", out var leg) && leg.ValueKind != JsonValueKind.Null) { if (!hasId || leg.ValueKind != JsonValueKind.Array || leg.GetArrayLength() == 0) throw new UpstreamException(502, "DeepAI Code 登录响应中的历史账号标识无效。"); foreach (var it in leg.EnumerateArray()) if (it.ValueKind != JsonValueKind.String || !LegacyPattern.IsMatch(it.GetString()!)) throw new UpstreamException(502, "DeepAI Code 登录响应中的历史账号标识包含非法项。"); }
        string user = Text(root, "username").Trim(); if (user.Length > 254 || user.Any(char.IsControl)) user = "";
        return new(key, user, Prop(root, "is_pro", JsonValueKind.True, out _));
    }

    public async Task<DeepAiCredentials> LoginAsync(Func<Uri, Task> openBrowser, CancellationToken ct, Action<DeepAiLoginInput>? codeReady = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMinutes(5));
        // DeepAI rejects short state values (< 64 hex) with 400 Invalid desktop sign-in request.
        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(), verifier = LoopbackOAuth.Base64Url(RandomNumberGenerator.GetBytes(32)), challenge = Challenge(verifier);
        using var input = new DeepAiLoginInput(timeout.Token, state);
        return await LoopbackOAuth.RunCallbackServerAsync(callbackPort, "/auth-callback", state, "Invalid sign-in callback.", "DeepAI Code 登录回调已收到，请返回 EveProxy。此页面可关闭。",
            input.Reject, input.SubmitCode, async port => { codeReady?.Invoke(input); await openBrowser(new(product.ModelUrl("/desktop_auth/").AbsoluteUri + $"?state={Uri.EscapeDataString(state)}&port={port}&code_challenge={Uri.EscapeDataString(challenge)}&code_challenge_method=S256")); return await ExchangeAsync(await input.Code.WaitAsync(timeout.Token), verifier, timeout.Token); }, timeout.Token);
    }
}
