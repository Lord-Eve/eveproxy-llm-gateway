namespace EveProxy.Gateway;

internal sealed record ChatOpts(string Provider, string[] Fields, bool DeepAi, string ModelId, int? MaxOut, bool? Images, string[]? Efforts = null, string? DefaultEffort = null);

public static class BuddyProtocol
{
    public const long MaxRequestBytes = GatewayImages.MaxRequestBytes;
    private static readonly string[] ChatFields = ["model", "messages", "stream", "stream_options", "tools", "tool_choice", "parallel_tool_calls", "reasoning_effort", "thinking", "max_tokens", "max_completion_tokens", "temperature", "top_p", "stop", "n", "response_format", "web_search_options"];
    public static bool Streaming(JsonElement input) => OpenAiProtocol.Streaming(input);
    internal static string Arguments(string v) => OpenAiProtocol.CheckArguments(v);
    private static ChatOpts Opts(JsonObject req, IReadOnlyList<BuddyModel> cat) { var i = cat.FirstOrDefault(x => x.Id == (Str(req["model"]) ?? "")) ?? throw new ArgumentException("请使用当前账号 /v1/models 返回的模型名称。"); return new("Buddy", ChatFields, false, i.Id, i.MaxOutputTokens, i.SupportsImages, i.ReasoningEfforts, i.DefaultReasoningEffort); }
    public static JsonObject Chat(JsonElement input, IReadOnlyList<BuddyModel> catalog) => Chat(OpenAiProtocol.Mutable(input), catalog);
    internal static JsonObject Chat(JsonObject req, IReadOnlyList<BuddyModel> catalog) => OpenAiProtocol.Chat(req, Opts(req, catalog));
    public static JsonObject Responses(JsonElement input, IReadOnlyList<BuddyModel> catalog) => Responses(OpenAiProtocol.Mutable(input), catalog);
    internal static JsonObject Responses(JsonObject src, IReadOnlyList<BuddyModel> catalog) => OpenAiProtocol.ResponsesToChat(src, Opts(src, catalog));
}

public static class DeepAiProtocol
{
    private const string Provider = "DeepAI Code";
    private static readonly string[] ChatFields = ["model", "messages", "stream", "stream_options", "tools", "tool_choice", "parallel_tool_calls", "reasoning_effort", "thinking", "max_tokens", "max_completion_tokens", "temperature", "top_p", "stop", "n", "response_format", "web_search_options", "store", "seed", "prompt_cache_key"];
    // Minimal desktop chat field subset used when upstream rejects an extended payload with 400.
    private static readonly string[] MinimalFields = ["model", "messages", "tools", "tool_choice", "parallel_tool_calls", "max_tokens", "max_completion_tokens", "temperature", "top_p", "stop", "stream", "store", "reasoning_effort"];
    public static bool Streaming(JsonElement input) => OpenAiProtocol.Streaming(input);
    internal static string Arguments(string v) => OpenAiProtocol.CheckArguments(v);
    public static DeepAiModel RequireModel(JsonElement input, IReadOnlyList<DeepAiModel> cat) { Arg(input.ValueKind == JsonValueKind.Object, "请求应为 JSON 对象。"); return RequireModel(Text(input, "model"), cat); }
    internal static DeepAiModel RequireModel(JsonObject input, IReadOnlyList<DeepAiModel> cat) => RequireModel(Str(input["model"]) ?? "", cat);
    private static DeepAiModel RequireModel(string m, IReadOnlyList<DeepAiModel> cat) => cat.FirstOrDefault(x => x.Id == m) ?? throw new ArgumentException("请使用当前账号 /v1/models 返回的模型名称。");
    private static ChatOpts Opts(DeepAiModel i) => new(Provider, ChatFields, true, i.Id, i.MaxOutputTokens, i.SupportsImages);
    public static JsonObject Chat(JsonElement input, IReadOnlyList<DeepAiModel> cat) => Chat(OpenAiProtocol.Mutable(input), cat);
    internal static JsonObject Chat(JsonObject req, IReadOnlyList<DeepAiModel> cat) { var i = RequireModel(req, cat); Arg(!i.IsResponsesOnly, $"模型 {i.Id} 在 DeepAI Code 中仅支持 /v1/responses 接口，请改用 Responses API 或选择其他模型。"); return OpenAiProtocol.Chat(req, Opts(i)); }
    public static JsonObject ResponsesToChat(JsonElement input, IReadOnlyList<DeepAiModel> cat) => ResponsesToChat(OpenAiProtocol.Mutable(input), cat);
    internal static JsonObject ResponsesToChat(JsonObject src, IReadOnlyList<DeepAiModel> cat) => OpenAiProtocol.ResponsesToChat(src, Opts(RequireModel(src, cat)));
    public static JsonObject NativeResponses(JsonElement input, IReadOnlyList<DeepAiModel> cat) => NativeResponses(OpenAiProtocol.Mutable(input), cat);

    // Strips optional top-level extension fields (stream_options, seed, prompt_cache_key)
    // and non-essential message properties (reasoning_content, name) for a one-shot 400 retry.
    public static JsonObject SanitizeDesktopChat(JsonObject body)
    {
        var clean = new JsonObject(); foreach (string k in MinimalFields) if (body[k] is JsonNode n) clean[k] = n.DeepClone();
        clean["store"] = false; clean["stream"] = true;
        if (clean["messages"] is JsonArray msgs) { foreach (var it in msgs) if (it is JsonObject m) { m.Remove("reasoning_content"); m.Remove("name"); } if (msgs.Count == 0 || msgs[0]?["role"]?.ToString() is not ("system" or "developer")) msgs.Insert(0, new JsonObject { ["role"] = "system", ["content"] = "You are a helpful assistant." }); }
        return clean;
    }

