namespace EveProxy.Gateway;

public sealed record QingyanToolCall(string Id, string Name, string Arguments);

// Prompt-based function calling for the web channel. Tools are executed only by the API client.
public sealed class QingyanTools
{
    private const string Open = "[function_calls]", Close = "[/function_calls]";
    // Undo cosmetic changes the web page or model makes to the markers: escaped or full-width
    // brackets, full-width colons, spacing and Markdown code fences. Argument JSON is left as is.
    private static readonly Regex Marker = new(@"\\?[\[【［]\s*(?<close>/)?\s*(?:(?<block>function\\?_calls)|call\s*(?:[:：]\s*(?<name>[A-Za-z0-9_\\-]{1,80}?))?)\s*\\?[\]】］]", RegexOptions.CultureInvariant);
    private static readonly Regex Fence = new(@"^[ \t]*```[A-Za-z0-9_-]*[ \t]*\r?$\n?", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private readonly Dictionary<string, JsonElement> tools = new(StringComparer.Ordinal);
    // Per message: role, canonical form for continuation keys, and the tagged transcript segment.
    private readonly List<(string Role, string Canonical, string Segment)> entries = [];
    private string choice = "auto", forcedName = ""; private bool parallel = true;

    public bool Enabled => tools.Count > 0 && choice != "none";
    public string Prompt { get; private set; } = "";
    public int Count => entries.Count;
    public string Role(int index) => entries[index].Role;
    // Identifies "this tool catalog plus the first count messages", so a later request extending
    // the same history can continue the upstream conversation instead of resending everything.
    public string Key(int count) => Hash(entries.Take(count).Select(e => e.Canonical));
    public string ReplyKey(string reply, IReadOnlyList<QingyanToolCall> calls) => Hash(entries.Select(e => e.Canonical).Append(Canonical("assistant", calls.Count > 0 ? "" : reply, string.Concat(calls.Select(c => CallText(c.Name, c.Arguments))))));
    // A reply that cannot become a tool block may be streamed before it is complete.
    // Escaped, full-width or fenced markers are only recognisable once they are complete.
    internal bool StreamsAsText(StringBuilder replySoFar) => !Enabled || StreamsAsText(replySoFar.ToString(0, Math.Min(replySoFar.Length, 64)));
    public bool StreamsAsText(string replySoFar) { if (!Enabled) return true; if (choice == "required") return false; string s = Normalize(replySoFar); return s.Length > 0 && !Open.StartsWith(s.Length > Open.Length ? s[..Open.Length] : s, StringComparison.Ordinal) && !("\\【［`".Contains(s[0]) && s.Length < 32); }
    private static string Canonical(string role, string text, string calls) => role + "\u0001" + text.Trim() + "\u0001" + calls;
    private static string CallText(string name, string args) => "[call:" + name + "]" + args + "[/call]\n";
    internal static string Normalize(string reply) => Marker.Replace(Fence.Replace(reply, ""), m => m.Groups["block"].Success ? (m.Groups["close"].Success ? Close : Open) : m.Groups["close"].Success ? "[/call]" : m.Groups["name"].Success ? "[call:" + m.Groups["name"].Value.Replace("\\", "") + "]" : m.Value).Trim();
    private static string Content(JsonElement msg, bool allowEmpty) => OpenAiProtocol.ExtractElementText(msg, allowEmpty, "清言当前版本只支持文本内容，不支持图片、音频或文件。");
    private static bool ValidId(string v) => v.Length is > 0 and <= 128 && v.All(c => c is >= '!' and <= '~' && c is not ('[' or ']'));
    private static UpstreamException Fail(string msg) => new(502, msg);

    // Only the messages after a continued conversation's last assistant reply.
    public string Continuation(int from)
    {
        if (from == entries.Count - 1 && entries[from].Role == "user" && !Enabled) return entries[from].Segment[(entries[from].Segment.IndexOf('\n') + 1)..].TrimEnd('\n');
        var sb = new StringBuilder(); for (int i = from; i < entries.Count; i++) sb.Append(entries[i].Segment);
        if (Enabled) sb.Append("继续沿用本会话前面约定的工具调用协议与工具目录：需要工具就只输出完整调用块，画图也必须调用列表中的工具而不是清言自带画图；不需要工具时直接回答用户。\n[assistant]\n");
        return sb.ToString();
    }

    private string Hash(IEnumerable<string> canonical) { var sb = new StringBuilder(choice).Append('\u0002').Append(forcedName).Append('\u0002').Append(parallel); foreach (var t in tools) sb.Append('\u0002').Append(t.Key).Append('\u0001').Append(t.Value.GetRawText()); foreach (var c in canonical) sb.Append('\u0003').Append(c); return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))); }

    public static QingyanTools Prepare(JsonElement input)
    {
        Arg(input.ValueKind == JsonValueKind.Object, "请求必须是 JSON 对象。");
        Arg(input.TryGetProperty("model", out var m) && m.ToString() == "qingyan-default", "清言当前支持的模型为 qingyan-default，代表网页端默认模式。");
        Arg(!input.TryGetProperty("functions", out _) && !input.TryGetProperty("function_call", out _), "清言工具调用请使用 tools 和 tool_choice 协议，不支持旧 functions 协议。");
        Arg(!input.TryGetProperty("response_format", out var fmt) || fmt.ValueKind == JsonValueKind.Null || fmt.ValueKind == JsonValueKind.Object && fmt.TryGetProperty("type", out var ft) && ft.ToString() == "text", "清言当前版本暂不支持结构化输出约束。");
        Arg(!input.TryGetProperty("n", out var cnt) || cnt.TryGetInt32(out int num) && num == 1, "清言每次仅支持一个回答。");
        var plan = new QingyanTools(); plan.ReadTools(input);
        Arg(Prop(input, "messages", JsonValueKind.Array, out var messages) && messages.GetArrayLength() > 0, "messages 不能为空。");
        var transcript = new StringBuilder(); var calls = new Dictionary<string, string>(StringComparer.Ordinal); var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in messages.EnumerateArray())
        {
            if (msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("role", out var role)) throw new ArgumentException("消息缺少有效的 role。");
            string name = role.ToString();
            if (name == "tool") { Arg(Prop(msg, "tool_call_id", JsonValueKind.String, out var cid) && pending.Remove(cid.GetString()!), "工具结果的 tool_call_id 未对应尚待返回的调用，或结果重复。"); string id = cid.GetString()!, res = Content(msg, false), seg = $"[TOOL_RESULT for {id}] ({calls[id]})\n{res}\n\n"; transcript.Append(seg); plan.entries.Add(("tool", "tool\u0001" + id + "\u0001" + res.Trim(), seg)); continue; }
            Arg(pending.Count == 0, "继续对话前，请先提供上一轮全部工具调用的结果。"); Arg(name is "system" or "developer" or "user" or "assistant", "不支持的消息角色。");
            bool hasCalls = msg.TryGetProperty("tool_calls", out var hist) && hist.ValueKind != JsonValueKind.Null; Arg(!hasCalls || name == "assistant", "只有 assistant 消息可以包含 tool_calls。");
            string text = Content(msg, name == "assistant" && hasCalls); int start = transcript.Length;
            if (messages.GetArrayLength() > 1 || hasCalls) transcript.Append('[').Append(name).Append("]\n");
            transcript.Append(text); var rendered = new StringBuilder();
            if (hasCalls)
            {
                Arg(hist.ValueKind == JsonValueKind.Array && hist.GetArrayLength() is >= 1 and <= 16, "历史 tool_calls 必须为 1–16 个调用。"); transcript.Append('\n').Append(Open).Append('\n');
                foreach (var c in hist.EnumerateArray()) { if (!Prop(c, "id", JsonValueKind.String, out var iv) || !ValidId(iv.GetString()!) || !c.TryGetProperty("type", out var k) || k.ToString() != "function" || !Prop(c, "function", JsonValueKind.Object, out var fn) || !Prop(fn, "name", JsonValueKind.String, out var tn) || !OpenAiProtocol.ValidName(tn.GetString()!) || !Prop(fn, "arguments", JsonValueKind.String, out var av)) throw new ArgumentException("历史工具调用格式无效。"); string id = iv.GetString()!, tool = tn.GetString()!; Arg(calls.TryAdd(id, tool), "历史工具调用 ID 重复。"); pending.Add(id); rendered.Append(CallText(tool, OpenAiProtocol.CheckArguments(av.GetString()!, canonicalize: true))); }
                transcript.Append(rendered).Append(Close);
            }
            if (messages.GetArrayLength() > 1 || hasCalls) transcript.Append("\n\n");
            plan.entries.Add((name, Canonical(name, hasCalls ? "" : text, rendered.ToString()), messages.GetArrayLength() > 1 || hasCalls ? transcript.ToString(start, transcript.Length - start) : "[" + name + "]\n" + text + "\n\n"));
        }
        Arg(pending.Count == 0, "历史工具调用缺少执行结果。"); Arg(!string.IsNullOrWhiteSpace(transcript.ToString()), "消息内容不能为空。");
        if (!plan.Enabled) { plan.Prompt = transcript.ToString(); return plan; }
        string first = plan.tools.Keys.First();
        var sb = new StringBuilder("你正在继续下面的对话。客户端提供了外部工具，工具由客户端执行。需要搜索时应调用列表中的搜索工具，不要用清言内置搜索替代；需要画图、生成或修改图片时必须调用列表中的对应工具，不要使用清言自带的画图功能；也不要声称已经执行未返回结果的调用。\n\n");
        sb.Append(transcript).Append($"\n工具调用协议：\n需要工具时，整条回复只输出以下格式的完整块，不要放在 Markdown 代码块里，不要输出旁白：\n{Open}\n[call:列表中的实际工具名]{{\"参数名\":\"参数值\"}}[/call]\n{Close}\n例如调用 {first} 时，第二行以 [call:{first}] 开头，紧跟参数 JSON 对象，再写 [/call]。方括号原样输出，不要转义，不要改写成 name/arguments 结构的 JSON。\n工具名必须与目录完全一致。参数必须为 JSON 对象，遵循参数 schema，不得漏掉 required 字段。一次多个调用可在同一个块内使用多对 [call:...]...[/call]。工具结果以 [TOOL_RESULT for 调用ID] (工具名) 回传；收到结果后再回答或发起下一次调用。不要自行编造工具结果。\n");
        if (!plan.parallel) sb.Append("本次最多调用一个工具。\n");
        if (plan.choice == "required") sb.Append("本次必须调用至少一个工具，不能直接给出最终答案。\n");
        if (plan.forcedName.Length > 0) sb.Append("本次必须调用指定工具：").Append(plan.forcedName).Append("，不可调用其他工具。\n");
        sb.Append("可用工具目录（function 的 name、description、parameters）：\n"); foreach (var tool in plan.tools.Values) sb.AppendLine(JsonSerializer.Serialize(tool, UpstreamJson));
        sb.Append("\n现在继续最后一条消息。需要工具就输出完整调用块；不需要工具时直接回答用户，不要复述对话或工具说明。\n[assistant]\n");
        plan.Prompt = sb.ToString(); return plan;
    }

    private void ReadTools(JsonElement input)
    {
        if (input.TryGetProperty("tools", out var defs) && defs.ValueKind != JsonValueKind.Null)
        {
            Arg(defs.ValueKind == JsonValueKind.Array, "tools 应为数组。");
            foreach (var d in defs.EnumerateArray()) { if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("type", out var t) || t.ToString() != "function" || !Prop(d, "function", JsonValueKind.Object, out var fn) || !Prop(fn, "name", JsonValueKind.String, out var n) || !OpenAiProtocol.ValidName(n.GetString()!)) throw new ArgumentException("工具需要 type=function 和有效的 function.name（1–64 位字母、数字、下划线或连字符）。"); Arg(!fn.TryGetProperty("parameters", out var s) || s.ValueKind == JsonValueKind.Object, "工具 parameters 必须为 JSON Schema 对象。"); Arg(tools.TryAdd(n.GetString()!, fn.Clone()), "工具名称不能重复。"); }
        }
        if (input.TryGetProperty("tool_choice", out var sel) && sel.ValueKind != JsonValueKind.Null)
        {
            if (sel.ValueKind == JsonValueKind.String && sel.GetString() is "none" or "auto" or "required") choice = sel.GetString()!;
            else if (sel.ValueKind == JsonValueKind.Object && sel.TryGetProperty("type", out var t) && t.ToString() == "function" && Prop(sel, "function", JsonValueKind.Object, out var fn) && Prop(fn, "name", JsonValueKind.String, out var n) && tools.ContainsKey(n.GetString()!)) { choice = "required"; forcedName = n.GetString()!; }
            else throw new ArgumentException("tool_choice 应为 auto、none、required，或本次工具目录中的指定 function。");
        }
        Arg(choice != "required" || tools.Count > 0, "tool_choice 要求调用工具，但 tools 为空。");
        if (input.TryGetProperty("parallel_tool_calls", out var mul)) parallel = mul.ValueKind is JsonValueKind.True or JsonValueKind.False ? mul.GetBoolean() : throw new ArgumentException("parallel_tool_calls 应为布尔值。");
    }

    public IReadOnlyList<QingyanToolCall> Parse(string reply)
    {
        if (!Enabled) return [];
        string text = Normalize(reply);
        if (!text.StartsWith(Open, StringComparison.Ordinal)) return choice == "required" || text.Contains(Open, StringComparison.Ordinal) || text.Contains("[call:", StringComparison.Ordinal) || text.Contains(Close, StringComparison.Ordinal) ? throw Fail("清言未按要求返回完整工具调用块，请重试或切换模型通道。") : [];
        // A block whose last call is complete but whose closing tag is missing is still unambiguous.
        if (!text.EndsWith(Close, StringComparison.Ordinal) && text.EndsWith("[/call]", StringComparison.Ordinal)) text += Close;
        if (!text.EndsWith(Close, StringComparison.Ordinal)) throw Fail("清言工具调用块不完整，未发送给客户端执行。");
        var calls = new List<QingyanToolCall>(); var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string name, JsonElement args)
        {
            if (!tools.TryGetValue(name, out var def) || forcedName.Length > 0 && name != forcedName) throw Fail("清言返回了工具目录之外或未按指定选择的工具，未执行。");
            if (args.ValueKind != JsonValueKind.Object) throw Fail("工具参数必须为 JSON 对象。");
            if (def.TryGetProperty("parameters", out var schema) && !Matches(args, schema)) throw Fail("清言返回的工具参数不符合声明的 schema，未发送给客户端执行。");
            string ser = JsonSerializer.Serialize(args); if (seen.Add(name + "\0" + ser)) calls.Add(new("call_" + Guid.NewGuid().ToString("N"), name, ser));
            if (calls.Count > 16 || !parallel && calls.Count > 1) throw Fail("清言返回的工具调用数量超过本次允许范围。");
        }
        int pos = Open.Length, end = text.Length - Close.Length; void Skip() { while (pos < end && char.IsWhiteSpace(text[pos])) pos++; }
        Skip();
        // Models often write the familiar JSON shape inside the block instead of [call:...] pairs.
        if (pos < end && (text[pos] == '{' || text[pos] == '[' && !text.AsSpan(pos, end - pos).StartsWith("[call:", StringComparison.Ordinal)))
        { try { using var json = JsonDocument.Parse(text[pos..end]); foreach (var it in json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement.EnumerateArray().ToArray() : [json.RootElement]) Add(JsonCall(it, out var a), a); } catch (JsonException) { throw Fail("清言返回了无效的工具调用 JSON，未发送给客户端执行。"); } }
        else while (pos < end)
        {
            Skip(); if (pos == end) break; if (!text.AsSpan(pos, end - pos).StartsWith("[call:", StringComparison.Ordinal)) throw Fail("清言工具调用格式无效，未执行。");
            int nameEnd = text.IndexOf(']', pos + 6); if (nameEnd < 0 || nameEnd >= end) throw Fail("清言工具名不完整。");
            string name = text[(pos + 6)..nameEnd].Trim(); pos = nameEnd + 1; Skip(); int jsonEnd = ObjectEnd(text, pos, end);
            try { using var json = JsonDocument.Parse(text[pos..jsonEnd]); Add(name, json.RootElement); } catch (JsonException) { throw Fail("清言返回了无效的工具参数 JSON，未发送给客户端执行。"); }
            pos = jsonEnd; Skip(); if (!text.AsSpan(pos, end - pos).StartsWith("[/call]", StringComparison.Ordinal)) throw Fail("清言工具调用缺少结束标记，未执行。"); pos += 7;
        }
        return calls.Count > 0 ? calls : throw Fail("清言返回了空工具调用块。");
    }

    // {"name":..,"arguments":{..} or "{..}"}, also nested under "function"; "parameters"/"args" accepted.
    private static string JsonCall(JsonElement item, out JsonElement args)
    {
        if (Prop(item, "function", JsonValueKind.Object, out var inner)) item = inner;
        if (!Prop(item, "name", JsonValueKind.String, out var n)) throw Fail("清言工具调用 JSON 缺少工具名。");
        args = default; foreach (string k in new[] { "arguments", "parameters", "args" }) if (item.TryGetProperty(k, out var v)) { args = v; break; }
        if (args.ValueKind == JsonValueKind.Undefined) args = JsonDocument.Parse("{}").RootElement;
        else if (args.ValueKind == JsonValueKind.String) { try { args = JsonDocument.Parse(args.GetString()!).RootElement; } catch (JsonException) { throw Fail("清言返回了无效的工具参数 JSON，未发送给客户端执行。"); } }
        return n.GetString()!.Trim();
    }

    private static int ObjectEnd(string text, int start, int end)
    {
        if (start >= end || text[start] != '{') throw Fail("清言工具参数缺少 JSON 对象。");
        int depth = 0; bool q = false, esc = false;
        for (int i = start; i < end; i++) { char c = text[i]; if (q) { if (esc) esc = false; else if (c == '\\') esc = true; else if (c == '"') q = false; continue; } if (c == '"') q = true; else if (c == '{') depth++; else if (c == '}' && --depth == 0) return i + 1; }
        throw Fail("清言工具参数 JSON 不完整，未执行。");
    }

    // Validate the JSON Schema subset commonly emitted by MCP tools, without coercing or repairing args.
    private static bool Matches(JsonElement val, JsonElement schema, int depth = 0)
    {
        if (depth > 32) return false; if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False) return schema.ValueKind == JsonValueKind.True; if (schema.ValueKind != JsonValueKind.Object) return false;
        bool Is(string? k) => k switch { "object" => val.ValueKind == JsonValueKind.Object, "array" => val.ValueKind == JsonValueKind.Array, "string" => val.ValueKind == JsonValueKind.String, "number" => val.ValueKind == JsonValueKind.Number, "integer" => val.ValueKind == JsonValueKind.Number && val.TryGetDecimal(out var d) && d == decimal.Truncate(d), "boolean" => val.ValueKind is JsonValueKind.True or JsonValueKind.False, "null" => val.ValueKind == JsonValueKind.Null, _ => false };
        if (schema.TryGetProperty("type", out var type) && (type.ValueKind == JsonValueKind.String ? !Is(type.GetString()) : type.ValueKind != JsonValueKind.Array || !type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && Is(t.GetString())))) return false;
        bool Eq(JsonElement a, JsonElement b) => a.ValueKind == b.ValueKind && (a.ValueKind == JsonValueKind.String ? a.GetString() == b.GetString() : a.GetRawText() == b.GetRawText());
        if (schema.TryGetProperty("enum", out var en) && (en.ValueKind != JsonValueKind.Array || !en.EnumerateArray().Any(v => Eq(val, v))) || schema.TryGetProperty("const", out var cv) && !Eq(val, cv)) return false;
        foreach (string k in new[] { "anyOf", "oneOf", "allOf" }) if (schema.TryGetProperty(k, out var alts) && (alts.ValueKind != JsonValueKind.Array || alts.EnumerateArray().Count(s => Matches(val, s, depth + 1)) is int m && (k == "anyOf" && m == 0 || k == "oneOf" && m != 1 || k == "allOf" && m != alts.GetArrayLength()))) return false;
        if (val.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal); bool hasP = Prop(schema, "properties", JsonValueKind.Object, out var props);
            foreach (var p in val.EnumerateObject()) { if (!names.Add(p.Name)) return false; if (hasP && props.TryGetProperty(p.Name, out var mem)) { if (!Matches(p.Value, mem, depth + 1)) return false; } else if (schema.TryGetProperty("additionalProperties", out var extra) && !Matches(p.Value, extra, depth + 1)) return false; }
            if (schema.TryGetProperty("required", out var req) && (req.ValueKind != JsonValueKind.Array || req.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.String || !names.Contains(r.GetString()!)))) return false;
        }
        if (val.ValueKind == JsonValueKind.Array && (schema.TryGetProperty("minItems", out var mi) && val.GetArrayLength() < mi.GetInt32() || schema.TryGetProperty("maxItems", out var ma) && val.GetArrayLength() > ma.GetInt32() || schema.TryGetProperty("items", out var it) && val.EnumerateArray().Any(v => !Matches(v, it, depth + 1)))) return false;
        if (val.ValueKind == JsonValueKind.String && val.GetString()!.EnumerateRunes().Count() is int runes && (schema.TryGetProperty("minLength", out var ml) && runes < ml.GetInt32() || schema.TryGetProperty("maxLength", out var xl) && runes > xl.GetInt32())) return false;
        if (val.ValueKind == JsonValueKind.Number && val.GetDouble() is double num && (schema.TryGetProperty("minimum", out var mn) && num < mn.GetDouble() || schema.TryGetProperty("maximum", out var mx) && num > mx.GetDouble() || schema.TryGetProperty("exclusiveMinimum", out var emn) && num <= emn.GetDouble() || schema.TryGetProperty("exclusiveMaximum", out var emx) && num >= emx.GetDouble())) return false;
        return true;
    }
}
