using System.Net.Http.Json;

namespace EveProxy.Gateway;

public sealed record ChatDelta(string Text, string Reasoning);
// One web turn. Conversation is "" for a new conversation and holds the upstream ID once known.
// A kept conversation is not deleted by the client; the caller owns its cleanup.
// Reply is the latest full text snapshot from upstream. Unlike the concatenated deltas it is not
// affected when the web page rewrites text it has already sent.
// DrewImage is set when the web model used its built-in image generation; Images holds the https URLs.
public sealed class QingyanTurn(string prompt, bool search, bool thinking, string conversation = "", bool keep = false)
{
    public string Prompt { get; } = prompt; public bool Search { get; } = search; public bool Thinking { get; } = thinking; public bool Keep { get; } = keep;
    public string Conversation { get; internal set; } = conversation; public string Reply { get; internal set; } = ""; public bool DrewImage { get; internal set; } public List<string> Images { get; } = [];
}

// Protocol reference: Lequait/dsh-glm-web a774779de6d06017ec606b82dde1e51f26e4e3fe (MIT).
// HTTP endpoints and payloads are implemented independently in C#; see THIRD-PARTY-NOTICES.md.
public sealed class QingyanClient(HttpClient http, Account account, Action<string, string>? rotated = null)
{
    private const string Origin = "https://chatglm.cn", Assistant = "65940acff94777010aa6b796";
    private static readonly Uri ReferrerUri = new(Origin + "/main/alltoolsdetail");
    private static readonly MediaTypeWithQualityHeaderValue JsonAccept = new("application/json");
    private static readonly (string K, string V)[] BaseHeaders = [("Origin", Origin), ("App-Name", "chatglm"), ("X-App-Fr", "browser_extension"), ("X-App-Platform", "pc"), ("X-App-Version", "0.0.1"), ("X-Lang", "zh"), ("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36")];
    private string access = ""; private DateTimeOffset expires; private (string Old, string Next)? unsaved;
    // Upstream waits; adjustable so checks do not have to wait the full time.
    internal static TimeSpan FirstFrameTimeout { get; set; } = TimeSpan.FromSeconds(45);
    internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public static (string Timestamp, string Sign) Sign(long milliseconds, string nonce)
    {
        var d = milliseconds.ToString(CultureInfo.InvariantCulture).ToCharArray(); d[^2] = (char)('0' + (d.Sum(c => c - '0') - (d[^2] - '0')) % 10);
        var ts = new string(d); return (ts, Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"{ts}-{nonce}-8a1317a7468aa3ad86e997d08f3f31cb"))).ToLowerInvariant());
    }

    private static HttpRequestMessage Request(string path, string token, object body, bool stream = false)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, Origin + path) { Content = JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token); req.Headers.Referrer = ReferrerUri;
        foreach (var (k, v) in BaseHeaders) req.Headers.TryAddWithoutValidation(k, v);
        string nonce = Guid.NewGuid().ToString("N"); var sign = Sign(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), nonce);
        req.Headers.TryAddWithoutValidation("X-Nonce", nonce); req.Headers.TryAddWithoutValidation("X-Timestamp", sign.Timestamp); req.Headers.TryAddWithoutValidation("X-Sign", sign.Sign);
        req.Headers.TryAddWithoutValidation("X-Device-Id", Guid.NewGuid().ToString("N")); req.Headers.TryAddWithoutValidation("X-Request-Id", Guid.NewGuid().ToString("N"));
        req.Headers.Accept.Add(stream ? SseAccept : JsonAccept); return req;
    }

    public async Task CheckAsync(CancellationToken cancellation)
    {
        if (unsaved is var (pendingOld, pendingNext)) SaveRotated(pendingOld, pendingNext);
        if (access.Length > 0 && expires > DateTimeOffset.UtcNow.AddMinutes(5)) return;
        using var req = Request("/chatglm/user-api/user/refresh", account.RefreshToken, new { });
        using var resp = await http.SendAsync(req, cancellation); CheckHttp(resp);
        using var json = await ReadObjectJsonAsync(resp, cancellation); var root = json.RootElement; CheckCode(root);
        if (!Prop(root, "result", JsonValueKind.Object, out var res) || !Prop(res, "access_token", JsonValueKind.String, out var val) || string.IsNullOrWhiteSpace(val.GetString())) throw new UpstreamException(502, "清言登录响应缺少访问令牌，可能是上游协议变化。");
        string? next = Prop(res, "refresh_token", JsonValueKind.String, out var r) ? r.GetString() : null;
        if (!string.IsNullOrEmpty(next) && next != account.RefreshToken) { if (next.Any(c => c < 33 || c > 126)) throw new UpstreamException(502, "清言返回了无效的登录凭据。"); string old = unsaved?.Old ?? account.RefreshToken; account.RefreshToken = next; SaveRotated(old, next); }
        access = val.GetString()!; if (access.Any(c => c < 33 || c > 126)) { access = ""; throw new UpstreamException(502, "清言返回了无效的访问令牌。"); }
        // Community-observed lifetime, not an official guarantee. Rejected tokens are invalidated.
        expires = DateTimeOffset.UtcNow.AddHours(2);
    }

    private void SaveRotated(string old, string next) { unsaved = (old, next); try { rotated?.Invoke(old, next); unsaved = null; } catch { throw new UpstreamException(503, "清言登录态已轮换，但本机保存失败。请停止服务并重新保存登录态。"); } }
    private static async ValueTask<T> GuardAsync<T>(Func<ValueTask<T>> action, CancellationToken outer, bool first) { try { return await action(); } catch (OperationCanceledException) when (!outer.IsCancellationRequested) { throw new UpstreamException(504, first ? $"清言 {FirstFrameTimeout.TotalSeconds:0} 秒内没有开始回复，网页端可能繁忙；已提前结束本次请求，避免之后回复过时的消息。" : $"清言回复中途停顿超过 {IdleTimeout.TotalSeconds:0} 秒，已结束本次请求。"); } }
    private static async Task<JsonDocument> ReadObjectJsonAsync(HttpResponseMessage resp, CancellationToken ct) { try { var d = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct); if (d.RootElement.ValueKind == JsonValueKind.Object) return d; d.Dispose(); } catch (JsonException) { } throw new UpstreamException(502, "清言返回了无效的登录响应，可能是上游协议变化。"); }

    private void CheckHttp(HttpResponseMessage resp)
    {
        int s = (int)resp.StatusCode;
        if (s is 401 or 403) { access = ""; throw new UpstreamException(401, "清言登录态失效或账号受限，请在浏览器确认账号状态并重新获取登录态。"); }
        if (s == 429) throw new UpstreamException(429, "清言请求受到限流，请稍后重试。");
        if (s is 502 or 503 or 504) throw new UpstreamException(502, $"清言网页端暂时繁忙或超时（HTTP {s}），请稍后再试。");
        if (!resp.IsSuccessStatusCode) throw new UpstreamException(502, $"清言上游返回 HTTP {s}，请检查网络或账号状态。");
    }

    private void CheckCode(JsonElement root)
    {
        var v = root.TryGetProperty("code", out var c) ? c : root.TryGetProperty("status", out var st) ? st : default;
        if (v.ValueKind == JsonValueKind.Undefined || !int.TryParse(v.ToString(), out int n) || n == 0) return;
        if (n is 401 or 403 or 1001 or 40102) { access = ""; throw new UpstreamException(401, "清言登录态已失效，请重新登录网页并更新登录态。"); }
        if (n == 429) throw new UpstreamException(429, "清言请求受到限流，请稍后重试。");
        throw new UpstreamException(502, $"清言拒绝请求（业务代码 {n}）。请检查网页账号状态或协议是否变化。");
    }

    public async IAsyncEnumerable<ChatDelta> ChatAsync(QingyanTurn turn, [EnumeratorCancellation] CancellationToken cancellation)
    {
        await CheckAsync(cancellation); string prompt = turn.Prompt;
        try
        {
            var meta = new Dictionary<string, object> { ["channel"] = "", ["draft_id"] = "", ["if_plus_model"] = true, ["input_question_type"] = "xxxx", ["is_networking"] = turn.Search, ["is_test"] = false, ["platform"] = "pc", ["quote_log_id"] = "", ["cogview"] = new { rm_label_watermark = false } };
            // chat_mode "zero" selects the web reasoning model, which answers noticeably later.
            if (turn.Thinking) meta["chat_mode"] = "zero";
            using var req = Request("/chatglm/backend-api/assistant/stream", access, new { assistant_id = Assistant, conversation_id = turn.Conversation, project_id = "", chat_type = "user_chat", messages = new[] { new { role = "user", content = new[] { new { type = "text", text = prompt } } } }, meta_data = meta }, true);
            // When the web service is overloaded it holds the request for about two minutes before a 504.
            // Give up earlier so the account is free again and the client does not answer stale messages.
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellation); watchdog.CancelAfter(FirstFrameTimeout); bool started = false;
            using var resp = await GuardAsync(() => new ValueTask<HttpResponseMessage>(http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, watchdog.Token)), cancellation, true);
            CheckHttp(resp);
            if (resp.Content.Headers.ContentType?.MediaType != "text/event-stream") { if (resp.Content.Headers.ContentType?.MediaType == "application/json") { using var err = await ReadObjectJsonAsync(resp, cancellation); CheckCode(err.RootElement); } throw new UpstreamException(502, "清言未返回事件流，可能需要重新登录或上游协议已经变化。"); }
            using var stream = await resp.Content.ReadAsStreamAsync(cancellation); string text = "", reasoning = ""; bool finished = false;
            await foreach (var (payload, isDone) in GatewaySse.ReadFramesAsync(stream, MaxJsonBytes, "清言返回的数据帧过大。", "清言返回的数据帧过大。", cancellation, async (s, buf) => { int n = await GuardAsync(() => s.ReadAsync(buf, watchdog.Token), cancellation, !started); if (n > 0) { started = true; watchdog.CancelAfter(IdleTimeout); } return n; }))
            {
                if (isDone) continue;
                using var frame = ParseDoc(payload, "清言返回了无效的数据帧，可能是上游协议变化。"); var root = frame.RootElement;
                if (Prop(root, "conversation_id", JsonValueKind.String, out var id) && id.GetString() is { Length: > 0 } cid) turn.Conversation = cid;
                CheckCode(root);
                if (root.TryGetProperty("error", out _) || root.TryGetProperty("status", out var fail) && fail.ToString() == "error") throw new UpstreamException(502, "清言中断了本次对话，请检查网页账号状态。");
                string next = Flatten(root, "text", prompt), nextR = Flatten(root, "think", prompt);
                if (next.Length > 0) turn.Reply = next; CollectImages(root, turn);
                string d = Delta(ref text, next), t = Delta(ref reasoning, nextR); if (d.Length > 0 || t.Length > 0) yield return new(d, t);
                if (finished = root.TryGetProperty("status", out var st) && st.ToString() == "finish") break;
            }
            if (!finished) throw new UpstreamException(502, "清言响应提前中断，未收到完成标记；本次请求未计为成功。");
            if (text.Length == 0) throw new UpstreamException(502, "清言返回了空回复，请在网页端检查账号状态。");
        }
        // Cleanup runs in the background so the reply is not held back by it.
        finally { if (!turn.Keep && turn.Conversation.Length > 0) _ = DeleteAsync(turn.Conversation); }
    }

    public async Task DeleteAsync(string conversation, int seconds = 10) { using var c = new CancellationTokenSource(TimeSpan.FromSeconds(seconds)); try { using var req = Request("/chatglm/backend-api/assistant/conversation/delete", access, new { assistant_id = Assistant, conversation_id = conversation }); using var _ = await http.SendAsync(req, c.Token); } catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { } }

    private static string Flatten(JsonElement frame, string type, string prompt)
    {
        if (!Prop(frame, "parts", JsonValueKind.Array, out var parts)) return "";
        var pieces = new List<string>(); int idx = -1;
        foreach (var part in parts.EnumerateArray())
        {
            idx++; if (part.TryGetProperty("role", out var r) && r.ToString() == "user" || !Prop(part, "content", JsonValueKind.Array, out var c)) continue;
            var sb = new StringBuilder(); foreach (var it in c.EnumerateArray()) if (it.TryGetProperty("type", out var k) && k.ToString() == type && Prop(it, type, JsonValueKind.String, out var v)) sb.Append(v.GetString());
            // The echoed question is a separate leading part. Remove it before merging snapshots,
            // otherwise a genuine answer that starts with the question (e.g. 你好 → 你好！) is damaged.
            string next = sb.ToString(); if (next.Length == 0 || type == "text" && idx == 0 && parts.GetArrayLength() > 1 && next == prompt) continue;
            int m = pieces.FindLastIndex(old => old.StartsWith(next, StringComparison.Ordinal) || next.StartsWith(old, StringComparison.Ordinal));
            if (m < 0) pieces.Add(next); else if (next.Length > pieces[m].Length) pieces[m] = next;
        }
        return string.Concat(pieces);
    }

    // Image parts from the web model's built-in drawing (cogview): content items of type "image".
    private static void CollectImages(JsonElement frame, QingyanTurn turn)
    {
        if (!Prop(frame, "parts", JsonValueKind.Array, out var parts)) return;
        foreach (var part in parts.EnumerateArray()) if (Prop(part, "content", JsonValueKind.Array, out var c)) foreach (var it in c.EnumerateArray()) if (it.TryGetProperty("type", out var k) && k.ToString() == "image")
        {
            turn.DrewImage = true;
            if (Prop(it, "image", JsonValueKind.Array, out var imgs)) foreach (var img in imgs.EnumerateArray()) if (Prop(img, "image_url", JsonValueKind.String, out var u) && Uri.TryCreate(u.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && !turn.Images.Contains(uri.AbsoluteUri)) turn.Images.Add(uri.AbsoluteUri);
        }
    }

    private static string Delta(ref string prev, string next)
    {
        if (next.Length == 0 || prev.StartsWith(next, StringComparison.Ordinal)) return "";
        if (next.StartsWith(prev, StringComparison.Ordinal)) { string d = next[prev.Length..]; prev = next; return d; }
        // Preserve punctuation; whitespace-only reformatting of an already emitted snapshot is not new content.
        int i = 0, j = 0; bool any = false, same = true;
        while (same) { while (i < prev.Length && char.IsWhiteSpace(prev[i])) i++; while (j < next.Length && char.IsWhiteSpace(next[j])) j++; if (i == prev.Length || j == next.Length) { same = any && i == prev.Length && j == next.Length; break; } if (prev[i++] != next[j++]) same = false; any = true; }
        if (same) return "";
        // Frames are full snapshots, so a snapshot that rewrote earlier text is not new text in full.
        // Emit only what extends past the text already sent; the final reply uses the last snapshot.
        string tail = next.Length > prev.Length ? next[prev.Length..] : ""; prev = next; return tail;
    }
}
