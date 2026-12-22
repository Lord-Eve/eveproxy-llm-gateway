global using System.Buffers;
global using System.Globalization;
global using System.Net;
global using System.Net.Http.Headers;
global using System.Runtime.CompilerServices;
global using System.Security.Cryptography;
global using System.Text;
global using System.Text.Encodings.Web;
global using System.Text.Json;
global using System.Text.Json.Nodes;
global using System.Text.RegularExpressions;
global using EveProxy.Core;
global using Microsoft.AspNetCore.Builder;
global using Microsoft.AspNetCore.Hosting;
global using Microsoft.AspNetCore.Http;
global using static EveProxy.Gateway.GatewayHttp;

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace EveProxy.Gateway;

public interface ILocalGateway : IAsyncDisposable
{
    bool IsRunning { get; }
    Task StartAsync(CancellationToken cancellation = default);
    JsonElement Status(string resource);
}

// Inner keeps the transport failure behind a "connection failed" answer, so a caller can tell a
// network that is not up yet from an upstream that answered with an error.
// ExitBlocked: the upstream refused the exit network (IP judged as VPN or region), not the account.
public class UpstreamException(int status, string message, bool exitBlocked = false, Exception? inner = null) : Exception(message, inner)
{
    public int Status { get; } = status;
    public bool ExitBlocked { get; } = exitBlocked;
}

