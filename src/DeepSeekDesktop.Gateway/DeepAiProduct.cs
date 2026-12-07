using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeepSeekDesktop.Core;

namespace DeepSeekDesktop.Gateway;

// Protocol reference: 2951461586/DeepAICode2API (commit
// 7cf36e0d57aa281d5ed81254bdc85f64677763ec, MIT) and
// REALOIYO/dsh-deepai-connector (commit 6642f1e6fdc82e071ae80fab89f3c49fbb5b70e4, MIT). No upstream runtime or native helper is bundled.
public sealed record DeepAiProduct(string Endpoint = DeepAiProduct.DefaultEndpoint)
{
    public const string DefaultEndpoint = "https://api.deepai.org";
    public const string ModelBase = "/deepai_code";
    // Lane 9 matches DeepAI Code desktop 0.3.58 (2026-12-06); upstream answers 426 to lanes 7, 8 and 10.
    public const string LaneVersion = "9";
    public const string AppVersion = "0.3.58";
    public const string HeaderKey = "Api-Key";
    public const string HeaderLane = "X-DeepAI-Code-Theos";
    public const string HeaderInstance = "X-DeepAI-Code-Instance";
    public const string HeaderMachine = "X-DeepAI-Code-Machine";
    // Registered for protocol documentation only; X-DeepAI-Code-Proof requires the
    // official desktop app's proprietary build key / helper and is deliberately omitted.
    public const string HeaderProof = "X-DeepAI-Code-Proof";

    public string NormalizedEndpoint { get; } = ValidateEndpoint(Endpoint);
    public string Host => new Uri(NormalizedEndpoint).Host;
    public Uri ModelUrl(string path) => new(NormalizedEndpoint + ModelBase + path);

    private static string ValidateEndpoint(string value)
    {
        string trimmed = (value ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("DeepAI Code 上游地址无效。");
        return trimmed;
    }

    internal HttpRequestMessage Request(HttpMethod method, string path, string? apiKey, string instanceId, string machineFingerprint)
    {
        var request = new HttpRequestMessage(method, ModelUrl(path));
        // Match the official desktop server's Node fetch header shape.
        request.Headers.TryAddWithoutValidation("User-Agent", "node");
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Accept-Language", "*");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        request.Headers.TryAddWithoutValidation(HeaderLane, LaneVersion);
        request.Headers.TryAddWithoutValidation(HeaderInstance, instanceId);
        if (machineFingerprint.Length > 0) request.Headers.TryAddWithoutValidation(HeaderMachine, machineFingerprint);
        if (!string.IsNullOrEmpty(apiKey)) request.Headers.TryAddWithoutValidation(HeaderKey, apiKey);
        return request;
    }
}

public static class DeepAiMachine
{
    private const uint RsmbSignature = 0x52534D42; // 'RSMB'
    private const uint RrfRtRegSz = 0x00000002;
    private const uint RrfSubkeyWow6464Key = 0x00010000;
    private static readonly IntPtr HkeyLocalMachine = new(unchecked((int)0x80000002));

