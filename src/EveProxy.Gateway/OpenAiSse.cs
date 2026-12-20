namespace EveProxy.Gateway;

internal sealed class SseBridge(HttpContext ctx, bool stream, bool responses, string model, CancellationToken ct)
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public long Created { get; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public bool Started { get; private set; }
    private byte[]? prefix; private bool dirty;
    private string CompletionId => "chatcmpl-" + Id;
    private byte[] Prefix => prefix ??= stream && !responses ? OpenAiSse.ChunkPrefix(CompletionId, Created, model) : [];
    public void Start() { if (Started) return; Started = true; OpenAiSse.PrepareStreamHeaders(ctx); if (!responses) OpenAiSse.WriteRoleChunk(ctx.Response.BodyWriter, Prefix); }
    public void OnDelta(string dt, string dr) { if (!stream || responses) return; Start(); if (dt.Length > 0) OpenAiSse.WriteDelta(ctx.Response.BodyWriter, Prefix, "\"content\":"u8, dt); if (dr.Length > 0) OpenAiSse.WriteDelta(ctx.Response.BodyWriter, Prefix, "\"reasoning_content\":"u8, dr); dirty = true; }
    public ValueTask Flush() { if (!dirty) return ValueTask.CompletedTask; dirty = false; return OpenAiSse.FlushAsync(ctx, ct); }
    public Func<ValueTask>? FlushHook => stream && !responses ? Flush : null;
    public Task FinishAsync(bool includeUsage, JsonObject req, (string Text, string Reasoning, List<(string Id, string Name, string Arguments)> Calls, string Finish, JsonObject? Usage) r) =>
        responses ? FinishResponsesAsync(req, r) : OpenAiSse.WriteCompletedChatAsync(ctx, includeUsage, stream, Start, Prefix, CompletionId, Created, model, r.Text, r.Reasoning, r.Calls, r.Finish, r.Usage, ct);
    private async Task FinishResponsesAsync(JsonObject req, (string Text, string Reasoning, List<(string Id, string Name, string Arguments)> Calls, string Finish, JsonObject? Usage) reply) { var r = OpenAiProtocol.BuildResponse(reply.Text, reply.Reasoning, reply.Calls, reply.Finish, reply.Usage, Id, model, Created); r["parallel_tool_calls"] = req["parallel_tool_calls"]?.DeepClone() ?? JsonValue.Create(true); if (stream) { Start(); await OpenAiSse.WriteSynthesizedResponsesStreamAsync(ctx, r, ct); } else await OpenAiSse.WriteJsonObjectAsync(ctx, r, ct); }
}

internal static class OpenAiSse
{
    private static readonly SearchValues<char> SafeJsonAscii = SearchValues.Create(" !#$%()*,-./0123456789:;=?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~");
    public static void PrepareStreamHeaders(HttpContext ctx) { ctx.Response.ContentType = "text/event-stream; charset=utf-8"; ctx.Response.Headers.CacheControl = "no-cache"; }
    public static byte[] ChunkPrefix(string id, long created, string model) => Encoding.UTF8.GetBytes($"data: {{\"id\":\"{id}\",\"object\":\"chat.completion.chunk\",\"created\":{created},\"model\":{JsonSerializer.Serialize(model)},\"choices\":[{{\"index\":0,\"delta\":{{");
    public static void WriteRoleChunk(IBufferWriter<byte> o, ReadOnlySpan<byte> prefix) { o.Write(prefix); o.Write("\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}\n\n"u8); }
    public static void WriteFinishChunk(IBufferWriter<byte> o, ReadOnlySpan<byte> prefix, string finish) { o.Write(prefix); o.Write("},\"finish_reason\":"u8); using (var w = new Utf8JsonWriter(o)) w.WriteStringValue(finish); o.Write("}]}\n\n"u8); }
    public static void WriteFrame(IBufferWriter<byte> o, JsonObject frame, string? eventName = null) { if (eventName != null) { o.Write("event: "u8); Encoding.UTF8.GetBytes(eventName, o); o.Write("\n"u8); } o.Write("data: "u8); using (var w = new Utf8JsonWriter(o, UpstreamWriter)) frame.WriteTo(w); o.Write("\n\n"u8); }
    public static bool IsSseStarted(HttpContext ctx) => ctx.Response.HasStarted || ctx.Response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;
    public static void WriteRawFrame(IBufferWriter<byte> o, ReadOnlySpan<byte> json) { if (json.IndexOf((byte)'\n') < 0) { o.Write("data: "u8); o.Write(json); o.Write("\n\n"u8); return; } while (true) { o.Write("data: "u8); int nl = json.IndexOf((byte)'\n'); if (nl < 0) { o.Write(json); o.Write("\n\n"u8); return; } o.Write(json[..nl]); o.Write("\n"u8); json = json[(nl + 1)..]; } }
    public static async ValueTask FlushAsync(HttpContext ctx, CancellationToken ct) => await ctx.Response.BodyWriter.FlushAsync(ct);
    public static bool RequestsStreamUsage(JsonObject input) => input["stream_options"] is JsonObject o && o["include_usage"] is JsonValue v && v.TryGetValue<bool>(out bool b) && b;

