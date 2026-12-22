using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EveProxy.Gateway;

// Protocol reference: 2951461586/DeepAICode2API (commit
// 7cf36e0d57aa281d5ed81254bdc85f64677763ec, MIT) and
// REALOIYO/dsh-deepai-connector (commit 6642f1e6fdc82e071ae80fab89f3c49fbb5b70e4, MIT). No upstream runtime or native helper is bundled.
public sealed record DeepAiProduct
{
    // Lane 9 matches DeepAI Code desktop 0.3.58 (2026-12-06); upstream answers 426 to lanes 7, 8 and 10.
    public const string DefaultEndpoint = "https://api.deepai.org", ModelBase = "/deepai_code", LaneVersion = "9", AppVersion = "0.3.58";
    // HeaderProof is registered for protocol documentation only; X-DeepAI-Code-Proof requires the
    // official desktop app's proprietary build key / helper and is deliberately omitted.
    public const string HeaderKey = "Api-Key", HeaderLane = "X-DeepAI-Code-Theos", HeaderInstance = "X-DeepAI-Code-Instance", HeaderMachine = "X-DeepAI-Code-Machine", HeaderProof = "X-DeepAI-Code-Proof";
    private string endpoint = "";
    private Uri chatUri = null!, respUri = null!;
    public string Endpoint
    {
        get => endpoint;
        init
        {
            endpoint = value; string s = (value ?? "").Trim().TrimEnd('/');
            Arg(Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.UserInfo.Length == 0 && !string.IsNullOrEmpty(u.Host), "DeepAI Code 上游地址无效。");
            NormalizedEndpoint = s; Host = u.Host; chatUri = new(s + ModelBase + "/chat/completions"); respUri = new(s + ModelBase + "/responses");
        }
    }
    public string NormalizedEndpoint { get; private set; } = "";
    public string Host { get; private set; } = "";
    public DeepAiProduct(string Endpoint = DefaultEndpoint) => this.Endpoint = Endpoint;

    public Uri ModelUrl(string path) => path == "/chat/completions" ? chatUri : path == "/responses" ? respUri : new(NormalizedEndpoint + ModelBase + path);

    internal HttpRequestMessage Request(HttpMethod method, string path, string? apiKey, string instanceId, string machineFingerprint, bool sse = false)
    {
        var r = new HttpRequestMessage(method, ModelUrl(path));
        // Match the official desktop server's Node fetch header shape.
        r.Headers.TryAddWithoutValidation("User-Agent", "node"); r.Headers.TryAddWithoutValidation("Accept", sse ? "text/event-stream" : "*/*");
        r.Headers.TryAddWithoutValidation("Accept-Language", "*"); r.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        r.Headers.TryAddWithoutValidation(HeaderLane, LaneVersion); r.Headers.TryAddWithoutValidation(HeaderInstance, instanceId);
        if (machineFingerprint.Length > 0) r.Headers.TryAddWithoutValidation(HeaderMachine, machineFingerprint);
        if (!string.IsNullOrEmpty(apiKey)) r.Headers.TryAddWithoutValidation(HeaderKey, apiKey);
        return r;
    }
}