public static class GatewayHttp
{
    internal const int MaxJsonBytes = 4 * 1024 * 1024;
    // Base64 images make bodies large: the default encoder would write each '+' of
    // base64 as \u002B; the upstream reads plain JSON, not HTML.
    internal static readonly JsonSerializerOptions UpstreamJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly JsonWriterOptions UpstreamWriter = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly MediaTypeHeaderValue JsonUtf8 = new("application/json") { CharSet = "utf-8" };
    internal static readonly MediaTypeWithQualityHeaderValue SseAccept = new("text/event-stream");
    private static readonly string[] WallFormats = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    public static HttpClient CreateClient(string proxyUrl, TimeSpan timeout, HttpMessageHandler? handler = null, long? maxResponseBufferBytes = null)
    {
        handler ??= new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, EnableMultipleHttp2Connections = true, PooledConnectionLifetime = TimeSpan.FromMinutes(10), UseProxy = proxyUrl.Length > 0, Proxy = proxyUrl.Length > 0 ? new WebProxy(proxyUrl) : null };
        var client = new HttpClient(handler) { Timeout = timeout };
        if (maxResponseBufferBytes is long maxBytes) client.MaxResponseContentBufferSize = maxBytes;
        return client;
    }

    // Automatic starts retry only what a network or local proxy coming up later can cure: a connection
    // that could not be made, or an exit network the upstream refused (DeepAI Code not_available while
    // the proxy is not up yet). Authorization, protocol, port and validation errors would fail the same
    // way again, and the DeepSeek engine exiting is left alone because repeated logins can trip account checks.
    // An HttpRequestException carrying a 4xx status (EnsureSuccessStatusCode) is an answer, not a transport failure.
    public static bool IsTransientStartFailure(Exception error) => error is UpstreamException { ExitBlocked: true } || (error is UpstreamException u ? u.InnerException : error) is HttpRequestException t && (t.StatusCode is null || (int)t.StatusCode >= 500);
    internal static ReadOnlyMemory<byte> SerializeJson(JsonObject body, int hint = 512) { var w = new ArrayBufferWriter<byte>(Math.Clamp(hint, 256, 32 * 1024 * 1024)); using (var j = new Utf8JsonWriter(w, UpstreamWriter)) body.WriteTo(j); return w.WrittenMemory; }
    internal static HttpContent JsonBody(ReadOnlyMemory<byte> payload) { var c = new ReadOnlyMemoryContent(payload); c.Headers.ContentType = JsonUtf8; return c; }
    // The protocol layer already asks for a stream; only another caller's request needs a copy.
    internal static JsonObject StreamBody(JsonObject req) { if (req["stream"] is JsonValue v && v.TryGetValue<bool>(out bool s) && s) return req; var b = (JsonObject)req.DeepClone(); b["stream"] = true; return b; }
    internal static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    internal static string ReqStr(JsonNode? n, string msg) => Str(n) ?? throw new ArgumentException(msg);
    internal static bool Prop(JsonElement e, string k, JsonValueKind kind, out JsonElement v) { if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out v) && v.ValueKind == kind) return true; v = default; return false; }
    internal static string Text(JsonElement s, string f) => s.ValueKind == JsonValueKind.Object && s.TryGetProperty(f, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "" : "";
    internal static int? PositiveInt(JsonElement e, string f) => Prop(e, f, JsonValueKind.Number, out var v) && v.TryGetInt32(out int n) && n > 0 ? n : null;
    internal static bool ValidModelId(string id) => id.Length is > 0 and <= 160 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');
    internal static bool IsAsciiToken(string v, int min, int max) => v.Length >= min && v.Length <= max && v.All(c => c is >= '!' and <= '~');
    internal static void Arg([DoesNotReturnIf(false)] bool ok, string msg) { if (!ok) throw new ArgumentException(msg); }

    internal static async Task<byte[]> ReadBytesAsync(HttpResponseMessage resp, int maxBytes, string tooLarge, CancellationToken ct)
    {
        using var src = await resp.Content.ReadAsStreamAsync(ct); using var dst = new MemoryStream();
        byte[] buf = ArrayPool<byte>.Shared.Rent(8192);
        try { for (int r; (r = await src.ReadAsync(buf, ct)) > 0;) { if (dst.Length + r > maxBytes) throw new UpstreamException(502, tooLarge); dst.Write(buf, 0, r); } return dst.ToArray(); }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage resp, string label, CancellationToken ct)
    {
        byte[] bytes = await ReadBytesAsync(resp, MaxJsonBytes, label + " 上游响应过大。", ct);
        try { return JsonDocument.Parse(bytes); } catch (JsonException) { throw new UpstreamException(502, label + " 上游返回了无效的 JSON。"); }
    }

    internal static JsonDocument ParseDoc(ReadOnlyMemory<byte> utf8, string error) { try { var d = JsonDocument.Parse(utf8); if (d.RootElement.ValueKind == JsonValueKind.Object) return d; d.Dispose(); } catch (Exception ex) when (ex is JsonException or InvalidOperationException) { } throw new UpstreamException(502, error); }

    // Date-only and unzoned upstream timestamps are Beijing wall-clock time; constructing
    // the offset explicitly keeps the computer's own zone out of it.
    internal static bool TryParseBeijingDate(string text, out DateTimeOffset value, TimeSpan? defaultOffset = null)
    {
        value = default; string s = text.Trim(); if (s.Length == 0) return false;
        if (long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long unix))
            try { value = unix is > 100_000_000_000 or < -100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(unix) : DateTimeOffset.FromUnixTimeSeconds(unix); return true; } catch (ArgumentOutOfRangeException) { return false; }
        if (s.EndsWith('Z') || s.EndsWith('z') || s.Length > 10 && (s.IndexOf('+', 10) >= 0 || s.IndexOf('-', 10) >= 0)) return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
        if (!DateTime.TryParseExact(s, WallFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wall)) return false;
        try { value = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), defaultOffset ?? TimeSpan.FromHours(8)); return true; } catch (ArgumentOutOfRangeException) { return false; }
    }
}

internal sealed class TokenGate<T>(Func<bool> isValid, Func<CancellationToken, Task<T>> refresh, Action<T> apply, Action<T>? persist, string saveError) where T : class
{
    private readonly SemaphoreSlim gate = new(1, 1); private T? unsaved;
    public async Task EnsureAsync(CancellationToken ct, bool force = false)
    {
        if (!force && unsaved == null && isValid()) return;
        await gate.WaitAsync(ct);
        try { if (unsaved != null) Save(unsaved); if (!force && isValid()) return; var next = await refresh(ct); apply(next); Save(next); }
        finally { gate.Release(); }
    }
    private void Save(T tokens) { unsaved = tokens; try { persist?.Invoke(tokens); unsaved = null; } catch { throw new UpstreamException(503, saveError); } }
}

// Only a single line or frame is capped. The whole stream is not: long reasoning arrives as many tiny
// deltas in large envelopes, and the gateway's request timeout already ends a stream that never stops.
internal struct SseDecoder(int maxBytes, string lineErr, string frameErr)
{
    private ArrayBufferWriter<byte>? line, data; private ReadOnlyMemory<byte> single; private bool clearData;
    public void Stash() { if (clearData) { data!.Clear(); clearData = false; } if (!single.IsEmpty) { (data ??= new(512)).Write(single.Span); single = default; } }

