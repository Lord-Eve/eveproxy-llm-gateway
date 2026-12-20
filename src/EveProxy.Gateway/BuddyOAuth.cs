using Microsoft.AspNetCore.WebUtilities;

namespace EveProxy.Gateway;

public sealed class BuddyOAuth(HttpClient http, string provider)
{
    private readonly BuddyProduct product = BuddyProduct.ForProvider(provider);

    public async Task<BuddyTokens> LoginAsync(Func<Uri, Task> openBrowser, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var start = product.Request(HttpMethod.Post, "/v2/plugin/auth/state?platform=" + Uri.EscapeDataString(product.Platform));
        start.Headers.TryAddWithoutValidation("X-No-Authorization", "true"); start.Headers.TryAddWithoutValidation("X-No-User-Id", "true");
        start.Headers.TryAddWithoutValidation("X-No-Enterprise-Id", "true"); start.Headers.TryAddWithoutValidation("X-No-Department-Info", "true");
        using var started = await SendAsync(start, timeout.Token); if (!started.IsSuccessStatusCode) throw await BuddyHttp.ErrorAsync(product, started, timeout.Token);
        using var startJson = await BuddyHttp.ReadJsonAsync(started, timeout.Token);
        int sc = BuddyHttp.Code(startJson.RootElement); if (sc != 0) throw BuddyHttp.Failure(product, (int)started.StatusCode, sc);
        var sd = BuddyHttp.Data(startJson.RootElement); string state = BuddyHttp.Field(Text(sd, "state"), "授权状态", true, 4096), addr = Text(sd, "authUrl");
        if (!Uri.TryCreate(addr, UriKind.Absolute, out var url) || url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length > 0 || !product.IsLoginHost(url.Host) || addr.Length > 8192) throw new UpstreamException(502, "Buddy 登录服务返回了不受信任的授权网址。");
        if (provider == Providers.WorkBuddy) { var b = new UriBuilder(url); var q = QueryHelpers.ParseQuery(b.Query); q["version"] = BuddyProduct.WorkBuddyProtocolVersion; q["loginSessionId"] = Guid.NewGuid().ToString(); b.Query = string.Join('&', q.SelectMany(p => p.Value.Select(v => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(v ?? "")))); url = b.Uri; }
        await openBrowser(url); string qs = "?state=" + Uri.EscapeDataString(state);
        using var tokenJson = await PollAsync("/v2/plugin/auth/token" + qs, 11217, null, timeout.Token);
        var token = ParseTokens(BuddyHttp.Data(tokenJson.RootElement)); var temp = new Account { Provider = provider }; token.Apply(temp);
        using var accJson = await PollAsync("/v2/plugin/login/account" + qs, 12151, temp, timeout.Token);
        var d = BuddyHttp.Data(accJson.RootElement); string user = Text(d, "uid"); if (user.Length == 0) user = JwtText(token.AccessToken, "sub"); string type = Text(d, "type");
        return token with { UserId = BuddyHttp.Field(user, "用户标识", true), EnterpriseId = BuddyHttp.Field(Text(d, "enterpriseId"), "企业标识"), AccountType = BuddyHttp.Field(type.Length == 0 ? "personal" : type, "账号类型") };
    }

