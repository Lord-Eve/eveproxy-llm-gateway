using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EveProxy.Gateway;

public interface ILocalGateway : IAsyncDisposable
{
    bool IsRunning { get; }
    Task StartAsync(CancellationToken cancellation = default);
    JsonElement Status(string resource);
}

public static class GatewayHttp
{
    public static HttpClient CreateClient(string proxyUrl, TimeSpan timeout, HttpMessageHandler? handler = null, long? maxResponseBufferBytes = null)
    {
        handler ??= new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = proxyUrl.Length > 0,
            Proxy = proxyUrl.Length > 0 ? new WebProxy(proxyUrl) : null
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        if (maxResponseBufferBytes is long maxBytes) client.MaxResponseContentBufferSize = maxBytes;
        return client;
    }

    // Automatic starts retry only what a network or local proxy coming up later can cure: a connection
    // that could not be made, or an exit network the upstream refused (DeepAI Code not_available while
    // the proxy is not up yet). Authorization, protocol, port and validation errors would fail the same
    // way again, and the DeepSeek engine exiting is left alone because repeated logins can trip account checks.
    // An HttpRequestException carrying a 4xx status (EnsureSuccessStatusCode) is an answer, not a transport failure.
    public static bool IsTransientStartFailure(Exception error) => error switch
    {
        UpstreamException { ExitBlocked: true } => true,
        UpstreamException upstream => upstream.InnerException is HttpRequestException transport && IsTransport(transport),
        HttpRequestException transport => IsTransport(transport),
        _ => false
    };

    private static bool IsTransport(HttpRequestException error) => error.StatusCode is null || (int)error.StatusCode >= 500;
}

internal static class GatewayHost
{
    public static WebApplication BuildLoopbackServer(int port, RequestDelegate handler, long maxRequestBodySize = 1024 * 1024)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders(); // Never log request bodies, auth headers, or upstream credentials.
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = maxRequestBodySize;
            if (maxRequestBodySize > 0)
            {
                options.Limits.MaxConcurrentConnections = 32;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            }
        });
        var app = builder.Build();
        app.Run(handler);
        return app;
    }

    public static async Task StopServerAsync(WebApplication? app, int timeoutSeconds = 5)
    {
        if (app == null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try { await app.StopAsync(timeout.Token); }
        finally { await app.DisposeAsync(); }
    }

    public static bool IsAuthorizedBearer(HttpContext context, string apiKey)
    {
        byte[] supplied = Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString());
        byte[] expected = Encoding.UTF8.GetBytes("Bearer " + apiKey);
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    public static async Task<bool> CheckLocalAccessAsync(HttpContext context, string apiKey, bool ready, string notReadyMessage, string errorType, CancellationToken cancellation)
    {
        if (!IsAuthorizedBearer(context, apiKey))
        {
            await OpenAiSse.WriteErrorAsync(context, 401, errorType, "本地 API Key 无效。", cancellation);
            return false;
        }
        if (context.Request.Headers.ContainsKey("Origin"))
        {
            await OpenAiSse.WriteErrorAsync(context, 403, errorType, "不允许网页跨源访问本地 API。", cancellation);
            return false;
        }
        if (!ready)
        {
            await OpenAiSse.WriteErrorAsync(context, 503, errorType, notReadyMessage, cancellation);
            return false;
        }
        return true;
    }

    public static bool TryConsumeHourlyQuota(Queue<DateTimeOffset> requests, int hourlyQuota)
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        while (requests.TryPeek(out var old) && old <= cutoff) requests.Dequeue();
        if (requests.Count >= hourlyQuota) return false;
        requests.Enqueue(DateTimeOffset.UtcNow);
        return true;
    }

    public static JsonElement FormatStatus(string resource, int total, int success, int failed, int idle, int busy, int error, int invalid, int blocked = 0) => resource switch
    {
        "stats" => JsonSerializer.SerializeToElement(new { total_requests = total, success_requests = success, failed_requests = failed }),
        "status" => JsonSerializer.SerializeToElement(new { idle, busy, error, invalid, blocked }),
        _ => throw new ArgumentException("不支持的状态资源。")
    };

    // state: 0 idle, 1 busy, 2 error, 3 invalid credentials, 4 exit network refused upstream.
    public static JsonElement FormatSingleSlotStatus(string resource, int total, int success, int failed, int state) =>
        FormatStatus(resource, total, success, failed, state == 0 ? 1 : 0, state == 1 ? 1 : 0, state == 2 ? 1 : 0, state == 3 ? 1 : 0, state == 4 ? 1 : 0);
}
