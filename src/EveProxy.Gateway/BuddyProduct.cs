namespace EveProxy.Gateway;

// Protocol reference: iJetLi/deepseek-harness-codearts, commit
// 6fa74723d42ff605d1de349589c21a1ac4eb7ba2 (MIT). No upstream runtime is used.
public sealed record BuddyProduct(string Provider, string Name, string Endpoint, string Platform, string ProductCode)
{
    // The protocol versions are the official client versions these requests stand for. WorkBuddy's follows the newest
    // entry of the official international changelog (workbuddy.ai/docs/workbuddy/Changelog, read 2026-12-18); confirm against
    // a capture of the official client before a release, since the upstream answers 12403 to a UA it cannot parse.
    public const string ClientVersion = "2.0.0", CodeBuddyProtocolVersion = "1.106.1", WorkBuddyProtocolVersion = "5.12.5";
    public string Host => new Uri(Endpoint).Host;
    public string ProtocolVersion => Provider == Providers.CodeBuddy ? CodeBuddyProtocolVersion : WorkBuddyProtocolVersion;
    public string AttributionName => Provider == Providers.CodeBuddy ? "CodeBuddy" : "WorkBuddy";
    public string UserAgent(string? model = null) => Provider == Providers.CodeBuddy ? "CodeBuddyIDE/" + ProtocolVersion : $"WorkBuddy/{ProtocolVersion} {(model != null && (model.StartsWith("glm-", StringComparison.Ordinal) || model.StartsWith("hy", StringComparison.Ordinal) || model.StartsWith("kimi-", StringComparison.Ordinal) || model.StartsWith("minimax-", StringComparison.Ordinal)) ? "WorkBuddy" : "WorkBuddy AI")}/{ProtocolVersion} CLI/{ProtocolVersion}";
    public static BuddyProduct ForProvider(string provider) => provider switch { Providers.CodeBuddy => new(provider, "CodeBuddy（国内版）", "https://copilot.tencent.com", "ide", "codebuddy"), Providers.WorkBuddy => new(provider, "WorkBuddy（国际版）", "https://www.workbuddy.ai", "workbuddy-ai", "workbuddy"), _ => throw new ArgumentException("请选择 CodeBuddy 国内版或 WorkBuddy 国际版。") };
    public bool IsLoginHost(string host) => Providers.IsBuddyLoginHost(Provider, host);
    public bool IsCredentialDomain(string host) => Providers.IsBuddyCredentialDomain(Provider, host);

    internal HttpRequestMessage Request(HttpMethod method, string path, Account? account = null, bool control = true, string? model = null)
    {
        var req = new HttpRequestMessage(method, Endpoint + path);
        // The upstream parses these product/version identifiers (12403 if its UA
        // cannot be parsed). They describe protocol compatibility, not our app version.
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent(control ? null : model)); req.Headers.TryAddWithoutValidation("X-Domain", Host);
        req.Headers.TryAddWithoutValidation("X-Product-Code", ProductCode); req.Headers.TryAddWithoutValidation("X-Product", control ? "SaaS" : AttributionName);
        if (!control) { req.Headers.TryAddWithoutValidation("X-IDE-Name", AttributionName); req.Headers.TryAddWithoutValidation("X-IDE-Type", AttributionName); req.Headers.TryAddWithoutValidation("X-IDE-Version", ProtocolVersion); }
        if (account != null) { req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken); if (account.BuddyEnterpriseId.Length > 0) { req.Headers.TryAddWithoutValidation("X-Enterprise-Id", account.BuddyEnterpriseId); req.Headers.TryAddWithoutValidation("X-Tenant-Id", account.BuddyEnterpriseId); } }
        return req;
    }
}

public sealed record BuddyTokens(string AccessToken, string RefreshToken, long ExpiresAt, string UserId, string Domain, string EnterpriseId, string AccountType, long RefreshExpiresAt) { public void Apply(Account a) { a.AccessToken = AccessToken; a.RefreshToken = RefreshToken; a.TokenExpiresAt = ExpiresAt; a.BuddyUserId = UserId; a.BuddyDomain = Domain; a.BuddyEnterpriseId = EnterpriseId; a.BuddyAccountType = AccountType; a.BuddyRefreshExpiresAt = RefreshExpiresAt; } }
// SupportsImages is null when the catalog does not say; only an explicit false blocks images locally.
public sealed record BuddyModel(string Id, string Name, int? MaxInputTokens = null, int? MaxOutputTokens = null, bool? SupportsImages = null, string[]? ReasoningEfforts = null, string? DefaultReasoningEffort = null, string? Tier = null) { public ModelCost Cost => ModelCosts.FromBuddyTier(Tier); }
public sealed record BuddyBalance(decimal Credits, int ActivePackages, DateTimeOffset CheckedAt);
// A refusal whose upstream code the pool acts on: 6004 cools the account for the model, 14003 waits once,
// 11140 (restricted) disables the account and pauses the pool, 11128 is returned as it is.
public sealed class BuddyUpstreamException(int status, string message, int code, string upstreamMessage, DateTimeOffset? resetAt, TimeSpan? retryAfter, bool restricted = false) : UpstreamException(status, message) { public int Code { get; } = code; public string UpstreamMessage { get; } = upstreamMessage; public DateTimeOffset? ResetAt { get; } = resetAt; public TimeSpan? RetryAfter { get; } = retryAfter; public bool Restricted { get; } = restricted; }