    public bool TryNext(ref int pos, int len, byte[] buf, bool eof, out ReadOnlyMemory<byte> payload, out bool done)
    {
        if (clearData) { data!.Clear(); clearData = false; }
        payload = default; done = false;
        while (pos < len)
        {
            var span = buf.AsSpan(pos, len - pos); int nl = span.IndexOf((byte)'\n');
            if (nl < 0) { if ((line?.WrittenCount ?? 0) + span.Length > maxBytes) throw new UpstreamException(502, lineErr); (line ??= new(512)).Write(span); pos = len; return false; }
            if (line == null || line.WrittenCount == 0)
            {
                int start = pos, segLen = nl; pos += nl + 1;
                if (segLen > 0 && buf[start + segLen - 1] == '\r') segLen--;
                if (segLen > maxBytes) throw new UpstreamException(502, lineErr);
                if (segLen == 0) { if (Emit(out payload, out done)) return true; continue; }
                if (!buf.AsSpan(start, segLen).StartsWith("data:"u8)) continue;
                int s = start + 5, sl = segLen - 5; while (sl > 0 && buf[s] is (byte)' ' or (byte)'\t') { s++; sl--; }
                if (single.IsEmpty && (data == null || data.WrittenCount == 0)) single = buf.AsMemory(s, sl); else Append(buf.AsSpan(s, sl));
            }
            else { if (line.WrittenCount + nl > maxBytes) throw new UpstreamException(502, lineErr); line.Write(span[..nl]); pos += nl + 1; var seg = TrimCr(line.WrittenSpan); if (seg.Length == 0) { line.Clear(); if (Emit(out payload, out done)) return true; } else { Feed(seg); line.Clear(); } }
        }
        if (!eof) return false;
        if (line is { WrittenCount: > 0 }) { var seg = TrimCr(line.WrittenSpan); if (seg.Length > 0) Feed(seg); line.Clear(); }
        return Emit(out payload, out done);
    }

    private ReadOnlySpan<byte> TrimCr(ReadOnlySpan<byte> s) { if (s.Length > 0 && s[^1] == '\r') s = s[..^1]; if (s.Length > maxBytes) throw new UpstreamException(502, lineErr); return s; }
    private void Feed(ReadOnlySpan<byte> seg) { if (!seg.StartsWith("data:"u8)) return; var s = seg[5..]; while (s.Length > 0 && s[0] is (byte)' ' or (byte)'\t') s = s[1..]; Append(s); }
    private void Append(ReadOnlySpan<byte> s) { var d = data ??= new(512); if (!single.IsEmpty) { d.Write(single.Span); single = default; } if (d.WrittenCount > 0) d.Write([(byte)'\n']); if (d.WrittenCount + s.Length > maxBytes) throw new UpstreamException(502, frameErr); d.Write(s); }
    private bool Emit(out ReadOnlyMemory<byte> payload, out bool done) { if (!single.IsEmpty) { payload = single; single = default; } else if (data is { WrittenCount: > 0 }) { payload = data.WrittenMemory; clearData = true; } else { payload = default; done = false; return false; } if (payload.Span.SequenceEqual("[DONE]"u8)) { payload = default; done = true; return true; } if (!System.Text.Unicode.Utf8.IsValid(payload.Span)) payload = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(payload.Span)); done = false; return true; }
}

