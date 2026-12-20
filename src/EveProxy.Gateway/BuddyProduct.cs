using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveProxy.Core;

namespace EveProxy.Gateway;

// Protocol reference: iJetLi/deepseek-harness-codearts, commit
// 6fa74723d42ff605d1de349589c21a1ac4eb7ba2 (MIT). No upstream runtime is used.
public sealed record BuddyProduct(string Provider, string Name, string Endpoint, string Platform, string ProductCode)
{
    public const string ClientVersion = "1.5.4";
    // The official client versions these requests stand for. WorkBuddy's follows the newest entry of the official
    // international changelog (workbuddy.ai/docs/workbuddy/Changelog, read 2026-12-18); confirm against a capture of
    // the official client before a release, since the upstream answers 12403 to a UA it cannot parse.
    public const string CodeBuddyProtocolVersion = "1.106.1", WorkBuddyProtocolVersion = "5.12.5";
    public string Host => new Uri(Endpoint).Host;
    public string ProtocolVersion => Provider == Providers.CodeBuddy ? CodeBuddyProtocolVersion : WorkBuddyProtocolVersion;
    public string AttributionName => Provider == Providers.CodeBuddy ? "CodeBuddy" : "WorkBuddy";
    public string UserAgent(string? model = null)
    {
        if (Provider == Providers.CodeBuddy) return "CodeBuddyIDE/" + ProtocolVersion;
        bool domesticModel = model != null && new[] { "glm-", "hy", "kimi-", "minimax-" }.Any(prefix => model.StartsWith(prefix, StringComparison.Ordinal));
        string product = domesticModel ? "WorkBuddy" : "WorkBuddy AI";
        return $"WorkBuddy/{ProtocolVersion} {product}/{ProtocolVersion} CLI/{ProtocolVersion}";
    }
    public static BuddyProduct ForProvider(string provider) => provider switch
    {
        Providers.CodeBuddy => new(provider, "CodeBuddy（国内版）", "https://copilot.tencent.com", "ide", "codebuddy"),
        Providers.WorkBuddy => new(provider, "WorkBuddy（国际版）", "https://www.workbuddy.ai", "workbuddy-ai", "workbuddy"),
        _ => throw new ArgumentException("请选择 CodeBuddy 国内版或 WorkBuddy 国际版。")
    };

    public bool IsLoginHost(string host) => Providers.IsBuddyLoginHost(Provider, host);
    public bool IsCredentialDomain(string host) => Providers.IsBuddyCredentialDomain(Provider, host);

    internal HttpRequestMessage Request(HttpMethod method, string path, Account? account = null, bool control = true, string? model = null)
    {
        var request = new HttpRequestMessage(method, Endpoint + path);
        // The upstream parses these product/version identifiers (12403 if its UA
        // cannot be parsed). They describe protocol compatibility, not our app version.
        request.Headers.UserAgent.ParseAdd(UserAgent(control ? null : model));
        request.Headers.Add("X-Domain", Host);
        request.Headers.Add("X-Product-Code", ProductCode);
        request.Headers.Add("X-Product", control ? "SaaS" : AttributionName);
        if (!control)
        {
            request.Headers.Add("X-IDE-Name", AttributionName);
            request.Headers.Add("X-IDE-Type", AttributionName);
            request.Headers.Add("X-IDE-Version", ProtocolVersion);
        }
        if (account != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
            if (account.BuddyEnterpriseId.Length > 0)
            {
                request.Headers.Add("X-Enterprise-Id", account.BuddyEnterpriseId);
                request.Headers.Add("X-Tenant-Id", account.BuddyEnterpriseId);
            }
        }
        return request;
    }
}