internal static class BuddyHttp
{
    // ModelNotInPlan, "model [X] is not allowed for user type [...]", is the account's plan, not the request shape.
    // The other codes are those whose wording the gateway keeps and acts on (see docs/buddy.md).
    internal const int ModelNotInPlan = 11158, RateLimited = 6004, ModelBusy = 14003, AccountRestricted = 11140, ChannelRejected = 11128;
    internal static UpstreamException PlanRestricted(BuddyProduct p) => new(403, p.Name + "当前账号套餐不能使用该模型（上游代码 11158）。请改用账号有权限的模型；模型列表中标为 Pro Only 等层级的模型通常需要付费账号，免费账号可用 DeepSeek、GLM、Kimi、混元等。");
    internal static Task<JsonDocument> ReadJsonAsync(HttpResponseMessage r, CancellationToken ct) => GatewayHttp.ReadJsonAsync(r, "Buddy", ct);
    internal static int Code(JsonElement s) => int.TryParse(Text(s, "code"), out int c) ? c : 0;
    internal static JsonElement Data(JsonElement r) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("data", out var d) ? d : default;
    // A business code, as a number or a string, at the top or inside "error".
    internal static int FrameCode(JsonElement f) => Code(f) is not 0 and int c ? c : f.ValueKind == JsonValueKind.Object && f.TryGetProperty("error", out var e) ? Code(e) : 0;
    internal static string Field(string v, string label, bool required = false, int max = 1024) => v.Length > max || v.Any(c => c < 33 || c > 126) || required && v.Length == 0 ? throw new UpstreamException(502, $"Buddy 上游返回了无效的{label}。") : v;

    internal static async Task<UpstreamException> ErrorAsync(BuddyProduct p, HttpResponseMessage r, CancellationToken ct, bool refresh = false)
    {
        // An HTML error page must retain its HTTP status.
        var d = BuddyErrorDetail.Empty; try { using var body = await ReadJsonAsync(r, ct); d = BuddyErrorDetail.Parse(body.RootElement); } catch (Exception ex) when (ex is UpstreamException or JsonException) { }
        if (d.RetryAfter == null && r.Headers.RetryAfter is { } h) d = d with { RetryAfter = h.Delta ?? (h.Date is { } dt ? dt - DateTimeOffset.UtcNow : null) };
        return Failure(p, (int)r.StatusCode, d.Code, refresh, d);
    }

    internal static UpstreamException Failure(BuddyProduct p, int status, int code = 0, bool refresh = false, BuddyErrorDetail? detail = null)
    {
        if (code == 12403) return new(502, p.Name + "上游拒绝客户端版本标识，请更新 EveProxy 后重试（上游代码 12403）。");
        if (code == ModelNotInPlan) return PlanRestricted(p);
        string orig = detail?.Message is { Length: > 0 } t ? "上游原文：" + t : "上游没有给出说明。";
        switch (code)
        {
            case RateLimited: return new BuddyUpstreamException(429, $"{p.Name}请求频率或每日额度已达上限（上游代码 6004）。{orig}", code, detail?.Message ?? "", detail?.ResetAt, detail?.RetryAfter);
            case ModelBusy: return new BuddyUpstreamException(429, $"{p.Name}当前模型繁忙（上游代码 14003），可稍后重试或换用其他模型。{orig}", code, detail?.Message ?? "", null, detail?.RetryAfter);
            case ChannelRejected: return new BuddyUpstreamException(400, $"{p.Name}渠道校验没有通过（上游代码 11128），本次未换号重试。{orig}", code, detail?.Message ?? "", null, null);
            case AccountRestricted when status == 403 || detail?.Restricted == true: return new BuddyUpstreamException(403, $"{p.Name}账号受限，需要向官方申诉（上游代码 11140）；该账号已停用，重新登录通常不能解除。{orig}", code, detail?.Message ?? "", null, null, restricted: true);
            // 11140 also carries content-review and provider rate-limit wording; those are not an account ban.
            case AccountRestricted: return new BuddyUpstreamException(status is >= 400 and < 500 ? status : 502, $"{p.Name}请求被上游拒绝（上游代码 11140），账号未停用。{orig}", code, detail?.Message ?? "", null, null);
        }
        int cls = status is >= 200 and < 300 && code is 401 or 403 or 429 ? code : status, mapped = refresh && cls is 401 or 403 ? 401 : cls is 400 or 401 or 402 or 403 or 422 or 426 or 429 ? cls : 502;
        string text = cls switch { 401 => "授权已失效，请重新登录。", 403 when refresh => "刷新授权被拒绝，请重新登录。", 403 => "账号、模型权限或请求被上游拒绝，请查看官方账号状态。", 402 or 429 => "积分不足或受到上游限流，请查看官方账号用量。", 400 or 422 => "请求参数或当前接入方式被上游拒绝。", 426 => "上游要求更新协议，请更新程序。", >= 300 and < 400 => "上游返回了重定向，已停止请求。", _ => $"上游请求失败（HTTP {status}）。" };
        return new(mapped, p.Name + text + (code == 0 ? "" : $"（上游代码 {code}）"));
    }
}