    internal static JsonObject NativeResponses(JsonObject src, IReadOnlyList<DeepAiModel> cat)
    {
        OpenAiProtocol.CheckFields(src, OpenAiProtocol.ResponseFields, Provider);
        var info = RequireModel(src, cat); OpenAiProtocol.ValidateResponsesEnvelope(src, Provider, info.MaxOutputTokens, true);
        var instructions = new List<string>(); if (src["instructions"] != null && src["instructions"]!.GetValue<string>() is { } ex && !string.IsNullOrWhiteSpace(ex)) instructions.Add(ex);
        if (src["input"] is JsonValue val) Arg(val.TryGetValue<string>(out var p) && p.Length > 0, "Responses input 不能为空。");
        else if (src["input"] is JsonArray turns)
        {
            Arg(turns.Count > 0, "Responses input 不能为空。"); HashSet<string>? pending = null, ids = null;
            for (int i = 0; i < turns.Count;)
            {
                var turn = turns[i] as JsonObject ?? throw new ArgumentException("Responses input 项无效。"); string? type = turn["type"]?.ToString();
                // Stateless store=false upstreams reject replayed reasoning items without encrypted_content.
                if (type == "reasoning") { Arg((pending?.Count ?? 0) == 0, "请先回传上一轮全部工具结果。"); if (turn["summary"] != null) OpenAiProtocol.ExtractText(turn["summary"], "summary_text"); if (string.IsNullOrEmpty(Str(turn["encrypted_content"]))) { turns.RemoveAt(i); continue; } }
                else if (type == "function_call") OpenAiProtocol.CheckToolCall(Str(turn["call_id"]) ?? "", Str(turn["name"]) ?? "", turn["arguments"], ref ids, ref pending);
                else if (type == "function_call_output") { string cid = Str(turn["call_id"]) ?? ""; Arg(OpenAiProtocol.ValidId(cid) && (pending?.Remove(cid) ?? false), "tool_call_id 必须对应尚未回传的工具调用。"); Arg(turn["output"] != null, "工具结果缺少输出内容。"); OpenAiProtocol.ExtractText(turn["output"], "input_text", "text"); }
                // input_image parts are forwarded as checked data URLs; nothing else is added.
                else { Arg(type is null or "message", "Responses input 包含暂不支持的项目类型。"); Arg((pending?.Count ?? 0) == 0, "请先回传上一轮全部工具结果。"); string role = Str(turn["role"]) ?? ""; Arg(role is "user" or "assistant" or "system" or "developer", "不支持的消息角色。"); Arg(turn["content"] != null, "消息缺少文本内容。"); if (role == "user") turn["content"] = GatewayImages.ResponsesUserContent(turn["content"], Provider, true, info.SupportsImages, info.Id); else { string c = OpenAiProtocol.ExtractText(turn["content"], "input_text", "output_text", "text"); if (role is "system" or "developer") { if (!string.IsNullOrWhiteSpace(c)) instructions.Add(c); turns.RemoveAt(i); continue; } } }
                i++;
            }
            Arg((pending?.Count ?? 0) == 0, "历史工具调用缺少执行结果。"); Arg(turns.Count > 0, "Responses input 不能为空。");
        }
        else throw new ArgumentException("Responses input 应为文本或消息数组。");
        OpenAiProtocol.ValidateTools(src, false, out _);
        src["instructions"] = instructions.Count > 0 ? string.Join("\n\n", instructions) : "You are a helpful assistant.";
        OpenAiProtocol.EnsureEncryptedReasoningInclude(src); return src;
    }

    internal static void ValidateNativeResponse(JsonObject req, JsonObject resp, IReadOnlyList<JsonObject>? frames = null)
    {
        var (_, _, calls) = OpenAiProtocol.ValidateResponsesOutput(req, resp, Provider, true, false, true);
        if (frames == null) return; var valid = calls.ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        foreach (var f in frames) if (f["type"]?.ToString() is "response.output_item.added" or "response.output_item.done" && f["item"] is JsonObject it && it["type"]?.ToString() == "function_call" && (!valid.TryGetValue(it["call_id"]?.ToString() ?? "", out var exp) || exp != it["name"]?.ToString())) throw new UpstreamException(502, "DeepAI Code 流式事件包含未校验的工具调用。");
    }
}