public sealed record BuddyTokens(string AccessToken, string RefreshToken, long ExpiresAt, string UserId,
    string Domain, string EnterpriseId, string AccountType, long RefreshExpiresAt)
{
    public void Apply(Account account)
    {
        account.AccessToken = AccessToken;
        account.RefreshToken = RefreshToken;
        account.TokenExpiresAt = ExpiresAt;
        account.BuddyUserId = UserId;
        account.BuddyDomain = Domain;
        account.BuddyEnterpriseId = EnterpriseId;
        account.BuddyAccountType = AccountType;
        account.BuddyRefreshExpiresAt = RefreshExpiresAt;
    }
}

// SupportsImages is null when the catalog does not say; only an explicit false blocks images locally.
public sealed record BuddyModel(string Id, string Name, int? MaxInputTokens = null, int? MaxOutputTokens = null,
    bool? SupportsImages = null, string[]? ReasoningEfforts = null, string? DefaultReasoningEffort = null, string? Tier = null)
{
    public ModelCost Cost => ModelCosts.FromBuddyTier(Tier);
}

public sealed record BuddyBalance(decimal Credits, int ActivePackages, DateTimeOffset CheckedAt);

internal static class BuddyHttp
{
    internal const int MaxJsonBytes = 4 * 1024 * 1024;
    // "model [X] is not allowed for user type [...]": the account's plan, not the request shape.
    internal const int ModelNotInPlan = 11158;

