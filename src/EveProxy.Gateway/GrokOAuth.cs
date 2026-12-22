namespace EveProxy.Gateway;

public sealed record GrokTokens(string AccessToken, string RefreshToken, long ExpiresAt);
public sealed record GrokAuthorization(Uri Url, string State, string Verifier);

// A code is usable only by the login attempt that created its PKCE verifier.
public sealed class GrokLoginInput(CancellationToken token) : OAuthCodeInput(token)
{
    public bool SubmitCode(string code) { code = code.Trim(); return IsAsciiToken(code, 1, 8192) && TryComplete(code); }
    internal void Reject() => Fail("Grok 登录未获授权，请重试。");
}

// Independent implementation of the public OAuth/PKCE protocol; reference Cherry Studio v2.1.6.
public sealed class GrokOAuth(HttpClient http, int callbackPort = 56121)
{
    public const string ClientId = "b1a00492-073a-47ea-816f-4c329264a828";
    private string? tokenEndpoint;
    private string Redirect => $"http://127.0.0.1:{callbackPort}/callback";
    public static string Challenge(string verifier) => LoopbackOAuth.Challenge(verifier);
    private static string Endpoint(JsonElement json, string key) => json.TryGetProperty(key, out var v) && Uri.TryCreate(v.GetString(), UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == "auth.x.ai" && u.UserInfo.Length == 0 && u.IsDefaultPort ? u.AbsoluteUri : throw new UpstreamException(502, "Grok OAuth 返回了不受信任的认证端点。");

    private async Task<string> DiscoverAsync(bool needAuthorize, CancellationToken ct)
    {
        using var resp = await http.GetAsync("https://auth.x.ai/.well-known/openid-configuration", ct);
        if (!resp.IsSuccessStatusCode) throw new UpstreamException(502, "无法读取 Grok 官方登录配置，请检查网络。");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        tokenEndpoint = Endpoint(doc.RootElement, "token_endpoint"); return needAuthorize ? Endpoint(doc.RootElement, "authorization_endpoint") : "";
    }

    public async Task<GrokAuthorization> AuthorizeAsync(CancellationToken ct)
    {
        string authorize = await DiscoverAsync(true, ct), state = LoopbackOAuth.Base64Url(RandomNumberGenerator.GetBytes(32)), verifier = LoopbackOAuth.Base64Url(RandomNumberGenerator.GetBytes(32));
        var p = new Dictionary<string, string> { ["response_type"] = "code", ["client_id"] = ClientId, ["redirect_uri"] = Redirect, ["scope"] = "openid profile email offline_access grok-cli:access api:access", ["state"] = state, ["nonce"] = LoopbackOAuth.Base64Url(RandomNumberGenerator.GetBytes(16)), ["code_challenge"] = Challenge(verifier), ["code_challenge_method"] = "S256" };
        return new(new Uri(authorize + "?" + string.Join('&', p.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)))), state, verifier);
    }

    public Task<GrokTokens> ExchangeAsync(string code, string verifier, CancellationToken ct) => PostAsync(new() { ["grant_type"] = "authorization_code", ["client_id"] = ClientId, ["code"] = code, ["code_verifier"] = verifier, ["redirect_uri"] = Redirect }, "", ct);
    public Task<GrokTokens> RefreshAsync(string refresh, CancellationToken ct) => PostAsync(new() { ["grant_type"] = "refresh_token", ["client_id"] = ClientId, ["refresh_token"] = refresh }, refresh, ct);

    private async Task<GrokTokens> PostAsync(Dictionary<string, string> values, string oldRefresh, CancellationToken ct)
    {
        if (tokenEndpoint == null) await DiscoverAsync(false, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var content = new FormUrlEncodedContent(values); using var resp = await http.PostAsync(tokenEndpoint, content, timeout.Token);
        if (!resp.IsSuccessStatusCode) { int c = (int)resp.StatusCode; throw new UpstreamException(c is 400 or 401 or 403 ? 401 : c == 429 ? 429 : 502, c is 400 or 401 or 403 ? "Grok 授权已失效或被拒绝，请重新登录。" : c == 429 ? "Grok 登录刷新受到限流，请稍后重试。" : "Grok 登录服务暂时不可用，请稍后重试。"); }
        using var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(timeout.Token)); var r = body.RootElement;
        string access = Text(r, "access_token"), refresh = Text(r, "refresh_token") is { Length: > 0 } rf ? rf : oldRefresh;
        if (!IsAsciiToken(access, 16, 32768) || !IsAsciiToken(refresh, 16, 32768)) throw new UpstreamException(502, "Grok 登录响应缺少有效的访问或刷新令牌。");
        return new(access, refresh, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (r.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var ttl) ? Math.Clamp(ttl, 1, 604800) : 1800));
    }

    public async Task<GrokTokens> LoginAsync(Func<Uri, Task> openBrowser, CancellationToken ct, Action<GrokLoginInput>? codeReady = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var attempt = await AuthorizeAsync(timeout.Token); using var input = new GrokLoginInput(timeout.Token);
        // Bind before opening the browser; a busy Cherry callback port fails without consuming a code.
        return await LoopbackOAuth.RunCallbackServerAsync(callbackPort, "/callback", attempt.State, "Invalid authorization callback.", "登录回调已收到，请返回桌面程序。此页面可关闭。",
            input.Reject, input.SubmitCode, async _ => { codeReady?.Invoke(input); await openBrowser(attempt.Url); return await ExchangeAsync(await input.Code.WaitAsync(timeout.Token), attempt.Verifier, timeout.Token); }, timeout.Token);
    }
}