internal sealed record BuddyErrorDetail(int Code, string Message, DateTimeOffset? ResetAt, TimeSpan? RetryAfter, bool Restricted)
{
    internal static readonly BuddyErrorDetail Empty = new(0, "", null, null, false);
    // Reset wall clocks in the wording: "将在 2026-10-05 20:00:00 重置", "将于 … 重置", "reset at 2026-10-23 20:00:00 UTC+8".
    // Without a zone the time is Beijing time, as the upstream writes it.
    private static readonly Regex ResetText = new(@"(?:将[在于]|reset\s+at)\s*(\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}(?::\d{2})?)\s*(?:\(?\s*(UTC|GMT)\s*([+-]\d{1,2})(?::?(\d{2}))?\s*\)?)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly string[] RestrictedWords = ["request illegal", "account has been restricted", "unusual activity", "账号存在异常行为", "账号受限"];

    internal static BuddyErrorDetail Parse(JsonElement root, DateTimeOffset? now = null)
    {
        if (root.ValueKind != JsonValueKind.Object) return Empty;
        var clock = now ?? DateTimeOffset.UtcNow; var data = BuddyHttp.Data(root); var err = root.TryGetProperty("error", out var n) ? n : default;
        string msg = Text(root, "msg"); if (msg.Length == 0) msg = Text(root, "message"); if (msg.Length == 0) msg = err.ValueKind == JsonValueKind.String ? err.GetString()! : Text(err, "message");
        string disp = Clean(root.TryGetProperty("displayMsg", out var sh) ? Text(sh, "zh") : ""); msg = Clean(msg);
        if (disp.Length > 0 && !msg.Contains(disp, StringComparison.Ordinal)) msg = msg.Length == 0 ? disp : $"{msg}（{disp}）";
        // The reset time and the restriction wording are read from the whole text; only what is shown is shortened.
        DateTimeOffset? reset = Instant(root, "resetAt", clock) ?? Instant(root, "reset_at", clock) ?? Instant(data, "resetAt", clock) ?? Instant(data, "reset_at", clock) ?? Wording(msg, clock);
        TimeSpan? retry = Sec(root, "retry_after") ?? Sec(root, "retryAfter") ?? Sec(data, "retry_after") ?? Sec(data, "retryAfter");
        return new(BuddyHttp.FrameCode(root), Shorten(msg, 300), reset, retry, RestrictedWords.Any(w => msg.ToLowerInvariant().Contains(w, StringComparison.Ordinal)));
    }

    // Cuts at a character boundary, never between the halves of a surrogate pair.
    internal static string Shorten(string text, int max) => text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)] + "…";
    private static string Clean(string t) => new string(t.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
    // A reset in the past or more than eight days ahead is not trusted; the caller then uses its default.
    private static DateTimeOffset? Plausible(DateTimeOffset v, DateTimeOffset now) => v > now && v <= now.AddDays(8) ? v : null;
    private static DateTimeOffset? Instant(JsonElement s, string f, DateTimeOffset now) => TryParseBeijingDate(Text(s, f), out var dt) ? Plausible(dt, now) : null;
    private static TimeSpan? Sec(JsonElement s, string f) => double.TryParse(Text(s, f), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v is >= 0 and <= 86400 ? TimeSpan.FromSeconds(v) : null;

    private static DateTimeOffset? Wording(string message, DateTimeOffset now)
    {
        Match m; try { m = ResetText.Match(message); } catch (RegexMatchTimeoutException) { return null; }
        if (!m.Success) return null; var offset = TimeSpan.FromHours(8);
        if (m.Groups[3].Success && int.TryParse(m.Groups[3].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int h) && h is >= -14 and <= 14) offset = TimeSpan.FromMinutes(h * 60 + Math.Sign(h == 0 ? 1 : h) * (m.Groups[4].Success && int.TryParse(m.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int mm) && mm < 60 ? mm : 0));
        return TryParseBeijingDate(m.Groups[1].Value, out var dt, offset) ? Plausible(dt, now) : null;
    }
}