    internal static UpstreamException PlanRestricted(BuddyProduct product) => new(403, product.Name + "当前账号套餐不能使用该模型（上游代码 11158）。请改用账号有权限的模型；模型列表中标为 Pro Only 等层级的模型通常需要付费账号，免费账号可用 DeepSeek、GLM、Kimi、混元等。");

    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        using var source = await response.Content.ReadAsStreamAsync(cancellation);
        using var target = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await source.ReadAsync(buffer, cancellation);
            if (read == 0) break;
            if (target.Length + read > MaxJsonBytes) throw new UpstreamException(502, "Buddy 上游响应过大。");
            target.Write(buffer, 0, read);
        }
        try { return JsonDocument.Parse(target.ToArray()); }
        catch (JsonException) { throw new UpstreamException(502, "Buddy 上游返回了无效的 JSON。"); }
    }

    internal static string Text(JsonElement source, string field)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(field, out var value)) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
    }

    // A stream frame's business code, as a number or a string, at the top or inside "error".
    internal static int FrameCode(System.Text.Json.Nodes.JsonObject frame)
    {
        static int Read(System.Text.Json.Nodes.JsonNode? node) => node is System.Text.Json.Nodes.JsonValue value
            ? value.TryGetValue<int>(out int number) ? number : value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0
            : 0;
        int code = Read(frame["code"]);
        return code != 0 ? code : frame["error"] is System.Text.Json.Nodes.JsonObject error ? Read(error["code"]) : 0;
    }

    internal static int Code(JsonElement source)
    {
        string value = Text(source, "code");
        return int.TryParse(value, out int code) ? code : 0;
    }

    internal static JsonElement Data(JsonElement root) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data : default;

    internal static async Task<UpstreamException> ErrorAsync(BuddyProduct product, HttpResponseMessage response, CancellationToken cancellation, bool refresh = false)
    {
        var detail = BuddyErrorDetail.Empty;
        try { using var body = await ReadJsonAsync(response, cancellation); detail = BuddyErrorDetail.Parse(body.RootElement); }
        catch (UpstreamException) { } // An HTML error page must retain its HTTP status.
        catch (JsonException) { }
        if (detail.RetryAfter == null && response.Headers.RetryAfter is { } header)
            detail = detail with { RetryAfter = header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null) };
        return Failure(product, (int)response.StatusCode, detail.Code, refresh, detail);
    }

    internal static string Field(string value, string label, bool required = false, int max = 1024)
    {
        if (value.Length > max || value.Any(c => c < 33 || c > 126) || required && value.Length == 0)
            throw new UpstreamException(502, $"Buddy 上游返回了无效的{label}。");
        return value;
    }

    // Upstream codes whose wording the gateway keeps and acts on (see docs/buddy.md).
    internal const int RateLimited = 6004, ModelBusy = 14003, AccountRestricted = 11140, ChannelRejected = 11128;

    internal static UpstreamException Failure(BuddyProduct product, int status, int code = 0, bool refresh = false, BuddyErrorDetail? detail = null)
    {
        if (code == 12403) return new UpstreamException(502, product.Name + "上游拒绝客户端版本标识，请更新 EveProxy 后重试（上游代码 12403）。");
        if (code == ModelNotInPlan) return PlanRestricted(product);
        string original = detail?.Message is { Length: > 0 } text ? "上游原文：" + text : "上游没有给出说明。";
        switch (code)
        {
            case RateLimited:
                return new BuddyUpstreamException(429, $"{product.Name}请求频率或每日额度已达上限（上游代码 6004）。{original}", code, detail?.Message ?? "", detail?.ResetAt, detail?.RetryAfter);
            case ModelBusy:
                return new BuddyUpstreamException(429, $"{product.Name}当前模型繁忙（上游代码 14003），可稍后重试或换用其他模型。{original}", code, detail?.Message ?? "", null, detail?.RetryAfter);
            case ChannelRejected:
                return new BuddyUpstreamException(400, $"{product.Name}渠道校验没有通过（上游代码 11128），本次未换号重试。{original}", code, detail?.Message ?? "", null, null);
            case AccountRestricted when status == 403 || detail?.Restricted == true:
                return new BuddyUpstreamException(403, $"{product.Name}账号受限，需要向官方申诉（上游代码 11140）；该账号已停用，重新登录通常不能解除。{original}", code, detail?.Message ?? "", null, null, restricted: true);
            case AccountRestricted:
                // 11140 also carries content-review and provider rate-limit wording; those are not an account ban.
                return new BuddyUpstreamException(status is >= 400 and < 500 ? status : 502, $"{product.Name}请求被上游拒绝（上游代码 11140），账号未停用。{original}", code, detail?.Message ?? "", null, null);
        }
        string suffix = code == 0 ? "" : $"（上游代码 {code}）";
        int classification = status is >= 200 and < 300 && code is 401 or 403 or 429 ? code : status;
        int mapped = classification is 400 or 402 or 403 or 422 or 426 or 429 ? classification : classification == 401 ? 401 : 502;
        string detailText = classification switch
        {
            401 => "授权已失效，请重新登录。",
            403 when refresh => "刷新授权被拒绝，请重新登录。",
            403 => "账号、模型权限或请求被上游拒绝，请查看官方账号状态。",
            402 or 429 => "积分不足或受到上游限流，请查看官方账号用量。",
            400 or 422 => "请求参数或当前接入方式被上游拒绝。",
            426 => "上游要求更新协议，请更新程序。",
            >= 300 and < 400 => "上游返回了重定向，已停止请求。",
            _ => $"上游请求失败（HTTP {status}）。"
        };
        if (refresh && classification is 401 or 403) mapped = 401;
        return new UpstreamException(mapped, product.Name + detailText + suffix);
    }
}

