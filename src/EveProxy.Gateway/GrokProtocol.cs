namespace EveProxy.Gateway;

public sealed record GrokCall(string Id, string Name, string Arguments);
public sealed record GrokCompletion(string Text, string Reasoning, IReadOnlyList<GrokCall> Calls, JsonObject Response);

public sealed class GrokReplayCache
{
    private sealed record Entry(JsonArray Output, DateTimeOffset Expires, int Bytes);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal); private int size;
    private static string Key(JsonObject req, IReadOnlyList<GrokCall> calls) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(req["model"] + "\n" + req["instructions"] + "\n" + req["input"]?.ToJsonString() + "\n" + JsonSerializer.Serialize(calls.Select(c => new { c.Id, c.Name, Arguments = GrokProtocol.Arguments(c.Arguments) })))));
    public JsonArray Get(JsonObject req, IReadOnlyList<GrokCall> calls) => entries.TryGetValue(Key(req, calls), out var e) && e.Expires > DateTimeOffset.UtcNow ? (JsonArray)e.Output.DeepClone() : throw new ArgumentException("Grok 工具上下文已过期、服务已重启或历史被改写，请在客户端新建会话后重试。");
    public void Clear() { entries.Clear(); size = 0; }

    public void Save(JsonObject req, GrokCompletion comp)
    {
        if (comp.Calls.Count == 0 || comp.Response["output"] is not JsonArray output) return;
        int bytes = Encoding.UTF8.GetByteCount(output.ToJsonString()); if (bytes > 4 * 1024 * 1024) throw new UpstreamException(502, "Grok 工具上下文过大，请新建会话后重试。");
        foreach (string old in entries.Where(p => p.Value.Expires <= DateTimeOffset.UtcNow).Select(p => p.Key).ToArray()) { size -= entries[old].Bytes; entries.Remove(old); }
        while (entries.Count >= 128 || size + bytes > 16 * 1024 * 1024) { string old = entries.Keys.First(); size -= entries[old].Bytes; entries.Remove(old); }
        string key = Key(req, comp.Calls); if (entries.Remove(key, out var prev)) size -= prev.Bytes;
        entries[key] = new((JsonArray)output.DeepClone(), DateTimeOffset.UtcNow.AddMinutes(30), bytes); size += bytes;
    }
}

public static class GrokProtocol
{
    // Preset catalog from Cherry Studio v2.1.6, not a guarantee of an account's entitlement.
    public static readonly string[] Models = ["grok-build", "grok-4.7", "grok-4.5", "grok-4.20-0309-reasoning", "grok-composer-2.5-fast"];
    public static bool Streaming(JsonElement input) => OpenAiProtocol.Streaming(input);
    internal static string Arguments(string v) => OpenAiProtocol.CheckArguments(v, canonicalize: true);
    private static string Content(JsonElement msg) => OpenAiProtocol.ExtractElementText(msg, false, "Grok Chat Completions 适配暂仅支持文本，图片、音频和文件请勿传入。");
    public static string Model(JsonElement input) { Arg(Prop(input, "model", JsonValueKind.String, out var m), "请填写 Grok 模型名。"); string v = m.GetString()!; if (v.StartsWith("grok-cli/", StringComparison.Ordinal)) v = v[9..]; Arg(Models.Contains(v, StringComparer.Ordinal), "当前 Grok 预设目录不包含该模型，请使用本地 /v1/models 返回的名称。"); return v; }

