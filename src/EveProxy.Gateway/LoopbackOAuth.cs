namespace EveProxy.Gateway;

public abstract class OAuthCodeInput : IDisposable
{
    private readonly TaskCompletionSource<string> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenRegistration cancellation;
    protected OAuthCodeInput(CancellationToken token) => cancellation = token.Register(() => completion.TrySetCanceled(token));
    internal Task<string> Code => completion.Task;
    public bool CanSubmit => !completion.Task.IsCompleted;
    protected bool TryComplete(string code) => completion.TrySetResult(code);
    internal void Fail(string message) => completion.TrySetException(new UpstreamException(401, message));
    public void Dispose() { completion.TrySetCanceled(); cancellation.Dispose(); }
}

internal static class LoopbackOAuth
{
    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static async Task<TResult> RunCallbackServerAsync<TResult>(
        int port, string callbackPath, string expectedState, string invalidCallbackMessage, string successMessage,
        Action onError, Func<string, bool> tryAcceptCode, Func<int, Task<TResult>> afterBound, CancellationToken cancellation)
    {
        byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedState);
        await using var app = GatewayHost.BuildLoopbackServer(port, async context =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
            byte[] supplied = Encoding.UTF8.GetBytes(context.Request.Query["state"].ToString());
            if (context.Request.Method != "GET" || context.Request.Path != callbackPath || supplied.Length != expectedBytes.Length || !CryptographicOperations.FixedTimeEquals(supplied, expectedBytes))
            { context.Response.StatusCode = 400; await context.Response.WriteAsync(invalidCallbackMessage); return; }
            if (context.Request.Query.ContainsKey("error")) onError();
            else if (!tryAcceptCode(context.Request.Query["code"].ToString())) { context.Response.StatusCode = 400; await context.Response.WriteAsync("Missing authorization code."); return; }
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(successMessage);
        }, maxRequestBodySize: 0);
        await app.StartAsync(cancellation);
        try { return await afterBound(port > 0 ? port : new Uri(app.Urls.First()).Port); }
        finally { using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await app.StopAsync(stop.Token); }
    }
}
