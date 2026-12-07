using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace EveProxy.Gateway;

internal static class LoopbackOAuth
{
    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static async Task<TResult> RunCallbackServerAsync<TResult>(
        int port,
        string callbackPath,
        string expectedState,
        string invalidCallbackMessage,
        string successMessage,
        Action onError,
        Func<string, bool> tryAcceptCode,
        Func<int, Task<TResult>> afterBound,
        CancellationToken cancellation)
    {
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedState);
        await using var app = GatewayHost.BuildLoopbackServer(port, async context =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
            byte[] supplied = Encoding.UTF8.GetBytes(context.Request.Query["state"].ToString());
            if (context.Request.Method != "GET" || context.Request.Path != callbackPath || supplied.Length != expectedBytes.Length || !CryptographicOperations.FixedTimeEquals(supplied, expectedBytes))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync(invalidCallbackMessage);
                return;
            }
            if (context.Request.Query.ContainsKey("error")) onError();
            else if (!tryAcceptCode(context.Request.Query["code"].ToString()))
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync("Missing authorization code.");
                return;
            }
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(successMessage);
        }, maxRequestBodySize: 0);

        await app.StartAsync(cancellation);
        try
        {
            int boundPort = port > 0 ? port : new Uri(app.Urls.First()).Port;
            return await afterBound(boundPort);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(stop.Token);
        }
    }
}