    public static void WriteDelta(IBufferWriter<byte> o, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> field, string value)
    {
        if (value.Length <= 512 && !value.AsSpan().ContainsAnyExcept(SafeJsonAscii))
        {
            int p = prefix.Length, f = field.Length, v = value.Length; var s = o.GetSpan(p + f + 1 + v + 28);
            prefix.CopyTo(s); field.CopyTo(s[p..]); s[p + f] = (byte)'"'; Encoding.ASCII.GetBytes(value, s[(p + f + 1)..]);
            "\"},\"finish_reason\":null}]}\n\n"u8.CopyTo(s[(p + f + 1 + v)..]); o.Advance(p + f + 1 + v + 28); return;
        }
        o.Write(prefix); o.Write(field); using (var w = new Utf8JsonWriter(o)) w.WriteStringValue(value); o.Write("},\"finish_reason\":null}]}\n\n"u8);
    }

    public static async Task WriteErrorAsync(HttpContext ctx, int status, string errorType, string message, CancellationToken ct)
    {
        var o = ctx.Response.BodyWriter; bool sse = IsSseStarted(ctx);
        if (sse) o.Write("data: "u8); else { ctx.Response.StatusCode = status; ctx.Response.ContentType = "application/json; charset=utf-8"; }
        using (var w = new Utf8JsonWriter(o, UpstreamWriter)) { w.WriteStartObject(); w.WriteStartObject("error"); w.WriteString("message", message); w.WriteString("type", errorType); w.WriteNumber("code", status); w.WriteEndObject(); w.WriteEndObject(); }
        if (sse) o.Write("\n\n"u8); await o.FlushAsync(ct);
    }

    public static async Task WriteJsonObjectAsync(HttpContext ctx, JsonObject obj, CancellationToken ct) { ctx.Response.ContentType = "application/json; charset=utf-8"; using (var w = new Utf8JsonWriter(ctx.Response.BodyWriter, UpstreamWriter)) obj.WriteTo(w); await ctx.Response.BodyWriter.FlushAsync(ct); }
    private static void WriteToolCall(Utf8JsonWriter w, (string Id, string Name, string Arguments) c, int? idx = null) { w.WriteStartObject(); if (idx is int i) w.WriteNumber("index", i); w.WriteString("id", c.Id); w.WriteString("type", "function"); w.WriteStartObject("function"); w.WriteString("name", c.Name); w.WriteString("arguments", c.Arguments); w.WriteEndObject(); w.WriteEndObject(); }

