using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace EveProxy.Gateway;

public sealed class DeepAiLoginInput : IDisposable
{
    private readonly TaskCompletionSource<string> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenRegistration cancellation;
    private readonly string expectedState;
    internal DeepAiLoginInput(CancellationToken token, string expectedState = "")
    {
        this.expectedState = expectedState;
        cancellation = token.Register(() => completion.TrySetCanceled(token));
    }
    internal Task<string> Code => completion.Task;
    public bool CanSubmit => !completion.Task.IsCompleted;
    public bool SubmitCode(string raw)
    {
        string text = (raw ?? "").Trim();
        if (text.Length is 0 or > 8192) return false;
        if (text.Contains("://", StringComparison.Ordinal) || text.Contains('?') || text.Contains("code=", StringComparison.OrdinalIgnoreCase))
        {
            string query;
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") query = uri.Query;
            else if (text.IndexOf('?') is int qIndex and >= 0) query = text[qIndex..];
            else query = "?" + text.TrimStart('?');
            var parsed = QueryHelpers.ParseQuery(query);
            if (!parsed.TryGetValue("code", out var codeValues)) return false;
            if (parsed.TryGetValue("state", out var stateValues) && expectedState.Length > 0)
            {
                byte[] got = Encoding.UTF8.GetBytes(stateValues.ToString().Trim());
                byte[] expected = Encoding.UTF8.GetBytes(expectedState);
                if (got.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(got, expected)) return false;
            }
            text = codeValues.ToString().Trim();
        }
        return text.Length is > 0 and <= 4096 && text.All(c => c is >= '!' and <= '~') && completion.TrySetResult(text);
    }
    internal void Reject() => completion.TrySetException(new UpstreamException(401, "DeepAI Code 登录未获授权，请重试。"));
    public void Dispose() { completion.TrySetCanceled(); cancellation.Dispose(); }
}

// Browser OAuth + PKCE (RFC 8252 loopback callback) matching DeepAI Code 0.3.45-0.3.56.
public sealed class DeepAiOAuth(HttpClient http, DeepAiProduct? product = null, int callbackPort = 0, TimeSpan? retryBaseDelay = null)
{
    private static readonly Regex AccountIdPattern = new("^[1-9][0-9]{0,19}$", RegexOptions.CultureInvariant);
    private static readonly Regex LegacyAccountIdPattern = new("^[a-f0-9]{64}$", RegexOptions.CultureInvariant);
    private readonly DeepAiProduct product = product ?? new DeepAiProduct();
    private readonly TimeSpan retryBase = retryBaseDelay ?? TimeSpan.FromMilliseconds(500);