public static class DeepAiMachine
{
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase) { "00000000-0000-0000-0000-000000000000", "ffffffff-ffff-ffff-ffff-ffffffffffff", "03000200-0400-0500-0006-000700080009" };
    private static readonly Lazy<Task<string>> Cached = new(() => Task.Run(DetectCoreAsync), LazyThreadSafetyMode.ExecutionAndPublication);
    public static string Fingerprint(string raw) { string n = (raw ?? "").Trim().ToLowerInvariant(); return n.Length == 0 || Placeholders.Contains(n) ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(n))).ToLowerInvariant(); }
    public static Task<string> DetectAsync(CancellationToken ct = default) => Cached.Value.WaitAsync(ct);

    private static async Task<string> DetectCoreAsync()
    {
        if (OperatingSystem.IsWindows()) { string? id = ReadSmbios(); if (!string.IsNullOrWhiteSpace(id) && !Placeholders.Contains(id.Trim())) return Fingerprint(id); id = ReadMachineGuid(); return string.IsNullOrWhiteSpace(id) ? "" : Fingerprint(id); }
        if (OperatingSystem.IsLinux()) foreach (string p in new[] { "/sys/class/dmi/id/product_uuid", "/etc/machine-id" }) try { if (File.Exists(p) && (await File.ReadAllTextAsync(p)).Trim() is { Length: > 0 } raw && !Placeholders.Contains(raw)) return Fingerprint(raw); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (OperatingSystem.IsMacOS()) try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4)); using var p = Process.Start(new ProcessStartInfo("ioreg", "-rd1 -c IOPlatformExpertDevice") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }); if (p != null) { string s = await p.StandardOutput.ReadToEndAsync(cts.Token); await p.WaitForExitAsync(cts.Token); var m = Regex.Match(s, "\"IOPlatformUUID\"\\s*=\\s*\"([^\"]+)\""); if (p.ExitCode == 0 && m.Success) return Fingerprint(m.Groups[1].Value); } } catch { }
        return "";
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetSystemFirmwareTable(uint sig, uint id, byte[]? buf, uint size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegGetValueW(IntPtr hkey, string subKey, string val, uint flags, out uint type, char[]? data, ref uint size);
    // 0x52534D42 is 'RSMB'.
    private static string? ReadSmbios() { try { uint sz = GetSystemFirmwareTable(0x52534D42, 0, null, 0); if (sz is < 8 or > 16 * 1024 * 1024) return null; byte[] b = new byte[sz]; return GetSystemFirmwareTable(0x52534D42, 0, b, sz) == sz ? ParseSmbiosSystemUuid(b) : null; } catch { return null; } }
    private static string? ReadMachineGuid() { try { IntPtr hk = new(unchecked((int)0x80000002)); uint sz = 0; if (RegGetValueW(hk, @"SOFTWARE\Microsoft\Cryptography", "MachineGuid", 0x10002, out _, null, ref sz) != 0 || sz is 0 or > 4096) return null; char[] buf = new char[(sz + 1) / 2]; return RegGetValueW(hk, @"SOFTWARE\Microsoft\Cryptography", "MachineGuid", 0x10002, out _, buf, ref sz) == 0 ? new string(buf, 0, (int)Math.Min(buf.Length, sz / 2)).TrimEnd('\0').Trim() : null; } catch { return null; } }

    public static string? ParseSmbiosSystemUuid(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8) return null;
        bool be = raw[1] < 2 || raw[1] == 2 && raw[2] < 6; int end = (int)Math.Min((long)raw.Length, 8L + BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4, 4)));
        for (int pos = 8; pos + 4 <= end;)
        {
            byte type = raw[pos], len = raw[pos + 1]; if (len < 4 || pos + len > end) break;
            if (type == 1 && len >= 24) return new Guid(raw.Slice(pos + 8, 16), be).ToString("D");
            if (type == 127) break;
            int next = pos + len; while (next + 1 < end && (raw[next] != 0 || raw[next + 1] != 0)) next++;
            if (next + 1 >= end) break; pos = next + 2;
        }
        return null;
    }
}

public sealed record DeepAiCredentials(string ApiKey, string Username, bool IsPro) { public void Apply(Account a) { a.AccessToken = ApiKey; a.Login = Username; a.RefreshToken = ""; a.TokenExpiresAt = 0; } }
// SupportsImages is null when the catalog entry has no input list; only an explicit list
// without "image" blocks images locally. Premier marks a paid model when no price is given.
public sealed record DeepAiModel(string Id, string Name, int? ContextWindow = null, int? MaxOutputTokens = null, string? Api = null, string? TheosPerRequest = null, bool SupportsReasoning = false, bool? SupportsImages = null, bool Premier = false) { public bool IsResponsesOnly => string.Equals(Api, "openai-responses", StringComparison.OrdinalIgnoreCase); public ModelCost Cost => ModelCosts.FromTheos(TheosPerRequest, Premier); public bool IsFree => Cost == ModelCost.Free; public string? Tier => IsFree ? "免费" : !string.IsNullOrWhiteSpace(TheosPerRequest) ? $"{TheosPerRequest} Theos/次" : Premier ? "付费" : null; }
// /theos reports the lane the upstream currently serves; a different value (LaneDrift) means the
// next upstream raise may reject this build with 426.
public sealed record DeepAiBalance(decimal Balance, decimal Granted, string? RefreshAt, int? LaneVersion, DateTimeOffset CheckedAt) { public bool LaneDrift => LaneVersion is int l && l.ToString(CultureInfo.InvariantCulture) != DeepAiProduct.LaneVersion; }
internal sealed record DeepAiErrorDetails(UpstreamException Exception, string Code, bool BodyRejected);