    private async Task<JsonDocument> PollAsync(string path, int pendingCode, Account? account, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            using var req = product.Request(HttpMethod.Get, path, account);
            if (account == null) req.Headers.TryAddWithoutValidation("X-No-Authorization", "true");
            req.Headers.TryAddWithoutValidation("X-No-User-Id", "true"); req.Headers.TryAddWithoutValidation("X-No-Enterprise-Id", "true");
            HttpResponseMessage resp;
            try { resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); } catch (HttpRequestException) { continue; } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
            using (resp)
            {
                JsonDocument json; try { json = await BuddyHttp.ReadJsonAsync(resp, ct); } catch (UpstreamException) when (!resp.IsSuccessStatusCode) { throw BuddyHttp.Failure(product, (int)resp.StatusCode); }
                int code = BuddyHttp.Code(json.RootElement);
                if (code == pendingCode || resp.IsSuccessStatusCode && code == 0 && BuddyHttp.Data(json.RootElement).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) { json.Dispose(); continue; }
                if (!resp.IsSuccessStatusCode || code != 0) { json.Dispose(); throw BuddyHttp.Failure(product, (int)resp.StatusCode, code); }
                return json;
            }
        }
    }

    public async Task<BuddyTokens> RefreshAsync(Account account, CancellationToken ct)
    {
        Arg(account.Provider == provider, "Buddy 授权与当前平台不匹配。");
        if (account.BuddyDomain.Length > 0 && !product.IsCredentialDomain(account.BuddyDomain)) throw new UpstreamException(401, "Buddy 授权所属地区与所选平台不匹配，请重新登录。");
        if (account.RefreshToken.Length < 16 || account.BuddyRefreshExpiresAt > 0 && account.BuddyRefreshExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new UpstreamException(401, product.Name + "刷新授权已失效，请重新登录。");
        using var req = product.Request(HttpMethod.Post, "/v2/plugin/auth/token/refresh", account);
        req.Headers.TryAddWithoutValidation("X-Refresh-Token", account.RefreshToken); req.Headers.TryAddWithoutValidation("X-Auth-Refresh-Source", "ide-main");
        using var resp = await SendAsync(req, ct); if (!resp.IsSuccessStatusCode) throw await BuddyHttp.ErrorAsync(product, resp, ct, true);
        using var json = await BuddyHttp.ReadJsonAsync(resp, ct);
        int code = BuddyHttp.Code(json.RootElement); if (code != 0) throw BuddyHttp.Failure(product, (int)resp.StatusCode, code, true);
        return ParseTokens(BuddyHttp.Data(json.RootElement), account);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) { try { return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); } catch (HttpRequestException ex) { throw new UpstreamException(502, product.Name + "登录服务连接失败，请检查网络。", inner: ex); } }

    private BuddyTokens ParseTokens(JsonElement data, Account? prev = null)
    {
        string access = BuddyHttp.Field(Text(data, "accessToken"), "访问令牌", true, 32768), refresh = BuddyHttp.Field(Text(data, "refreshToken") is { Length: > 0 } rf ? rf : prev?.RefreshToken ?? "", "刷新令牌", true, 32768), tt = Text(data, "tokenType");
        if (access.Length < 16 || refresh.Length < 16) throw new UpstreamException(502, "Buddy 登录响应缺少有效令牌。");
        if (tt.Length > 0 && !tt.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) throw new UpstreamException(502, "Buddy 返回了不支持的令牌类型。");
        string domain = BuddyHttp.Field(Text(data, "domain") is { Length: > 0 } dm ? dm : prev?.BuddyDomain is { Length: > 0 } pd ? pd : product.Host, "认证域名");
        if (!product.IsCredentialDomain(domain)) throw new UpstreamException(502, "Buddy 授权域名与所选区域不匹配。");
        long exp = Expiry(data, "expiresAt", "expiresIn", access), rexp = Expiry(data, "refreshExpiresAt", "refreshExpiresIn", refresh);
        return new(access, refresh, exp == 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300 : exp, prev?.BuddyUserId ?? "", domain, prev?.BuddyEnterpriseId ?? "", prev?.BuddyAccountType ?? "personal", rexp == 0 ? prev?.BuddyRefreshExpiresAt ?? 0 : rexp);
    }

    private static long Expiry(JsonElement d, string absKey, string relKey, string token)
    {
        string abs = Text(d, absKey);
        if (long.TryParse(abs, NumberStyles.None, CultureInfo.InvariantCulture, out long n) && n > 0) return n > 1_000_000_000_000 ? n / 1000 : n;
        if (DateTimeOffset.TryParse(abs, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)) return dt.ToUnixTimeSeconds();
        if (long.TryParse(JwtText(token, "exp"), out long exp) && exp > 0) return exp;
        if (long.TryParse(Text(d, relKey), out long ttl) && ttl is > 0 and <= 315360000) return (long.TryParse(JwtText(token, "iat"), out long iat) && iat > 0 ? iat : DateTimeOffset.UtcNow.ToUnixTimeSeconds()) + ttl;
        return 0;
    }

    internal static string JwtText(string token, string name)
    {
        string[] parts = token.Split('.'); if (parts.Length != 3 || parts[1].Length > 65536) return "";
        try { string p = parts[1].Replace('-', '+').Replace('_', '/'); using var j = JsonDocument.Parse(Convert.FromBase64String(p.PadRight((p.Length + 3) / 4 * 4, '='))); return Text(j.RootElement, name); } catch (Exception ex) when (ex is FormatException or JsonException) { return ""; }
    }
}