internal static class GatewaySse
{
    public static async Task ReadLoopAsync(Stream stream, int maxBytes, string lineErr, string frameErr, Func<ReadOnlyMemory<byte>, bool, bool> onFrame, Func<ValueTask>? flush, CancellationToken ct)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(16384); var dec = new SseDecoder(maxBytes, lineErr, frameErr);
        try { while (true) { dec.Stash(); int len = await stream.ReadAsync(rented, ct), pos = 0; bool eof = len == 0; while (dec.TryNext(ref pos, len, rented, eof, out var p, out bool d)) if (!onFrame(p, d)) return; if (flush != null) await flush(); if (eof) return; } }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    public static async IAsyncEnumerable<(ReadOnlyMemory<byte> Payload, bool Done)> ReadFramesAsync(Stream stream, int maxBytes, string lineErr, string frameErr, [EnumeratorCancellation] CancellationToken ct, Func<Stream, Memory<byte>, ValueTask<int>>? reader = null)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(16384); var dec = new SseDecoder(maxBytes, lineErr, frameErr);
        try { while (true) { dec.Stash(); int len = reader != null ? await reader(stream, rented) : await stream.ReadAsync(rented, ct), pos = 0; bool eof = len == 0; while (dec.TryNext(ref pos, len, rented, eof, out var p, out bool d)) { yield return (p, d); if (d) yield break; } if (eof) yield break; } }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    public static JsonObject ParseObject(ReadOnlySpan<byte> utf8, string error) { try { return JsonNode.Parse(utf8) as JsonObject ?? throw new JsonException(); } catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw new UpstreamException(502, error); } }

    public static async IAsyncEnumerable<JsonObject> ReadChatObjectsAsync(HttpResponseMessage resp, string label, string displayName, Action<JsonElement> checkFrame, [EnumeratorCancellation] CancellationToken ct)
    {
        using var stream = await resp.Content.ReadAsStreamAsync(ct); bool finished = false, done = false;
        await foreach (var (payload, isDone) in ReadFramesAsync(stream, MaxJsonBytes, label + " 单行对话数据过大。", label + " 对话数据帧过大。", ct))
        {
            if (isDone) { done = true; break; }
            using var doc = ParseDoc(payload, label + " 返回了无效的对话数据帧。"); checkFrame(doc.RootElement);
            if (Prop(doc.RootElement, "choices", JsonValueKind.Array, out var ch) && ch.EnumerateArray().Any(c => Text(c, "finish_reason").Length > 0)) finished = true;
            yield return ParseObject(payload.Span, label + " 返回了无效的对话数据帧。");
        }
        if (!finished || !done) throw new UpstreamException(502, displayName + "回复提前中断，未收到完整结束标记。");
    }

    public static async Task PumpChatAsync(HttpResponseMessage resp, string label, string displayName, bool checkCode, Action<JsonElement> checkFrame, OpenAiStreamResult result, Action<string, string> onDelta, Func<ValueTask>? flush, CancellationToken ct)
    {
        using var stream = await resp.Content.ReadAsStreamAsync(ct); bool finished = false, done = false;
        await ReadLoopAsync(stream, MaxJsonBytes, label + " 单行对话数据过大。", label + " 对话数据帧过大。", (payload, isDone) =>
        {
            if (isDone) { done = true; return false; }
            var span = payload.Span;
            if (span.IndexOf("\"error\""u8) >= 0 || checkCode && span.IndexOf("\"code\""u8) >= 0) { using var doc = ParseDoc(payload, label + " 返回了无效的对话数据帧。"); checkFrame(doc.RootElement); }
            var (dt, dr, fin) = result.Add(span); if (fin) finished = true; if (dt.Length > 0 || dr.Length > 0) onDelta(dt, dr); return true;
        }, flush, ct);
        if (!finished || !done) throw new UpstreamException(502, displayName + "回复提前中断，未收到完整结束标记。");
    }
}