internal static class DeepAiHttp
{
    internal static Task<JsonDocument> ReadJsonAsync(HttpResponseMessage r, CancellationToken ct) => GatewayHttp.ReadJsonAsync(r, "DeepAI Code", ct);

    internal static async Task<DeepAiErrorDetails> ReadErrorAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        string raw = "", code = "", msg = "";
        try { raw = Encoding.UTF8.GetString(await ReadBytesAsync(resp, MaxJsonBytes, "DeepAI Code 上游响应过大。", ct)); } catch (UpstreamException) { }
        try { using var doc = JsonDocument.Parse(raw); var r = doc.RootElement; if (Prop(r, "error", JsonValueKind.Object, out var err)) { code = Text(err, "code"); msg = Text(err, "message"); } if (code.Length == 0) code = Text(r, "code"); if (msg.Length == 0) msg = Text(r, "message"); } catch (JsonException) { }
        int st = (int)resp.StatusCode; string lower = (msg.Length > 0 ? msg : raw).ToLowerInvariant();
        // Besides the two known texts, a bare 400 invalid_request_error is also a body-shape rejection.
        bool rej = st == 400 && (lower.Contains("not one deepai code sends") || lower.Contains("cannot be accepted") || string.Equals(code.Trim(), "invalid_request_error", StringComparison.OrdinalIgnoreCase));
        return new(MapFailure(st, code, rej), code, rej);
    }

    internal static UpstreamException MapFailure(int status, string code, bool bodyRejected = false) => (status, (code ?? "").Trim().ToLowerInvariant()) switch
    {
        (426, _) or (_, "lane_version_unsupported") => new(426, $"DeepAI Code 上游已不再接受本程序的协议车道 {DeepAiProduct.LaneVersion}（426），请更新 EveProxy 后重试。"),
        // Exit-IP / VPN block is network-level, not a revoked API key; map to 403 so the
        // local gateway does not permanently mark the saved credential invalid.
        (_, "not_available") => new(403, "DeepAI Code 当前出口网络被上游判定为不可用或 VPN（not_available），账号本身未失效；请更换代理节点或出口后重试。", exitBlocked: true),
        (401, _) or (_, "auth_required" or "invalid_api_key") => new(401, "DeepAI Code 授权已失效或 Api-Key 无效，请重新登录或更新 Api-Key。"),
        (_, "email_unverified") => new(403, "DeepAI 账号邮箱尚未验证（email_unverified），请先完成官方邮箱验证。"),
        (_, "social_login_required") => new(403, "DeepAI Code 上游要求使用 Google 或 Apple 社交账号登录（social_login_required）。"),
        (_, "network_bound") => new(429, "当前网络出口的今日免费 Theos 额度已领完（network_bound），请等待刷新或改用免费模型。"),
        (_, "theos_exhausted" or "theos_insufficient") => new(402, "账号 Theos 额度已用完，请等待刷新或改用免费模型。"),
        (_, "pro_required") => new(403, "当前模型需要 DeepAI Pro 权限（pro_required），请改用免费模型。"),
        (_, "check_in_refused") => new(429, "DeepAI Code 今日额度状态查询次数已达上限（check_in_refused），请次日再试；对话不受影响。"),
        (_, "machine_required") => new(400, "DeepAI Code 计量模型要求本机设备指纹（machine_required），未能读取本机 UUID。"),
        (409, _) or (_, "session_busy") => new(429, "DeepAI Code 上游会话繁忙（session_busy），请稍后重试。"),
        _ when bodyRejected => new(400, "DeepAI Code 上游拒绝了当前请求体格式，请检查消息内容或模型选择。"),
        (>= 300 and < 400, _) => new(502, "DeepAI Code 上游返回了重定向，已停止请求；请检查 Api-Key 是否有效。"),
        (403, _) => new(403, "DeepAI Code 拒绝了当前账号或模型请求，请检查账号状态。"),
        (404, _) => new(404, "DeepAI Code 上游接口或模型不可用（HTTP 404）。"),
        (429, _) => new(429, "DeepAI Code 上游触发限流，请稍后重试。"),
        (400 or 402 or 422, _) => new(status, $"请求参数或内容被 DeepAI Code 上游拒绝（HTTP {status}）。"),
        _ => new(502, $"DeepAI Code 上游请求失败（HTTP {status}）。")
    };
}