internal static class OpenAiProtocol
{
    internal static readonly string[] ResponseFields = ["model", "input", "instructions", "stream", "tools", "tool_choice", "parallel_tool_calls", "reasoning", "max_output_tokens", "temperature", "top_p", "store", "include", "text", "previous_response_id", "truncation"];
    public static bool Streaming(JsonElement e) => e.TryGetProperty("stream", out var v) && v.ValueKind != JsonValueKind.Null ? (v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new ArgumentException("stream 应为布尔值。")) : false;
    public static bool Streaming(JsonObject o) => o["stream"] is JsonNode n ? (n is JsonValue v && v.TryGetValue<bool>(out bool b) ? b : throw new ArgumentException("stream 应为布尔值。")) : false;
    // Deserializing from the element reads its UTF-8 bytes directly; GetRawText would first
    // copy a request of up to 32 MB into a UTF-16 string twice that size.
    public static JsonObject Mutable(JsonElement e) => e.ValueKind == JsonValueKind.Object ? JsonSerializer.Deserialize<JsonObject>(e)! : throw new ArgumentException("请求应为 JSON 对象。");
    public static void CheckFields(JsonObject o, string[] allowed, string provider) { foreach (var f in o) Arg(allowed.Contains(f.Key, StringComparer.Ordinal), $"{provider} 适配暂不支持参数 {GatewayImages.SafeName(f.Key)}。"); }
    public static bool ValidName(string v) => Regex.IsMatch(v, "^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    public static bool ValidId(string v) => v.Length is > 0 and <= 256 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
    public static bool KnownEffort(string v) => v is "none" or "low" or "medium" or "high" or "xhigh" or "max";
    public static string CheckArguments(string v, bool canonicalize = false) { using var j = JsonDocument.Parse(v); Arg(j.RootElement.ValueKind == JsonValueKind.Object, "工具参数必须是 JSON 对象。"); return canonicalize ? JsonSerializer.Serialize(j.RootElement) : v; }
    public static void CheckToolCall(string cid, string nm, JsonNode? args, ref HashSet<string>? ids, ref HashSet<string>? pending) { Arg(ValidId(cid) && (ids ??= new(StringComparer.Ordinal)).Add(cid) && ValidName(nm), "历史工具名称或 ID 无效。"); CheckArguments(ReqStr(args, "历史工具调用缺少 arguments 字符串。")); (pending ??= new(StringComparer.Ordinal)).Add(cid); }
    public static void EnsureEncryptedReasoningInclude(JsonObject o) { var inc = o["include"] as JsonArray ?? new JsonArray(); if (!inc.Any(v => v?.ToString() == "reasoning.encrypted_content")) inc.Add("reasoning.encrypted_content"); if (o["include"] == null) o["include"] = inc; o["store"] = false; o["stream"] = true; }

    public static async Task<JsonObject> ParseBodyAsync(HttpContext ctx, CancellationToken ct)
    {
        var reader = ctx.Request.BodyReader; var res = await reader.ReadAsync(ct);
        if (res.IsCompleted) { try { return ParseObject(res.Buffer); } finally { reader.AdvanceTo(res.Buffer.End); } }
        var buf = new ArrayBufferWriter<byte>(ctx.Request.ContentLength is > 0 and <= GatewayImages.MaxRequestBytes ? (int)ctx.Request.ContentLength : 4096);
        while (true) { foreach (var seg in res.Buffer) buf.Write(seg.Span); reader.AdvanceTo(res.Buffer.End); if (res.IsCompleted) break; res = await reader.ReadAsync(ct); }
        return ParseObject(new ReadOnlySequence<byte>(buf.WrittenMemory));
    }

    private static JsonObject ParseObject(ReadOnlySequence<byte> seq) { if (seq.Length >= 3) { Span<byte> b = stackalloc byte[3]; seq.Slice(0, 3).CopyTo(b); if (b.SequenceEqual("\uFEFF"u8)) seq = seq.Slice(3); } var r = new Utf8JsonReader(seq); var node = JsonNode.Parse(ref r); if (r.Read()) throw new JsonException(); return node as JsonObject ?? throw new ArgumentException("请求应为 JSON 对象。"); }

    public static string ExtractText(JsonNode? value, params string[] types)
    {
        if (value == null) return ""; if (Str(value) is { } t) return t;
        var blocks = value as JsonArray ?? throw new ArgumentException("消息内容应为文本或文本块数组。"); var sb = new StringBuilder();
        foreach (var b in blocks) { if (b is not JsonObject it || !types.Contains(it["type"]?.ToString(), StringComparer.Ordinal) || Str(it["text"]) is not { } part) throw new ArgumentException("此处仅支持文本内容；图片只能放在 user 消息中，音频与文件暂不支持。"); sb.Append(part); }
        return sb.ToString();
    }

    public static string ExtractElementText(JsonElement msg, bool optional, string nonTextErr)
    {
        if (!msg.TryGetProperty("content", out var c) || c.ValueKind == JsonValueKind.Null) return optional ? "" : throw new ArgumentException("消息缺少文本 content。");
        if (c.ValueKind == JsonValueKind.String) return c.GetString()!;
        Arg(c.ValueKind == JsonValueKind.Array, "消息内容必须为文本。"); var sb = new StringBuilder();
        foreach (var b in c.EnumerateArray()) { if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("type", out var k) || k.ToString() != "text" || !Prop(b, "text", JsonValueKind.String, out var v)) throw new ArgumentException(nonTextErr); sb.Append(v.GetString()); }
        return sb.ToString();
    }

    public static void CheckRange(JsonObject o, int? maxOut, string maxKey)
    {
        if (o[maxKey] != null) { int v = o[maxKey]!.GetValue<int>(); Arg(v is >= 1 and <= 131072 && !(maxOut is int m && v > m), "输出 token 上限超过当前模型声明范围。"); }
        if (o["temperature"] != null) { double v = o["temperature"]!.GetValue<double>(); Arg(double.IsFinite(v) && v is >= 0 and <= 2, "temperature 超出允许范围。"); }
        if (o["top_p"] != null) { double v = o["top_p"]!.GetValue<double>(); Arg(double.IsFinite(v) && v is >= 0 and <= 1, "top_p 超出允许范围。"); }
    }