internal static class GatewayHost
{
    public static WebApplication BuildLoopbackServer(int port, RequestDelegate handler, long maxRequestBodySize = 1024 * 1024)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        // Never log request bodies, auth headers, or upstream credentials.
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => { options.Listen(IPAddress.Loopback, port); options.AddServerHeader = false; options.Limits.MaxRequestBodySize = maxRequestBodySize; if (maxRequestBodySize > 0) { options.Limits.MaxConcurrentConnections = 32; options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10); } });
        var app = builder.Build(); app.Run(handler); return app;
    }

    public static async Task StopServerAsync(WebApplication? app, int timeoutSeconds = 5) { if (app == null) return; using var t = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)); try { await app.StopAsync(t.Token); } finally { await app.DisposeAsync(); } }

    public static bool IsAuthorizedBearer(HttpContext context, string apiKey)
    {
        string raw = context.Request.Headers.Authorization.ToString();
        int sMax = Encoding.UTF8.GetMaxByteCount(raw.Length), eMax = 7 + Encoding.UTF8.GetMaxByteCount(apiKey.Length);
        Span<byte> sBuf = sMax <= 512 ? stackalloc byte[sMax] : new byte[sMax], eBuf = eMax <= 512 ? stackalloc byte[eMax] : new byte[eMax];
        ReadOnlySpan<byte> supplied = sBuf[..Encoding.UTF8.GetBytes(raw, sBuf)]; "Bearer "u8.CopyTo(eBuf);
        ReadOnlySpan<byte> expected = eBuf[..(7 + Encoding.UTF8.GetBytes(apiKey, eBuf[7..]))];
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    public static async Task<bool> CheckLocalAccessAsync(HttpContext context, string apiKey, bool ready, string notReadyMessage, string errorType, CancellationToken cancellation)
    {
        if (!IsAuthorizedBearer(context, apiKey)) { await OpenAiSse.WriteErrorAsync(context, 401, errorType, "本地 API Key 无效。", cancellation); return false; }
        if (context.Request.Headers.ContainsKey("Origin")) { await OpenAiSse.WriteErrorAsync(context, 403, errorType, "不允许网页跨源访问本地 API。", cancellation); return false; }
        if (!ready) { await OpenAiSse.WriteErrorAsync(context, 503, errorType, notReadyMessage, cancellation); return false; }
        return true;
    }

    public static async Task<(bool Handled, bool Responses)> TryRouteAsync(HttpContext ctx, byte[] modelsJson, bool allowResponses, string errType, CancellationToken ct)
    {
        if (ctx.Request.Method == "GET" && ctx.Request.Path == "/v1/models") { ctx.Response.ContentType = "application/json; charset=utf-8"; ctx.Response.ContentLength = modelsJson.Length; await ctx.Response.BodyWriter.WriteAsync(modelsJson, ct); return (true, false); }
        bool responses = allowResponses && ctx.Request.Path == "/v1/responses";
        if (ctx.Request.Method != "POST" || !responses && ctx.Request.Path != "/v1/chat/completions") { await OpenAiSse.WriteErrorAsync(ctx, 404, errType, "不支持的接口。", ct); return (true, false); }
        return (false, responses);
    }

    public static bool TryConsumeHourlyQuota(Queue<DateTimeOffset> requests, int hourlyQuota) { var cutoff = DateTimeOffset.UtcNow.AddHours(-1); while (requests.TryPeek(out var old) && old <= cutoff) requests.Dequeue(); if (requests.Count >= hourlyQuota) return false; requests.Enqueue(DateTimeOffset.UtcNow); return true; }
    public static void ValidateTimeouts(TimeSpan req, TimeSpan queue) { if (req <= TimeSpan.Zero || req.TotalMilliseconds > uint.MaxValue - 1 || queue <= TimeSpan.Zero || queue.TotalMilliseconds > uint.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(req), "请求和排队超时必须为有效的正时间。"); }
    public static int MapStatus(Exception ex) => ex switch { UpstreamException u => u.Status, BadHttpRequestException b => b.StatusCode, JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException => 400, OperationCanceledException => 504, _ => 502 };
    public static string ErrorMessage(Exception ex, string label, bool acquired, string? timeoutMsg = null, string? netErr = null) => ex switch { UpstreamException or ArgumentException => ex.Message, OperationCanceledException => timeoutMsg ?? (acquired ? $"{label} 上游请求超时。" : $"{label} 排队或读取请求超时。"), JsonException or InvalidOperationException or KeyNotFoundException or FormatException => "请求字段或 JSON 格式无效。", BadHttpRequestException => $"请求体无效或超过 {GatewayImages.MaxRequestBytes / 1024 / 1024} MB。", _ => netErr ?? $"{label} 连接失败，请检查网络。" };
    public static async Task WriteSafeErrorAsync(HttpContext ctx, string errorType, int status, string message) { try { await OpenAiSse.WriteErrorAsync(ctx, status, errorType, message, ctx.RequestAborted); } catch (Exception f) when (f is IOException or OperationCanceledException) { } }
    public static JsonElement FormatStatus(string resource, int total, int success, int failed, int idle, int busy, int error, int invalid, int blocked = 0) => resource switch { "stats" => JsonSerializer.SerializeToElement(new { total_requests = total, success_requests = success, failed_requests = failed }), "status" => JsonSerializer.SerializeToElement(new { idle, busy, error, invalid, blocked }), _ => throw new ArgumentException("不支持的状态资源。") };
    // state: 0 idle, 1 busy, 2 error, 3 invalid credentials, 4 exit network refused upstream.
    public static JsonElement FormatSingleSlotStatus(string resource, int total, int success, int failed, int state) => FormatStatus(resource, total, success, failed, state == 0 ? 1 : 0, state == 1 ? 1 : 0, state == 2 ? 1 : 0, state == 3 ? 1 : 0, state == 4 ? 1 : 0);
}