    public static JsonObject Chat(JsonElement input, GrokReplayCache replay)
    {
        var req = new JsonObject { ["model"] = Model(input), ["input"] = new JsonArray() };
        Arg(!input.TryGetProperty("functions", out _) && !input.TryGetProperty("function_call", out _), "请使用 tools/tool_choice 工具协议。");
        Arg(!input.TryGetProperty("n", out var n) || n.TryGetInt32(out int num) && num == 1, "Grok 每次仅支持一个回答。");
        Arg(Prop(input, "messages", JsonValueKind.Array, out var messages) && messages.GetArrayLength() > 0, "messages 不能为空。");
        // Hoist instructions before computing replay keys; caller history must match the original request.
        var instructions = new List<string>(); foreach (var m in messages.EnumerateArray()) if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("role", out var r) && r.ToString() is "system" or "developer") instructions.Add(Content(m));
        if (instructions.Count > 0) req["instructions"] = string.Join("\n\n", instructions);
        var turns = (JsonArray)req["input"]!; HashSet<string>? pending = null, allIds = null;
        foreach (var m in messages.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("role", out var r)) throw new ArgumentException("消息缺少 role。");
            string name = r.ToString(); if (name is "system" or "developer") continue;
            if (name == "tool") { Arg(Prop(m, "tool_call_id", JsonValueKind.String, out var id) && (pending?.Remove(id.GetString()!) ?? false), "工具结果的 tool_call_id 无法对应尚待返回的调用。"); turns.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = id.GetString(), ["output"] = Content(m) }); continue; }
            Arg((pending?.Count ?? 0) == 0, "请先回传上一轮全部工具执行结果。"); Arg(name is "user" or "assistant", "不支持的消息角色。");
            if (m.TryGetProperty("tool_calls", out var hist) && hist.ValueKind != JsonValueKind.Null)
            {
                Arg(name == "assistant" && hist.ValueKind == JsonValueKind.Array && hist.GetArrayLength() is >= 1 and <= 16, "历史工具调用格式无效。"); var calls = new List<GrokCall>();
                foreach (var c in hist.EnumerateArray()) { var fn = c.GetProperty("function"); string id = c.GetProperty("id").GetString()!, tool = fn.GetProperty("name").GetString()!; Arg(c.GetProperty("type").GetString() == "function" && !string.IsNullOrWhiteSpace(id) && (allIds ??= new(StringComparer.Ordinal)).Add(id) && OpenAiProtocol.ValidName(tool), "历史工具名称或 ID 无效。"); calls.Add(new(id, tool, Arguments(fn.GetProperty("arguments").GetString()!))); (pending ??= new(StringComparer.Ordinal)).Add(id); }
                foreach (var item in replay.Get(req, calls)) turns.Add(item?.DeepClone());
            }
            else turns.Add(new JsonObject { ["role"] = name, ["content"] = Content(m) });
        }
        Arg((pending?.Count ?? 0) == 0, "历史工具调用缺少执行结果。"); Arg(turns.Count > 0, "至少需要一条用户或助手消息。");
        if (input.TryGetProperty("tools", out var tools) && tools.ValueKind != JsonValueKind.Null)
        {
            Arg(tools.ValueKind == JsonValueKind.Array, "tools 应为数组。"); var defs = new JsonArray(); var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in tools.EnumerateArray()) { Arg(t.GetProperty("type").GetString() == "function", "Chat Completions 仅接受客户端 function 工具。"); var fn = JsonSerializer.Deserialize<JsonObject>(t.GetProperty("function"))!; Arg(OpenAiProtocol.ValidName(Str(fn["name"]) ?? "") && names.Add(Str(fn["name"])!), "工具名无效或重复。"); fn["type"] = "function"; defs.Add(fn); }
            req["tools"] = defs;
            if (input.TryGetProperty("tool_choice", out var ch) && ch.ValueKind != JsonValueKind.Null)
            {
                if (ch.ValueKind == JsonValueKind.String && ch.GetString() is "auto" or "none" or "required") req["tool_choice"] = ch.GetString();
                else if (ch.ValueKind == JsonValueKind.Object && ch.GetProperty("type").GetString() == "function" && names.Contains(ch.GetProperty("function").GetProperty("name").GetString()!)) req["tool_choice"] = new JsonObject { ["type"] = "function", ["name"] = ch.GetProperty("function").GetProperty("name").GetString() };
                else throw new ArgumentException("tool_choice 格式无效或工具未声明。");
                Arg(req["tool_choice"]?.ToString() != "required" || names.Count > 0, "required 需要至少一个工具。");
            }
        }
        else Arg(!input.TryGetProperty("tool_choice", out var ac) || ac.ValueKind == JsonValueKind.Null || ac.ToString() is "none" or "auto", "tool_choice 指定了工具，但 tools 为空。");
        if (input.TryGetProperty("parallel_tool_calls", out var mul)) req["parallel_tool_calls"] = mul.GetBoolean();
        if (input.TryGetProperty("reasoning_effort", out var eff)) req["reasoning"] = new JsonObject { ["effort"] = eff.GetString() };
        if (input.TryGetProperty("max_tokens", out var max) || input.TryGetProperty("max_completion_tokens", out max)) req["max_output_tokens"] = max.GetInt32();
        if (input.TryGetProperty("temperature", out var temp)) req["temperature"] = temp.GetDouble();
        if (input.TryGetProperty("top_p", out var tp)) req["top_p"] = tp.GetDouble();
        if (input.TryGetProperty("response_format", out var fmt) && fmt.ValueKind != JsonValueKind.Null) req["text"] = new JsonObject { ["format"] = JsonSerializer.Deserialize<JsonNode>(fmt) };
        return Rewrite(req);
    }

    public static JsonObject Native(JsonElement input)
    {
        var req = OpenAiProtocol.Mutable(input); req["model"] = Model(input);
        Arg(req["previous_response_id"] == null, "Grok 本地适配使用无存储模式，请发送完整 input 历史，不使用 previous_response_id。");
        if (Str(req["input"]) is { } p) req["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = p });
        var turns = req["input"] as JsonArray ?? throw new ArgumentException("Responses input 不能为空。"); Arg(turns.Count > 0, "Responses input 不能为空。");
        var instructions = new List<string>(); if (Str(req["instructions"]) is { } t) instructions.Add(t);
        for (int i = 0; i < turns.Count;)
        {
            var turn = turns[i];
            if (turn?["role"]?.ToString() is "system" or "developer") { var c = turn["content"]; instructions.Add(c is JsonArray bs ? string.Join('\n', bs.Select(b => b?["text"]?.ToString() ?? "")) : c?.ToString() ?? ""); turns.RemoveAt(i); continue; }
            if (turn?["type"]?.ToString() == "reasoning" && string.IsNullOrEmpty(turn["encrypted_content"]?.ToString())) { turns.RemoveAt(i); continue; }
            i++;
        }
        if (instructions.Count > 0) req["instructions"] = string.Join("\n\n", instructions);
        return Rewrite(req);
    }

    private static JsonObject Rewrite(JsonObject req)
    {
        string model = req["model"]!.ToString();
        if (model is "grok-build" or "grok-composer-2.5-fast" or "grok-4.20-0309-reasoning") req.Remove("reasoning");
        else if (req["reasoning"] is JsonObject r && r["effort"] != null) { string eff = r["effort"]!.ToString(); Arg(eff is "low" or "medium" or "high" || model == "grok-4.7" && eff == "xhigh", $"{model} 不支持指定的 reasoning.effort；该模型不能关闭思考，请使用 low、medium、high" + (model == "grok-4.7" ? " 或 xhigh。" : "。")); }
        OpenAiProtocol.EnsureEncryptedReasoningInclude(req); req.Remove("prompt_cache_retention"); return req;
    }

    public static GrokCompletion Complete(JsonObject req, JsonObject resp) { var (t, r, c) = OpenAiProtocol.ValidateResponsesOutput(req, resp, "Grok", false, true, false); return new(t, r, c.Select(x => new GrokCall(x.Id, x.Name, x.Arguments)).ToArray(), resp); }
}