    private static readonly HashSet<string> PlaceholderUuids = new(StringComparer.OrdinalIgnoreCase)
    {
        "00000000-0000-0000-0000-000000000000",
        "ffffffff-ffff-ffff-ffff-ffffffffffff",
        "03000200-0400-0500-0006-000700080009"
    };
    private static readonly Lazy<Task<string>> Cached = new(() => Task.Run(DetectCoreAsync), LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool IsPlaceholderUuid(string raw) => PlaceholderUuids.Contains((raw ?? "").Trim());

    public static string Fingerprint(string raw)
    {
        string normalized = (raw ?? "").Trim().ToLowerInvariant();
        if (normalized.Length == 0 || PlaceholderUuids.Contains(normalized)) return "";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public static Task<string> DetectAsync(CancellationToken cancellation = default) => Cached.Value.WaitAsync(cancellation);

    private static async Task<string> DetectCoreAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            string? smbios = ReadWindowsSmbiosUuid();
            if (!string.IsNullOrWhiteSpace(smbios) && !IsPlaceholderUuid(smbios)) return Fingerprint(smbios);
            string? machineGuid = ReadWindowsMachineGuid();
            return string.IsNullOrWhiteSpace(machineGuid) ? "" : Fingerprint(machineGuid);
        }
        if (OperatingSystem.IsLinux())
        {
            foreach (string path in new[] { "/sys/class/dmi/id/product_uuid", "/etc/machine-id" })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    string raw = (await File.ReadAllTextAsync(path)).Trim();
                    if (raw.Length > 0 && !IsPlaceholderUuid(raw)) return Fingerprint(raw);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return "";
        }
        if (OperatingSystem.IsMacOS())
        {
            string? output = await RunProcessAsync("ioreg", "-rd1 -c IOPlatformExpertDevice", TimeSpan.FromSeconds(4));
            if (!string.IsNullOrWhiteSpace(output))
            {
                var match = Regex.Match(output, "\"IOPlatformUUID\"\\s*=\\s*\"([^\"]+)\"");
                if (match.Success) return Fingerprint(match.Groups[1].Value);
            }
        }
        return "";
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint firmwareTableProviderSignature, uint firmwareTableId, byte[]? firmwareTableBuffer, uint bufferSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValueW(IntPtr hkey, string lpSubKey, string lpValue, uint dwFlags, out uint pdwType, char[]? pvData, ref uint pcbData);

    private static string? ReadWindowsSmbiosUuid()
    {
        try
        {
            uint size = GetSystemFirmwareTable(RsmbSignature, 0, null, 0);
            if (size is < 8 or > 16 * 1024 * 1024) return null;
            byte[] buffer = new byte[size];
            uint written = GetSystemFirmwareTable(RsmbSignature, 0, buffer, size);
            if (written != size) return null;
            return ParseSmbiosSystemUuid(buffer);
        }
        catch { return null; }
    }

    public static string? ParseSmbiosSystemUuid(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8) return null;
        byte major = raw[1], minor = raw[2];
        bool bigEndian = major < 2 || major == 2 && minor < 6;
        uint tableLength = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4, 4));
        int end = (int)Math.Min((long)raw.Length, 8L + tableLength);
        int pos = 8;
        while (pos + 4 <= end)
        {
            byte type = raw[pos];
            byte length = raw[pos + 1];
            if (length < 4 || pos + length > end) break;
            if (type == 1 && length >= 24)
                return new Guid(raw.Slice(pos + 8, 16), bigEndian).ToString("D");
            if (type == 127) break;
            int next = pos + length;
            while (next + 1 < end && (raw[next] != 0 || raw[next + 1] != 0)) next++;
            if (next + 1 >= end) break;
            pos = next + 2;
        }
        return null;
    }

    private static string? ReadWindowsMachineGuid()
    {
        try
        {
            uint size = 0;
            int status = RegGetValueW(HkeyLocalMachine, @"SOFTWARE\Microsoft\Cryptography", "MachineGuid", RrfRtRegSz | RrfSubkeyWow6464Key, out _, null, ref size);
            if (status != 0 || size is 0 or > 4096) return null;
            char[] buffer = new char[(size + 1) / 2];
            status = RegGetValueW(HkeyLocalMachine, @"SOFTWARE\Microsoft\Cryptography", "MachineGuid", RrfRtRegSz | RrfSubkeyWow6464Key, out _, buffer, ref size);
            if (status != 0) return null;
            int chars = (int)Math.Min(buffer.Length, size / 2);
            return new string(buffer, 0, chars).TrimEnd('\0').Trim();
        }
        catch { return null; }
    }

    private static async Task<string?> RunProcessAsync(string fileName, string arguments, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(fileName, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            if (!process.Start()) return null;
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await process.WaitForExitAsync(cts.Token);
                string stdout = await stdoutTask;
                _ = await stderrTask;
                return process.ExitCode == 0 ? stdout.Trim() : null;
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                return null;
            }
        }
        catch { return null; }
    }
}

public sealed record DeepAiCredentials(string ApiKey, string Username, bool IsPro)
{
    public void Apply(Account account)
    {
        account.AccessToken = ApiKey;
        account.Login = Username;
        account.RefreshToken = "";
        account.TokenExpiresAt = 0;
    }
}

// SupportsImages is null when the catalog entry has no input list; only an explicit list
// without "image" blocks images locally. Premier marks a paid model when no price is given.
public sealed record DeepAiModel(string Id, string Name, int? ContextWindow = null, int? MaxOutputTokens = null,
    string? Api = null, string? TheosPerRequest = null, bool SupportsReasoning = false, bool? SupportsImages = null, bool Premier = false)
{
    public bool IsResponsesOnly => string.Equals(Api, "openai-responses", StringComparison.OrdinalIgnoreCase);
    public bool IsFree => TheosPerRequest != null && decimal.TryParse(TheosPerRequest, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal cost) && cost == 0;
    public string? Tier => IsFree ? "免费" : !string.IsNullOrWhiteSpace(TheosPerRequest) ? $"{TheosPerRequest} Theos/次" : Premier ? "付费" : null;
}

public sealed record DeepAiBalance(decimal Balance, decimal Granted, string? RefreshAt, int? LaneVersion, DateTimeOffset CheckedAt)
{
    // /theos reports the lane the upstream currently serves; a different value means the
    // next upstream raise may reject this build with 426.
    public bool LaneDrift => LaneVersion is int lane && lane.ToString(CultureInfo.InvariantCulture) != DeepAiProduct.LaneVersion;
}

internal sealed record DeepAiErrorDetails(UpstreamException Exception, string Code, bool BodyRejected);