    public static async Task WriteCompletedChatAsync(HttpContext ctx, bool includeUsage, bool stream, Action startStream, ReadOnlyMemory<byte> prefix, string id, long created, string model, string text, string reasoning, IReadOnlyList<(string Id, string Name, string Arguments)> calls, string finishReason, JsonObject? usage, CancellationToken ct)
    {
        var o = ctx.Response.BodyWriter;
        if (stream)
        {
            startStream();
            for (int i = 0; i < calls.Count; i++) { o.Write(prefix.Span); o.Write("\"tool_calls\":["u8); using (var w = new Utf8JsonWriter(o)) WriteToolCall(w, calls[i], i); o.Write("]},\"finish_reason\":null}]}\n\n"u8); }
            WriteFinishChunk(o, prefix.Span, finishReason);
            if (includeUsage && usage != null) { o.Write("data: "u8); using (var w = new Utf8JsonWriter(o, UpstreamWriter)) { w.WriteStartObject(); w.WriteString("id", id); w.WriteString("object", "chat.completion.chunk"); w.WriteNumber("created", created); w.WriteString("model", model); w.WriteStartArray("choices"); w.WriteEndArray(); w.WritePropertyName("usage"); usage.WriteTo(w); w.WriteEndObject(); } o.Write("\n\n"u8); }
            o.Write("data: [DONE]\n\n"u8); await o.FlushAsync(ct); return;
        }
        ctx.Response.ContentType = "application/json; charset=utf-8";
        using (var w = new Utf8JsonWriter(o, UpstreamWriter))
        {
            w.WriteStartObject(); w.WriteString("id", id); w.WriteString("object", "chat.completion"); w.WriteNumber("created", created); w.WriteString("model", model);
            w.WriteStartArray("choices"); w.WriteStartObject(); w.WriteNumber("index", 0); w.WriteStartObject("message"); w.WriteString("role", "assistant");
            if (text.Length == 0 && calls.Count > 0) w.WriteNull("content"); else w.WriteString("content", text);
            w.WriteString("reasoning_content", reasoning);
            if (calls.Count > 0) { w.WriteStartArray("tool_calls"); foreach (var c in calls) WriteToolCall(w, c); w.WriteEndArray(); }
            w.WriteEndObject(); w.WriteString("finish_reason", finishReason); w.WriteEndObject(); w.WriteEndArray();
            if (usage != null) { w.WritePropertyName("usage"); usage.WriteTo(w); }
            w.WriteEndObject();
        }
        await o.FlushAsync(ct);
    }

    public static async Task WriteSynthesizedResponsesStreamAsync(HttpContext ctx, JsonObject resp, CancellationToken ct)
    {
        var o = ctx.Response.BodyWriter; int seq = 0;
        void Emit(string type, JsonObject body) { body["type"] = type; body["sequence_number"] = seq++; WriteFrame(o, body, type); }
        var init = (JsonObject)resp.DeepClone(); init["status"] = "in_progress"; init["output"] = new JsonArray(); init["usage"] = null; init["incomplete_details"] = null;
        Emit("response.created", new JsonObject { ["response"] = init.DeepClone() }); Emit("response.in_progress", new JsonObject { ["response"] = init });
        var items = resp["output"]!.AsArray();
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i]!.AsObject(); string itemId = item["id"]!.ToString(), type = item["type"]!.ToString(); var pending = (JsonObject)item.DeepClone();
            if (type == "message") { pending["status"] = "in_progress"; pending["content"] = new JsonArray(); }
            else if (type == "function_call") { pending["status"] = "in_progress"; pending["arguments"] = ""; }
            else if (type == "reasoning") pending["summary"] = new JsonArray();
            Emit("response.output_item.added", new JsonObject { ["output_index"] = i, ["item"] = pending });
            void Sub(string ev, string? ik, string k, JsonNode? v, bool lp = false) { var j = new JsonObject { ["item_id"] = itemId, ["output_index"] = i }; if (ik != null) j[ik] = 0; j[k] = v; if (lp) j["logprobs"] = new JsonArray(); Emit(ev, j); }
            if (type == "message") { var p = item["content"]![0]!.AsObject(); Sub("response.content_part.added", "content_index", "part", new JsonObject { ["type"] = "output_text", ["text"] = "", ["annotations"] = new JsonArray(), ["logprobs"] = new JsonArray() }); Sub("response.output_text.delta", "content_index", "delta", p["text"]!.DeepClone(), true); Sub("response.output_text.done", "content_index", "text", p["text"]!.DeepClone(), true); Sub("response.content_part.done", "content_index", "part", p.DeepClone()); }
            else if (type == "function_call") { Sub("response.function_call_arguments.delta", null, "delta", item["arguments"]!.DeepClone()); Sub("response.function_call_arguments.done", null, "arguments", item["arguments"]!.DeepClone()); }
            else if (type == "reasoning") { var p = item["summary"]![0]!.AsObject(); Sub("response.reasoning_summary_part.added", "summary_index", "part", new JsonObject { ["type"] = "summary_text", ["text"] = "" }); Sub("response.reasoning_summary_text.delta", "summary_index", "delta", p["text"]!.DeepClone()); Sub("response.reasoning_summary_text.done", "summary_index", "text", p["text"]!.DeepClone()); Sub("response.reasoning_summary_part.done", "summary_index", "part", p.DeepClone()); }
            Emit("response.output_item.done", new JsonObject { ["output_index"] = i, ["item"] = item.DeepClone() });
        }
        Emit(resp["status"]?.ToString() == "incomplete" ? "response.incomplete" : "response.completed", new JsonObject { ["response"] = resp.DeepClone() });
        await o.FlushAsync(ct);
    }
}