    public static void ValidateTools(JsonObject o, bool nested, out HashSet<string>? names)
    {
        names = null;
        if (o["tools"] != null)
        {
            // Some clients omit parameters for argument-free tools; an explicit schema must still be an object.
            var tools = o["tools"] as JsonArray ?? throw new ArgumentException("tools 应为数组。"); names = new(StringComparer.Ordinal);
            foreach (var t in tools) { Arg(t is JsonObject def && def["type"]?.ToString() == "function", nested ? "仅支持 function 工具，由客户端执行。" : "Responses 仅支持客户端 function 工具。"); var fn = nested ? ((JsonObject)t!)["function"] as JsonObject ?? throw new ArgumentException("仅支持 function 工具，由客户端执行。") : (JsonObject)t!; Arg(ValidName(Str(fn["name"]) ?? "") && names.Add(Str(fn["name"])!), "工具名无效或重复。"); fn["parameters"] ??= new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }; Arg(fn["parameters"] is JsonObject s && s["type"]?.ToString() == "object", "工具 parameters 必须声明 object 类型。"); }
        }
        if (o["tool_choice"] is JsonValue ch) { string m = ch.GetValue<string>(); Arg(m is "auto" or "none" or "required" && !(m == "required" && (names?.Count ?? 0) == 0), "tool_choice 无效或 tools 为空。"); }
        else if (o["tool_choice"] is JsonObject sel) Arg(sel["type"]?.ToString() == "function" && (names?.Contains((nested ? sel["function"]?["name"] : sel["name"])?.ToString() ?? "") ?? false), "tool_choice 指定了未声明的工具。");
        else Arg(o["tool_choice"] == null, "tool_choice 格式无效。");
        if (o["parallel_tool_calls"] != null) o["parallel_tool_calls"]!.GetValue<bool>();
    }

    // Validates and rewrites a request it owns in place; ResponsesToChat() hands over the
    // Chat request it built, so images are not serialized and parsed a second time.
    public static JsonObject Chat(JsonObject req, ChatOpts o)
    {
        CheckFields(req, o.Fields, o.Provider); Arg(req["n"] == null || req["n"]!.GetValue<int>() == 1, $"{o.Provider} 每次仅支持一个回答。"); req.Remove("n");
        if (o.DeepAi) { Arg(req["store"] == null || !req["store"]!.GetValue<bool>(), "DeepAI Code 不保存会话，请使用 store: false。"); req["store"] = false; if (req["seed"] != null) req["seed"]!.GetValue<long>(); if (req["prompt_cache_key"] != null) Arg(IsAsciiToken(req["prompt_cache_key"]!.GetValue<string>(), 1, 256), "prompt_cache_key 格式无效。"); }
        var msgs = req["messages"] as JsonArray ?? throw new ArgumentException("messages 不能为空。"); Arg(msgs.Count > 0, "messages 不能为空。");
        HashSet<string>? pending = null, ids = null;
        foreach (var entry in msgs)
        {
            var msg = entry as JsonObject ?? throw new ArgumentException("消息格式无效。");
            foreach (var f in msg) Arg(f.Key is "role" or "content" or "reasoning_content" or "tool_calls" or "tool_call_id" or "name", "消息包含不支持的字段。");
            string role = Str(msg["role"]) ?? "";
            if (role == "tool") { Arg((pending?.Remove(Str(msg["tool_call_id"]) ?? "") ?? false) && msg["tool_calls"] == null && msg["reasoning_content"] == null, "tool_call_id 必须对应尚未回传的工具调用。"); msg["content"] = ExtractText(msg["content"], "text"); continue; }
            Arg((pending?.Count ?? 0) == 0, "请先回传上一轮全部工具结果。"); Arg(role is "user" or "assistant" or "system" or "developer", "不支持的消息角色。"); Arg(msg["tool_call_id"] == null, "仅 tool 消息可带 tool_call_id。");
            // Only user messages may carry images; every other role stays text-only.
            string text = role == "user" ? "" : ExtractText(msg["content"], "text");
            if (msg["tool_calls"] is JsonArray calls) { Arg(role == "assistant" && calls.Count is >= 1 and <= 16, "历史工具调用格式无效。"); foreach (var c in calls) { Arg(c?["type"]?.ToString() == "function", "历史工具名称或 ID 无效。"); CheckToolCall(Str(c?["id"]) ?? "", Str(c?["function"]?["name"]) ?? "", c?["function"]?["arguments"], ref ids, ref pending); } msg["content"] = text.Length == 0 ? null : JsonValue.Create(text); }
            else { Arg(msg["tool_calls"] == null && msg["content"] != null, "消息缺少文本内容。"); msg["content"] = role == "user" ? GatewayImages.UserContent(msg["content"], o.Images, o.ModelId, o.Provider) : JsonValue.Create(text); }
            // DeepAI: preserve caller reasoning_content only when non-empty; do not inject empty strings.
            if (role == "assistant") { string rc = msg["reasoning_content"]?.GetValue<string>() ?? ""; if (!o.DeepAi) msg["reasoning_content"] = rc; else if (rc.Length > 0) msg["reasoning_content"] = rc; else msg.Remove("reasoning_content"); }
            else Arg(msg["reasoning_content"] == null, "仅 assistant 消息可带 reasoning_content。");
            if (role == "developer") msg["role"] = "system";
        }
        Arg((pending?.Count ?? 0) == 0, "历史工具调用缺少执行结果。");
        // The Buddy and DeepAI upstreams require a leading system role, including for a
        // one-message connection test. Preserve every caller instruction as-is.
        if (msgs[0]?["role"]?.ToString() != "system") msgs.Insert(0, new JsonObject { ["role"] = "system", ["content"] = "You are a helpful assistant." });
        ValidateTools(req, true, out _); CheckRange(req, o.MaxOut, "max_tokens"); CheckRange(req, o.MaxOut, "max_completion_tokens");
        Arg(req["max_tokens"] == null || req["max_completion_tokens"] == null, "max_tokens 与 max_completion_tokens 请只指定一个。");
        if (o.DeepAi) { if (req["max_tokens"] != null) { req["max_completion_tokens"] = req["max_tokens"]!.DeepClone(); req.Remove("max_tokens"); } }
        else { if (req["max_completion_tokens"] != null) { req["max_tokens"] = req["max_completion_tokens"]!.DeepClone(); req.Remove("max_completion_tokens"); } if (req["max_tokens"] == null && o.MaxOut is int m) req["max_tokens"] = m; }
        Arg(req["stop"] == null || Str(req["stop"]) != null || req["stop"] is JsonArray sa && sa.Count <= 4 && sa.All(s => Str(s) != null), "stop 应为字符串或最多 4 个字符串的数组。");
        Arg(req["response_format"] == null || req["response_format"]?["type"]?.ToString() == "text", $"{o.Provider} 适配暂不支持结构化输出约束。"); req.Remove("response_format");
        if (req["web_search_options"] != null) { Arg(req["web_search_options"] is JsonObject s && s.Count == 1 && s["search_context_size"]?.ToString() == "none", $"{o.Provider} 内置搜索暂不支持，请由客户端配置搜索工具。"); req.Remove("web_search_options"); }
        if (req["stream_options"] != null) { Arg(req["stream_options"] is JsonObject so && so.All(p => p.Key == "include_usage"), "stream_options 仅支持 include_usage。"); if (((JsonObject)req["stream_options"]!)["include_usage"] != null) req["stream_options"]!["include_usage"]!.GetValue<bool>(); }
        if (o.DeepAi) req["stream_options"] = new JsonObject { ["include_usage"] = true }; else req.Remove("stream_options");
        ApplyThinking(req, o); req["stream"] = true; return req;
    }

    private static void ApplyThinking(JsonObject req, ChatOpts o)
    {
        string? eff = req["reasoning_effort"]?.GetValue<string>(); Arg(eff == null || KnownEffort(eff), "当前模型不支持指定的思考档位。");
        bool ds = !o.DeepAi && o.ModelId.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase);
        string[] sup = o.DeepAi ? [] : (o.Efforts ?? []).Where(KnownEffort).Distinct(StringComparer.Ordinal).ToArray();
        string? Def(string[] l) => o.DefaultEffort is { } p && KnownEffort(p) && (l.Length == 0 || l.Contains(p, StringComparer.Ordinal)) ? p : l.Contains("high", StringComparer.Ordinal) ? "high" : l.FirstOrDefault();
        if (req["thinking"] != null)
        {
            Arg(req["thinking"] is JsonObject th && th.Count == 1 && th["type"]?.ToString() is "enabled" or "disabled", "thinking 仅支持 type=enabled 或 disabled。");
            Arg(o.DeepAi || ds, "当前适配仅为 DeepSeek 模型提供显式思考开关。");
            string t = req["thinking"]!["type"]!.ToString(); Arg(eff == null || (t == "disabled") == (eff == "none"), "thinking 与 reasoning_effort 冲突。");
            if (eff == null) eff = t == "disabled" ? "none" : o.DeepAi ? "high" : (Def(sup.Where(v => v != "none").ToArray()) is { } d && d != "none" ? d : sup.Length == 0 ? "high" : throw new ArgumentException("当前模型未声明可启用的思考档位。"));
            if (o.DeepAi) req.Remove("thinking");
        }
        if (o.DeepAi) { if (eff != null) req["reasoning_effort"] = eff; return; }
        if (eff == null && ds) eff = Def(sup); if (eff == null) return;
        Arg(eff == "none" || sup.Length == 0 || sup.Contains(eff, StringComparer.Ordinal), "当前模型不支持指定的思考档位。");
        if (ds) req["thinking"] = new JsonObject { ["type"] = eff == "none" ? "disabled" : "enabled" };
        else Arg(req["thinking"] == null && eff != "none", "当前适配仅为 DeepSeek 模型提供显式思考开关。");
        if (eff == "none") req.Remove("reasoning_effort"); else req["reasoning_effort"] = eff;
    }

    public static void ValidateResponsesEnvelope(JsonObject src, string provider, int? maxOut = null, bool checkRanges = false)
    {
        Arg(src["previous_response_id"] == null, $"{provider} 使用无存储模式，请回传完整 input，不使用 previous_response_id。");
        Arg(src["store"] == null || !src["store"]!.GetValue<bool>(), $"{provider} 不保存 Responses 会话，请使用 store: false。");
        // Encrypted reasoning is not produced by the converted path, so asking for it is harmless; other extras still fail.
        Arg(src["include"] == null || src["include"] is JsonArray inc && inc.All(i => i?.ToString() == "reasoning.encrypted_content"), $"{provider} 不提供加密思考等额外 include 内容。");
        Arg(src["truncation"] == null || src["truncation"]?.ToString() == "disabled", $"{provider} 暂不支持自动截断历史。");
        Arg(src["text"] == null || src["text"] is JsonObject tx && tx.Count == 1 && tx["format"] is JsonObject f && f.Count == 1 && f["type"]?.ToString() == "text", "Responses 暂仅支持普通文本输出。");
        if (checkRanges) CheckRange(src, maxOut, "max_output_tokens");
        if (src["reasoning"] != null) { Arg(src["reasoning"] is JsonObject o && o.All(p => p.Key is "effort" or "summary") && o["summary"]?.ToString() is null or "auto" or "concise" or "detailed", "Responses reasoning 参数无效。"); if (checkRanges && ((JsonObject)src["reasoning"]!)["effort"]?.GetValue<string>() is { } e) Arg(KnownEffort(e), "不支持指定的思考档位。"); }
    }

    public static JsonObject ResponsesToChat(JsonObject src, ChatOpts o)
    {
        CheckFields(src, ResponseFields, o.Provider); ValidateResponsesEnvelope(src, o.Provider, o.MaxOut, o.DeepAi);
        var req = new JsonObject { ["model"] = src["model"]?.DeepClone(), ["messages"] = new JsonArray() }; var msgs = req["messages"]!.AsArray();
        if (src["instructions"] != null) msgs.Add(new JsonObject { ["role"] = "system", ["content"] = src["instructions"]!.GetValue<string>() });
        var turns = Str(src["input"]) is { } p ? new JsonArray(new JsonObject { ["role"] = "user", ["content"] = p }) : src["input"] as JsonArray ?? throw new ArgumentException("Responses input 应为文本或消息数组。");
        Arg(turns.Count > 0, "Responses input 不能为空。");
        string reasoning = ""; JsonObject? round = null;
        JsonObject Round() => round ??= AddRound();
        JsonObject AddRound() { var r = new JsonObject { ["role"] = "assistant", ["content"] = null, ["reasoning_content"] = reasoning }; reasoning = ""; msgs.Add(r); return r; }
        void EndRound() { Arg(reasoning.Length == 0, "思考上下文后缺少对应的助手消息或工具调用。"); round = null; }
        foreach (var node in turns)
        {
            var turn = node as JsonObject ?? throw new ArgumentException("Responses input 项无效。"); string? type = turn["type"]?.ToString();
            // Replayed history may carry another provider's opaque reasoning; it cannot be
            // decrypted here, so drop it and keep only the readable summary.
            if (type == "reasoning") { string pt = ExtractText(turn["summary"], "summary_text"); if (round == null) reasoning += pt; else round["reasoning_content"] = (round["reasoning_content"]?.GetValue<string>() ?? "") + pt; continue; }
            if (type == "function_call") { var a = Round(); ((a["tool_calls"] as JsonArray) ?? (JsonArray)(a["tool_calls"] = new JsonArray())!).Add(new JsonObject { ["id"] = turn["call_id"]?.DeepClone(), ["type"] = "function", ["function"] = new JsonObject { ["name"] = turn["name"]?.DeepClone(), ["arguments"] = turn["arguments"]?.DeepClone() } }); continue; }
            if (type == "function_call_output") { EndRound(); msgs.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = turn["call_id"]?.DeepClone(), ["content"] = ExtractText(turn["output"], "input_text", "text") }); continue; }
            Arg(type is null or "message", "Responses input 包含暂不支持的项目类型。"); string role = Str(turn["role"]) ?? "";
            if (role == "assistant") { var a = Round(); a["content"] = (a["content"]?.GetValue<string>() ?? "") + ExtractText(turn["content"], "input_text", "output_text", "text"); }
            // input_image becomes a Chat image_url part; Chat() then validates it once.
            else { EndRound(); msgs.Add(new JsonObject { ["role"] = role, ["content"] = role == "user" ? GatewayImages.ResponsesUserContent(turn["content"], o.Provider) : JsonValue.Create(ExtractText(turn["content"], "input_text", "output_text", "text")) }); }
        }
        EndRound();
        if (src["tools"] != null) { var conv = new JsonArray(); foreach (var t in src["tools"] as JsonArray ?? throw new ArgumentException("tools 应为数组。")) { Arg(t is JsonObject d && d["type"]?.ToString() == "function", "Responses 仅支持客户端 function 工具。"); var fn = (JsonObject)t!.DeepClone(); fn.Remove("type"); conv.Add(new JsonObject { ["type"] = "function", ["function"] = fn }); } req["tools"] = conv; }
        if (src["tool_choice"] is JsonObject sel) { Arg(sel["type"]?.ToString() == "function", "Responses tool_choice 仅支持 function。"); req["tool_choice"] = new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = sel["name"]?.DeepClone() } }; }
        else if (src["tool_choice"] != null) req["tool_choice"] = src["tool_choice"]!.DeepClone();
        if (src["parallel_tool_calls"] != null) req["parallel_tool_calls"] = src["parallel_tool_calls"]!.DeepClone();
        if (src["temperature"] != null) req["temperature"] = src["temperature"]!.DeepClone();
        if (src["top_p"] != null) req["top_p"] = src["top_p"]!.DeepClone();
        if (src["max_output_tokens"] != null) req[o.DeepAi ? "max_completion_tokens" : "max_tokens"] = src["max_output_tokens"]!.DeepClone();
        if (src["reasoning"] is JsonObject r && r["effort"] != null) req["reasoning_effort"] = r["effort"]!.DeepClone();
        return Chat(req, o);
    }

    public static JsonObject BuildResponse(string text, string reasoning, IReadOnlyList<(string Id, string Name, string Arguments)> calls, string finish, JsonObject? usage, string id, string model, long created)
    {
        var output = new JsonArray();
        if (reasoning.Length > 0) output.Add(new JsonObject { ["id"] = "rs_" + id, ["type"] = "reasoning", ["summary"] = new JsonArray(new JsonObject { ["type"] = "summary_text", ["text"] = reasoning }) });
        if (text.Length > 0) output.Add(new JsonObject { ["id"] = "msg_" + id, ["type"] = "message", ["role"] = "assistant", ["status"] = finish == "length" ? "incomplete" : "completed", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text, ["annotations"] = new JsonArray(), ["logprobs"] = new JsonArray() }) });
        foreach (var c in calls) output.Add(new JsonObject { ["id"] = "fc_" + c.Id, ["type"] = "function_call", ["status"] = "completed", ["call_id"] = c.Id, ["name"] = c.Name, ["arguments"] = c.Arguments });
        var resp = new JsonObject { ["id"] = "resp_" + id, ["object"] = "response", ["created_at"] = created, ["status"] = finish == "length" ? "incomplete" : "completed", ["error"] = null, ["incomplete_details"] = finish == "length" ? new JsonObject { ["reason"] = "max_output_tokens" } : null, ["model"] = model, ["output"] = output, ["parallel_tool_calls"] = true, ["store"] = false };
        if (usage != null) resp["usage"] = new JsonObject { ["input_tokens"] = usage["prompt_tokens"]?.DeepClone(), ["output_tokens"] = usage["completion_tokens"]?.DeepClone(), ["total_tokens"] = usage["total_tokens"]?.DeepClone(), ["input_tokens_details"] = usage["prompt_tokens_details"]?.DeepClone(), ["output_tokens_details"] = usage["completion_tokens_details"]?.DeepClone() };
        return resp;
    }

    public static (string Text, string Reasoning, List<(string Id, string Name, string Arguments)> Calls) ValidateResponsesOutput(JsonObject req, JsonObject resp, string provider, bool allowIncomplete, bool canonicalizeArgs, bool strictId)
    {
        string? st = resp["status"]?.ToString();
        if ((allowIncomplete ? st is not ("completed" or "incomplete") : st != "completed") || resp["output"] is not JsonArray output) throw new UpstreamException(502, $"{provider} 回复未完成，本次请求未计为成功。");
        var allowed = new HashSet<string>((req["tools"] as JsonArray ?? []).Where(t => t?["type"]?.ToString() == "function").Select(t => t?["name"]?.ToString() ?? ""), StringComparer.Ordinal);
        var text = new StringBuilder(); var reasoning = new StringBuilder(); var calls = new List<(string Id, string Name, string Arguments)>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in output)
        {
            if (item is not JsonObject o) continue; string? type = o["type"]?.ToString();
            if (type == "message" && o["content"] is JsonArray bs) foreach (var b in bs) if (b?["type"]?.ToString() == "output_text") text.Append(b["text"]?.ToString());
            if (type == "reasoning" && o["summary"] is JsonArray ss) foreach (var s in ss) reasoning.Append(s?["text"]?.ToString());
            if (type != "function_call") continue;
            string id = o["call_id"]?.ToString() ?? "", name = o["name"]?.ToString() ?? "", args = o["arguments"]?.ToString() ?? "";
            if ((strictId ? !ValidId(id) : string.IsNullOrWhiteSpace(id)) || !seen.Add(id) || !allowed.Contains(name)) throw new UpstreamException(502, $"{provider} 返回了无效或未声明的工具调用。");
            try { args = CheckArguments(args, canonicalizeArgs); } catch (Exception ex) when (ex is JsonException or ArgumentException) { throw new UpstreamException(502, $"{provider} 返回的工具参数无效，未发送给客户端执行。"); }
            calls.Add((id, name, args));
        }
        ValidateCallsOutcome(req, text.Length, calls, provider, false); return (text.ToString(), reasoning.ToString(), calls);
    }

    public static void ValidateCallsOutcome(JsonObject req, int textLen, IReadOnlyList<(string Id, string Name, string Arguments)> calls, string provider, bool nestedChoice)
    {
        if (calls.Count > 16 || req["parallel_tool_calls"]?.ToString() == "false" && calls.Count > 1) throw new UpstreamException(502, $"{provider} 返回的工具调用数量超过允许范围。");
        var choice = req["tool_choice"]; string? wanted = choice is JsonObject sel ? (nestedChoice ? sel["function"]?["name"] : sel["name"])?.ToString() : null;
        if (choice?.ToString() == "none" && calls.Count > 0 || choice?.ToString() == "required" && calls.Count == 0 || wanted != null && (calls.Count == 0 || calls.Any(c => c.Name != wanted))) throw new UpstreamException(502, $"{provider} 返回的工具调用未遵循 tool_choice。");
        if (textLen == 0 && calls.Count == 0) throw new UpstreamException(502, $"{provider} 未返回正文或工具调用。");
    }
}