// A refusal whose upstream code the pool acts on: 6004 cools the account for the model, 14003 waits once,
// 11140 (restricted) disables the account and pauses the pool, 11128 is returned as it is.
public sealed class BuddyUpstreamException(int status, string message, int code, string upstreamMessage, DateTimeOffset? resetAt, TimeSpan? retryAfter, bool restricted = false)
    : UpstreamException(status, message)
{
    public int Code { get; } = code;
    public string UpstreamMessage { get; } = upstreamMessage;
    public DateTimeOffset? ResetAt { get; } = resetAt;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool Restricted { get; } = restricted;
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
        var clock = now ?? DateTimeOffset.UtcNow;
        var data = BuddyHttp.Data(root);
        var error = root.TryGetProperty("error", out var nested) ? nested : default;
        // The code may also sit inside an {"error": {...}} object, as a number or a string.
        int code = BuddyHttp.Code(root);
        if (code == 0) code = BuddyHttp.Code(error);
        string message = BuddyHttp.Text(root, "msg");
        if (message.Length == 0) message = BuddyHttp.Text(root, "message");
        if (message.Length == 0) message = error.ValueKind == JsonValueKind.String ? error.GetString()! : BuddyHttp.Text(error, "message");
        string display = root.TryGetProperty("displayMsg", out var shown) ? BuddyHttp.Text(shown, "zh") : "";
        message = Clean(message);
        display = Clean(display);
        if (display.Length > 0 && !message.Contains(display, StringComparison.Ordinal)) message = message.Length == 0 ? display : $"{message}（{display}）";

        // The reset time and the restriction wording are read from the whole text; only what is shown is shortened.
        DateTimeOffset? reset = Instant(root, "resetAt", clock) ?? Instant(root, "reset_at", clock) ?? Instant(data, "resetAt", clock) ?? Instant(data, "reset_at", clock) ?? Wording(message, clock);
        TimeSpan? retry = Seconds(root, "retry_after") ?? Seconds(root, "retryAfter") ?? Seconds(data, "retry_after") ?? Seconds(data, "retryAfter");
        string lower = message.ToLowerInvariant();
        bool restricted = RestrictedWords.Any(word => lower.Contains(word, StringComparison.Ordinal));
        return new(code, Shorten(message, 300), reset, retry, restricted);
    }

    // Cuts at a character boundary, never between the halves of a surrogate pair.
    internal static string Shorten(string text, int max)
    {
        if (text.Length <= max) return text;
        int end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..end] + "…";
    }

    private static string Clean(string text) => new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

    // A reset in the past or more than eight days ahead is not trusted; the caller then uses its default.
    private static DateTimeOffset? Plausible(DateTimeOffset value, DateTimeOffset now) => value > now && value <= now.AddDays(8) ? value : null;

    private static DateTimeOffset? Instant(JsonElement source, string field, DateTimeOffset now)
    {
        string text = BuddyHttp.Text(source, field);
        if (text.Length == 0) return null;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix))
        {
            try { return Plausible(unix > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix), now); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        string trimmed = text.Trim();
        // A time without a zone is Beijing time, as the upstream writes it; the computer's own zone plays no part.
        bool zoned = trimmed.EndsWith('Z') || trimmed.EndsWith('z') || trimmed.Length > 10 && (trimmed.IndexOf('+', 10) >= 0 || trimmed.IndexOf('-', 10) >= 0);
        if (zoned) return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? Plausible(parsed, now) : null;
        return BeijingWallClock(trimmed, now);
    }

    private static readonly string[] WallFormats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss.FFFFFFF"];

    private static DateTimeOffset? BeijingWallClock(string text, DateTimeOffset now, TimeSpan? offset = null)
    {
        if (!DateTime.TryParseExact(text, WallFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) return null;
        try { return Plausible(new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), offset ?? TimeSpan.FromHours(8)), now); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static DateTimeOffset? Wording(string message, DateTimeOffset now)
    {
        Match match;
        try { match = ResetText.Match(message); } catch (RegexMatchTimeoutException) { return null; }
        if (!match.Success) return null;
        var offset = TimeSpan.FromHours(8);
        if (match.Groups[3].Success && int.TryParse(match.Groups[3].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int hours) && hours is >= -14 and <= 14)
        {
            int minutes = match.Groups[4].Success && int.TryParse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int m) && m < 60 ? m : 0;
            offset = TimeSpan.FromMinutes(hours * 60 + Math.Sign(hours == 0 ? 1 : hours) * minutes);
        }
        return BeijingWallClock(match.Groups[1].Value, now, offset);
    }

    private static TimeSpan? Seconds(JsonElement source, string field)
    {
        string text = BuddyHttp.Text(source, field);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds is >= 0 and <= 86400 ? TimeSpan.FromSeconds(seconds) : null;
    }
}