internal static class DeepAiHttp
{
    internal const int MaxJsonBytes = 4 * 1024 * 1024;

    internal static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        using var source = await response.Content.ReadAsStreamAsync(cancellation);
        using var target = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await source.ReadAsync(buffer, cancellation);
            if (read == 0) break;
            if (target.Length + read > MaxJsonBytes) throw new UpstreamException(502, "DeepAI Code 上游响应过大。");
            target.Write(buffer, 0, read);
        }
        return target.ToArray();
    }

    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        byte[] bytes = await ReadBytesAsync(response, cancellation);
        try { return JsonDocument.Parse(bytes); }
        catch (JsonException) { throw new UpstreamException(502, "DeepAI Code 上游返回了无效的 JSON。"); }
    }

    internal static string Text(JsonElement source, string field)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(field, out var value)) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
    }

    internal static async Task<DeepAiErrorDetails> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        string raw = "";
        try { raw = Encoding.UTF8.GetString(await ReadBytesAsync(response, cancellation)); }
        catch (UpstreamException) { }
        string code = "";
        string message = "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    code = Text(err, "code");
                    message = Text(err, "message");
                }
                if (code.Length == 0) code = Text(root, "code");
                if (message.Length == 0) message = Text(root, "message");
            }
        }
        catch (JsonException) { }
        int status = (int)response.StatusCode;
        string lower = (message.Length > 0 ? message : raw).ToLowerInvariant();
        // Besides the two known texts, a bare 400 invalid_request_error is also a body-shape rejection.
        bool bodyRejected = status == 400 && (lower.Contains("not one deepai code sends") || lower.Contains("cannot be accepted")
            || string.Equals(code.Trim(), "invalid_request_error", StringComparison.OrdinalIgnoreCase));
        return new(MapFailure(status, code, bodyRejected), code, bodyRejected);
    }

    internal static UpstreamException MapFailure(int status, string code, bool bodyRejected = false)
    {
        string normalized = (code ?? "").Trim().ToLowerInvariant();
        if (status == 426 || normalized == "lane_version_unsupported")
            return new(426, $"DeepAI Code 上游已不再接受本程序的协议车道 {DeepAiProduct.LaneVersion}（426），请更新 EveProxy 后重试。");
        if (normalized == "not_available")
            // Exit-IP / VPN block is network-level, not a revoked API key; map to 403 so the
            // local gateway does not permanently mark the saved credential invalid.
            return new(403, "DeepAI Code 当前出口网络被上游判定为不可用或 VPN（not_available），账号本身未失效；请更换代理节点或出口后重试。", exitBlocked: true);
        if (status == 401 || normalized is "auth_required" or "invalid_api_key")
            return new(401, "DeepAI Code 授权已失效或 Api-Key 无效，请重新登录或更新 Api-Key。");
        if (normalized == "email_unverified")
            return new(403, "DeepAI 账号邮箱尚未验证（email_unverified），请先完成官方邮箱验证。");
        if (normalized == "social_login_required")
            return new(403, "DeepAI Code 上游要求使用 Google 或 Apple 社交账号登录（social_login_required）。");
        if (normalized == "network_bound")
            return new(429, "当前网络出口的今日免费 Theos 额度已领完（network_bound），请等待刷新或改用免费模型。");
        if (normalized is "theos_exhausted" or "theos_insufficient")
            return new(402, "账号 Theos 额度已用完，请等待刷新或改用免费模型。");
        if (normalized == "pro_required")
            return new(403, "当前模型需要 DeepAI Pro 权限（pro_required），请改用免费模型。");
        if (normalized == "check_in_refused")
            return new(429, "DeepAI Code 今日额度状态查询次数已达上限（check_in_refused），请次日再试；对话不受影响。");
        if (normalized == "machine_required")
            return new(400, "DeepAI Code 计量模型要求本机设备指纹（machine_required），未能读取本机 UUID。");
        if (normalized == "session_busy" || status == 409)
            return new(429, "DeepAI Code 上游会话繁忙（session_busy），请稍后重试。");
        if (bodyRejected)
            return new(400, "DeepAI Code 上游拒绝了当前请求体格式，请检查消息内容或模型选择。");
        if (status is >= 300 and < 400)
            return new(502, "DeepAI Code 上游返回了重定向，已停止请求；请检查 Api-Key 是否有效。");
        if (status is 400 or 402 or 403 or 404 or 422 or 429)
            return new(status, status switch
            {
                403 => "DeepAI Code 拒绝了当前账号或模型请求，请检查账号状态。",
                404 => "DeepAI Code 上游接口或模型不可用（HTTP 404）。",
                429 => "DeepAI Code 上游触发限流，请稍后重试。",
                _ => $"请求参数或内容被 DeepAI Code 上游拒绝（HTTP {status}）。"
            });
        return new(502, $"DeepAI Code 上游请求失败（HTTP {status}）。");
    }
}