    public static string Challenge(string verifier) => LoopbackOAuth.Challenge(verifier);
    public static (string Verifier, string Challenge) NewPkce()
    {
        string verifier = LoopbackOAuth.Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Challenge(verifier));
    }

    public Uri SignInUrl(string state, int port, string challenge)
    {
        var query = new List<string>
        {
            "state=" + Uri.EscapeDataString(state),
            "port=" + port
        };
        if (!string.IsNullOrEmpty(challenge))
        {
            query.Add("code_challenge=" + Uri.EscapeDataString(challenge));
            query.Add("code_challenge_method=S256");
        }
        return new Uri(product.ModelUrl("/desktop_auth/").AbsoluteUri + "?" + string.Join('&', query));
    }

    public async Task<DeepAiCredentials> ExchangeAsync(string code, string verifier, CancellationToken cancellation)
    {
        code = (code ?? "").Trim();
        if (code.Length is 0 or > 4096 || code.Any(c => c < 33 || c > 126))
            throw new UpstreamException(400, "DeepAI Code 授权码格式无效。");
        var payload = new Dictionary<string, string> { ["code"] = code };
        bool usingV2 = !string.IsNullOrEmpty(verifier);
        if (usingV2) payload["code_verifier"] = verifier;
        string bodyText = JsonSerializer.Serialize(payload);

        int v2Attempts = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            string path = usingV2 ? "/desktop_auth/exchange/v2/" : "/desktop_auth/exchange/";
            using var request = new HttpRequestMessage(HttpMethod.Post, product.ModelUrl(path));
            request.Headers.TryAddWithoutValidation("User-Agent", "node");
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            request.Headers.TryAddWithoutValidation("Accept-Language", "*");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            request.Content = new StringContent(bodyText, Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            }
            catch (HttpRequestException ex)
            {
                if (usingV2 && v2Attempts < 2) { await WaitBackoffAsync(v2Attempts++, cancellation); continue; }
                throw new UpstreamException(502, "DeepAI Code 登录服务连接失败，请检查网络。", inner: ex);
            }
            using (response)
            {
                if (usingV2 && response.StatusCode == HttpStatusCode.NotFound)
                {
                    usingV2 = false;
                    continue;
                }
                if (usingV2 && v2Attempts < 2 && response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                {
                    await WaitBackoffAsync(v2Attempts++, cancellation);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw (await DeepAiHttp.ReadErrorAsync(response, cancellation)).Exception;
                using var json = await DeepAiHttp.ReadJsonAsync(response, cancellation);
                return ParseCredentials(json.RootElement);
            }
        }
    }

    private async Task WaitBackoffAsync(int attempt, CancellationToken cancellation)
    {
        if (retryBase <= TimeSpan.Zero) return;
        var delay = TimeSpan.FromMilliseconds(Math.Min(2000, retryBase.TotalMilliseconds * (attempt + 1)));
        await Task.Delay(delay, cancellation);
    }

    internal static DeepAiCredentials ParseCredentials(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new UpstreamException(502, "DeepAI Code 登录响应格式无效。");
        string apiKey = DeepAiHttp.Text(root, "api_key");
        if (apiKey.Length == 0) apiKey = DeepAiHttp.Text(root, "key");
        apiKey = apiKey.Trim();
        if (apiKey.Length is < 16 or > 512 || apiKey.Any(c => c < 33 || c > 126))
            throw new UpstreamException(502, "DeepAI Code 登录响应缺少有效的 Api-Key。");
        ValidateIdentity(root);
        string username = DeepAiHttp.Text(root, "username").Trim();
        if (username.Length > 254 || username.Any(char.IsControl)) username = "";
        bool isPro = root.TryGetProperty("is_pro", out var pro) && pro.ValueKind == JsonValueKind.True;
        return new(apiKey, username, isPro);
    }

    private static void ValidateIdentity(JsonElement root)
    {
        bool hasAccountId = root.TryGetProperty("account_id", out var accountIdNode) && accountIdNode.ValueKind != JsonValueKind.Null;
        if (hasAccountId)
        {
            if (accountIdNode.ValueKind != JsonValueKind.String || !AccountIdPattern.IsMatch(accountIdNode.GetString()!))
                throw new UpstreamException(502, "DeepAI Code 登录响应中的账号标识格式无效。");
        }
        if (root.TryGetProperty("legacy_account_ids", out var legacyNode) && legacyNode.ValueKind != JsonValueKind.Null)
        {
            if (!hasAccountId || legacyNode.ValueKind != JsonValueKind.Array || legacyNode.GetArrayLength() == 0)
                throw new UpstreamException(502, "DeepAI Code 登录响应中的历史账号标识无效。");
            foreach (var item in legacyNode.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !LegacyAccountIdPattern.IsMatch(item.GetString()!))
                    throw new UpstreamException(502, "DeepAI Code 登录响应中的历史账号标识包含非法项。");
            }
        }
    }

    public async Task<DeepAiCredentials> LoginAsync(Func<Uri, Task> openBrowser, CancellationToken cancellation, Action<DeepAiLoginInput>? codeReady = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        // DeepAI rejects short state values (< 64 hex) with 400 Invalid desktop sign-in request.
        string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var (verifier, challenge) = NewPkce();
        using var input = new DeepAiLoginInput(timeout.Token, state);

        return await LoopbackOAuth.RunCallbackServerAsync(
            callbackPort,
            "/auth-callback",
            state,
            "Invalid sign-in callback.",
            "DeepAI Code 登录回调已收到，请返回 EveProxy。此页面可关闭。",
            input.Reject,
            input.SubmitCode,
            async boundPort =>
            {
                var url = SignInUrl(state, boundPort, challenge);
                codeReady?.Invoke(input);
                await openBrowser(url);
                string code = await input.Code.WaitAsync(timeout.Token);
                return await ExchangeAsync(code, verifier, timeout.Token);
            },
            timeout.Token);
    }
}