internal sealed class OpenAiStreamResult(string provider, bool acceptBareReasoning = false)
{
    private sealed class Call { public string Id = "", Name = ""; public readonly StringBuilder Args = new(); }
    private readonly StringBuilder text = new(), reasoning = new();
    private SortedDictionary<int, Call>? calls; private JsonObject? usage; private string? finish;

    public (string Text, string Reasoning, bool GotFinish) Add(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var r = new Utf8JsonReader(utf8); if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new JsonException();
            bool sawChoices = false, gotFin = false; string dt = "", dr = "";
            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
            {
                if (r.ValueTextEquals("usage"u8)) { if (!r.Read()) throw new JsonException(); if (r.TokenType == JsonTokenType.StartObject) usage = JsonNode.Parse(ref r) as JsonObject; else r.Skip(); continue; }
                if (!r.ValueTextEquals("choices"u8)) { Skip(ref r); continue; }
                if (!r.Read() || r.TokenType != JsonTokenType.StartArray) throw new JsonException();
                sawChoices = true; int choiceCount = 0;
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    if (++choiceCount > 1 || r.TokenType != JsonTokenType.StartObject) throw new JsonException();
                    bool sawIdx = false, sawDelta = false, hasTools = false; string? frameFin = null;
                    while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                    {
                        if (r.ValueTextEquals("index"u8)) { if (!r.Read() || r.TokenType != JsonTokenType.Number || !r.TryGetInt32(out int ix) || ix != 0) throw new JsonException(); sawIdx = true; }
                        else if (r.ValueTextEquals("finish_reason"u8)) frameFin = ReadStr(ref r);
                        else if (r.ValueTextEquals("delta"u8))
                        {
                            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) throw new JsonException(); sawDelta = true;
                            // DeepAI / OpenRouter backends may emit reasoning in either reasoning_content or reasoning.
                            string rc = "", rb = ""; bool badBare = false;
                            while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                            {
                                if (r.ValueTextEquals("content"u8)) dt = ReadStr(ref r);
                                else if (r.ValueTextEquals("reasoning_content"u8)) rc = ReadStr(ref r);
                                else if (acceptBareReasoning && r.ValueTextEquals("reasoning"u8)) { if (!r.Read()) throw new JsonException(); if (r.TokenType == JsonTokenType.String) rb = r.GetString()!; else if (r.TokenType != JsonTokenType.Null) { r.Skip(); badBare = true; } }
                                else if (r.ValueTextEquals("tool_calls"u8)) { if (!r.Read()) throw new JsonException(); if (r.TokenType == JsonTokenType.Null) continue; if (r.TokenType != JsonTokenType.StartArray) throw new JsonException(); hasTools = true; AddCalls(JsonNode.Parse(ref r) as JsonArray ?? throw new JsonException()); }
                                else Skip(ref r);
                            }
                            if (rc.Length == 0 && badBare) throw new JsonException(); dr = rc.Length > 0 ? rc : rb;
                        }
                        else Skip(ref r);
                    }
                    if (!sawIdx || !sawDelta || finish != null && (dt.Length > 0 || dr.Length > 0 || hasTools)) throw new JsonException();
                    text.Append(dt); reasoning.Append(dr); if (text.Length + reasoning.Length > 2 * 1024 * 1024) throw new JsonException();
                    if (!string.IsNullOrEmpty(frameFin)) { if (finish != null) throw new JsonException(); finish = frameFin; gotFin = true; }
                }
            }
            if (!sawChoices) throw new JsonException(); return (dt, dr, gotFin);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { throw new UpstreamException(502, $"{provider} 返回了无效的对话数据帧。"); }
    }

    private static void Skip(ref Utf8JsonReader r) { if (!r.Read()) throw new JsonException(); r.Skip(); }
    private static string ReadStr(ref Utf8JsonReader r) => !r.Read() ? throw new JsonException() : r.TokenType == JsonTokenType.Null ? "" : r.TokenType == JsonTokenType.String ? r.GetString()! : throw new JsonException();

    private void AddCalls(JsonArray arr)
    {
        var map = calls ??= new();
        foreach (var node in arr)
        {
            if (node is not JsonObject c || c["index"] is not JsonValue iv || !iv.TryGetValue<int>(out int key) || key is < 0 or >= 16) throw new JsonException();
            if (c["type"] != null && (Str(c["type"]) ?? throw new JsonException()) != "function") throw new JsonException();
            if (!map.TryGetValue(key, out var st)) map.Add(key, st = new());
            string id = c["id"] == null ? "" : Str(c["id"]) ?? throw new JsonException();
            var fn = c["function"] == null ? null : c["function"] as JsonObject ?? throw new JsonException();
            string name = fn?["name"] == null ? "" : Str(fn["name"]) ?? throw new JsonException(), args = fn?["arguments"] == null ? "" : Str(fn["arguments"]) ?? throw new JsonException();
            if (id.Length > 0) { if (st.Id.Length > 0 && st.Id != id) throw new JsonException(); st.Id = id; }
            if (name.Length > 0) { if (st.Name.Length > 0 && st.Name != name) throw new JsonException(); st.Name = name; }
            st.Args.Append(args); if (st.Id.Length > 256 || st.Name.Length > 64 || st.Args.Length > 262144) throw new JsonException();
        }
    }

    public (string Text, string Reasoning, List<(string Id, string Name, string Arguments)> Calls, string FinishReason, JsonObject? Usage) Complete(JsonObject req)
    {
        if (finish is not ("stop" or "tool_calls" or "length")) throw new UpstreamException(502, $"{provider} 对话未正常完成，未下发工具调用。");
        var allowed = new HashSet<string>((req["tools"] as JsonArray ?? []).Select(t => t?["function"]?["name"]?.ToString() ?? ""), StringComparer.Ordinal);
        var result = new List<(string Id, string Name, string Arguments)>(); var ids = new HashSet<string>(StringComparer.Ordinal);
        if (calls != null) foreach (var (index, c) in calls) { if (index != result.Count || !OpenAiProtocol.ValidId(c.Id) || !ids.Add(c.Id) || !allowed.Contains(c.Name)) throw new UpstreamException(502, $"{provider} 返回了无效或未声明的工具调用。"); string args; try { args = OpenAiProtocol.CheckArguments(c.Args.ToString()); } catch (Exception ex) when (ex is ArgumentException or JsonException) { throw new UpstreamException(502, $"{provider} 工具参数不完整或无效，未发送给客户端执行。"); } result.Add((c.Id, c.Name, args)); }
        if ((result.Count > 0) != (finish == "tool_calls")) throw new UpstreamException(502, $"{provider} 工具调用数量或结束标记无效。");
        OpenAiProtocol.ValidateCallsOutcome(req, text.Length, result, provider, true); return (text.ToString(), reasoning.ToString(), result, finish, usage);
    }
}
