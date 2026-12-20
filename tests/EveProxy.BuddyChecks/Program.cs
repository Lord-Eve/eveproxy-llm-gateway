using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EveProxy.Core;
using EveProxy.Gateway;

int checks = await BuddyAuthChecks.RunAsync();
checks += await BuddyQueueChecks.RunAsync();
checks += await BuddyIdentityChecks.RunAsync();
checks += await BuddyPoolChecks.RunAsync();
void Check(bool value, string message) { checks++; if (!value) throw new Exception(message); }
int Port() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); int port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
Settings Fixture(string provider = Providers.CodeBuddy, int quota = 50) => new()
{
    Provider = provider, Port = Port(), HourlyQuota = quota, Accounts = [new Account { Provider = provider, Name = "模拟 Buddy", AccessToken = "fixture-buddy-access-original", RefreshToken = "fixture-buddy-refresh-original", TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), BuddyDomain = provider == Providers.CodeBuddy ? "copilot.tencent.com" : "www.workbuddy.ai", BuddyUserId = "fixture-user", BuddyRefreshExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() }]
};
JsonObject Request(bool stream = false) => JsonNode.Parse("""{"model":"deepseek-v4.1-flash","messages":[{"role":"system","content":"使用搜索结果回答，不改写规则"},{"role":"user","content":"鲸鱼是什么动物？"}],"tools":[{"type":"function","function":{"name":"mcp__exa__web_search_exa","description":"搜索资料","parameters":{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}}}],"reasoning_effort":"high"}""")!.AsObject().With("stream", stream);
HttpClient Api(Settings settings) { var api = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(settings.BaseUrl + "/"), Timeout = TimeSpan.FromSeconds(10) }; api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey); return api; }
Task<HttpResponseMessage> Send(HttpClient api, JsonObject body, string path = "chat/completions") => api.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);
void Bad(Action action, string message) { bool rejected = false; try { action(); } catch (Exception ex) when (ex is ArgumentException or JsonException) { rejected = true; } Check(rejected, message); }
var catalog = new[] { new BuddyModel("deepseek-v4.1-flash", "DeepSeek V4.1 Flash", 1000000, 128000, false, ["low", "medium", "high", "xhigh", "max"], "high") };
var prepared = BuddyProtocol.Chat(Element(Request()), catalog);
Check(prepared["thinking"]?["type"]?.ToString() == "enabled" && prepared["reasoning_effort"]?.ToString() == "high" && prepared["stream"]!.GetValue<bool>(), "DeepSeek thinking requires both explicit enablement and a supported effort.");
Check(prepared["messages"]![0]!["content"]?.ToString() == "使用搜索结果回答，不改写规则", "System instructions must be preserved exactly, without identity/content rewriting.");
var testMessage = BuddyProtocol.Chat(Element(new JsonObject { ["model"] = catalog[0].Id, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "请仅回复：连接成功" }) }), catalog);
Check(testMessage["messages"]![0]!["role"]?.ToString() == "system" && testMessage["messages"]![1]!["content"]?.ToString() == "请仅回复：连接成功", "User-only requests require a neutral leading system message without changing the user input.");
var disabled = Request().With("reasoning_effort", "none");
var longHistory = new JsonArray(); longHistory.Add(new JsonObject { ["role"] = "system", ["content"] = "保持原样" });
for (int i = 0; i < 600; i++) { longHistory.Add(new JsonObject { ["role"] = "user", ["content"] = $"第 {i} 问" }); longHistory.Add(new JsonObject { ["role"] = "assistant", ["content"] = $"第 {i} 答" }); }
longHistory.Add(new JsonObject { ["role"] = "user", ["content"] = "最后一问" });
var longPrepared = BuddyProtocol.Chat(Element(new JsonObject { ["model"] = catalog[0].Id, ["messages"] = longHistory }), catalog);
Check(longPrepared["messages"]!.AsArray().Count == 1202 && longPrepared["messages"]![1201]!["content"]?.ToString() == "最后一问", "Histories over 1000 messages must be forwarded whole instead of being refused by a local count cap.");
Bad(() => BuddyProtocol.Chat(Element(new JsonObject { ["model"] = catalog[0].Id, ["messages"] = new JsonArray() }), catalog), "Empty message lists must still fail locally.");
var noThinking = BuddyProtocol.Chat(Element(disabled), catalog);
Check(noThinking["thinking"]?["type"]?.ToString() == "disabled" && noThinking["reasoning_effort"] == null, "Explicit none must disable DeepSeek thinking without sending an invalid effort enum.");
JsonObject DefaultRequest() { var value = Request(); value.Remove("reasoning_effort"); return value; }
var effortCases = new (string[]? Supported, string? Default, string? Expected)[]
{
    (["low"], "high", "low"), (["low", "high"], "low", "low"), (["medium", "high"], "banana", "high"),
    (["medium", "low"], null, "medium"), (null, "max", "max"), ([], "max", "max"), (null, null, null), ([], null, null)
};
foreach (var effortCase in effortCases)
{
    var model = catalog[0] with { ReasoningEfforts = effortCase.Supported, DefaultReasoningEffort = effortCase.Default };
    var automatic = BuddyProtocol.Chat(Element(DefaultRequest()), [model]);
    Check(automatic["reasoning_effort"]?.ToString() == effortCase.Expected, "Automatic reasoning must use a valid catalog default, high, or the first supported strength without rejecting incomplete metadata.");
    if (effortCase.Expected == null) Check(!automatic.ContainsKey("thinking") && !automatic.ContainsKey("reasoning_effort"), "Unknown reasoning metadata must not cause an invented default thinking setting.");
    Bad(() => BuddyProtocol.Chat(Element(Request().With("reasoning_effort", "banana")), [model]), "Explicit unknown reasoning strengths must fail even when catalog metadata is absent.");
}
var explicitThinking = BuddyProtocol.Chat(Element(DefaultRequest().With("thinking", new JsonObject { ["type"] = "enabled" })), [catalog[0] with { ReasoningEfforts = [], DefaultReasoningEffort = null }]);
Check(explicitThinking["reasoning_effort"]?.ToString() == "high" && explicitThinking["thinking"]?["type"]?.ToString() == "enabled", "Explicit thinking with unknown strengths must not be rejected by an empty metadata list.");
Bad(() => BuddyProtocol.Chat(Element(Request().With("reasoning_effort", "high")), [catalog[0] with { ReasoningEfforts = ["low"], DefaultReasoningEffort = "low" }]), "An explicitly requested strength outside the declared supported list must fail.");
Bad(() => BuddyProtocol.Chat(Element(Request().With("model", "invented-model")), catalog), "Unknown models must not become invented account capabilities.");
Bad(() => BuddyProtocol.Chat(Element(Request().With("reasoning_effort", "banana")), catalog), "Unsupported reasoning strengths must fail before contacting the model.");
Bad(() => BuddyProtocol.Chat(Element(Request().With("response_format", new JsonObject { ["type"] = "json_object" })), catalog), "Unsupported structured-output constraints must not be silently ignored.");
Bad(() => BuddyProtocol.Chat(Element(Request().With("logprobs", true)), catalog), "Unsupported request parameters must fail explicitly.");
Bad(() => BuddyProtocol.Chat(Element(Request().With("messages", new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "https://fixture.example/a.png" } }) }))), catalog), "Unsupported image input must not be silently converted to text.");
Bad(() => BuddyProtocol.Responses(Element(new JsonObject { ["model"] = catalog[0].Id, ["input"] = "你好", ["previous_response_id"] = "resp_old" }), catalog), "No-storage Responses must require full input history.");
var ordinaryResponse = BuddyProtocol.Responses(Element(new JsonObject { ["model"] = catalog[0].Id, ["input"] = "你好" }), catalog);
Check(!ordinaryResponse.ContainsKey("tool_choice"), "Omitted Responses tool_choice must remain absent in the upstream Chat body.");
JsonObject NoArgumentTool() => new() { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "get_time", ["description"] = "读取当前时间" } };
var omittedParameters = BuddyProtocol.Chat(Element(Request().With("tools", new JsonArray(NoArgumentTool()))), catalog);
Check(omittedParameters["tools"]![0]!["function"]!["parameters"]?["type"]?.ToString() == "object" && omittedParameters["tools"]![0]!["function"]!["parameters"]!["properties"] is JsonObject { Count: 0 }, "Argument-free tools that omit parameters must receive an empty object schema.");
var nullParameters = NoArgumentTool(); nullParameters["function"]!["parameters"] = null;
Check(BuddyProtocol.Chat(Element(Request().With("tools", new JsonArray(nullParameters))), catalog)["tools"]![0]!["function"]!["parameters"]?["type"]?.ToString() == "object", "An explicit null parameters schema must be treated like an omitted one.");
var stringParameters = NoArgumentTool(); stringParameters["function"]!["parameters"] = "object";
Bad(() => BuddyProtocol.Chat(Element(Request().With("tools", new JsonArray(stringParameters))), catalog), "An explicit non-object parameters schema must still fail.");
var responsesTool = BuddyProtocol.Responses(Element(new JsonObject { ["model"] = catalog[0].Id, ["input"] = "现在几点", ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "get_time" }) }), catalog);
Check(responsesTool["tools"]![0]!["function"]!["parameters"]?["type"]?.ToString() == "object", "Responses argument-free tools must also receive an empty object schema.");
JsonObject ReplayedHistory(JsonArray summary) => new()
{
    ["model"] = catalog[0].Id,
    ["input"] = new JsonArray(
        new JsonObject { ["role"] = "user", ["content"] = "你好" },
        new JsonObject { ["type"] = "reasoning", ["id"] = "rs_grok", ["encrypted_content"] = "fixture-foreign-encrypted-reasoning", ["summary"] = summary },
        new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = "你好！" }) },
        new JsonObject { ["role"] = "user", ["content"] = "再说一遍" })
};
var replayed = BuddyProtocol.Responses(Element(ReplayedHistory(new JsonArray(new JsonObject { ["type"] = "summary_text", ["text"] = "先打招呼" }))), catalog);
var replayedAssistant = replayed["messages"]!.AsArray().Single(m => m?["role"]?.ToString() == "assistant")!;
Check(replayedAssistant["reasoning_content"]?.ToString() == "先打招呼" && replayedAssistant["content"]?.ToString() == "你好！" && !replayed.ToJsonString().Contains("fixture-foreign-encrypted-reasoning"), "Replayed foreign encrypted reasoning must be dropped while its readable summary is kept.");
var opaqueOnly = BuddyProtocol.Responses(Element(ReplayedHistory(new JsonArray())), catalog);
Check(opaqueOnly["messages"]!.AsArray().Single(m => m?["role"]?.ToString() == "assistant")!["reasoning_content"]?.ToString() == "" && !opaqueOnly.ToJsonString().Contains("fixture-foreign-encrypted-reasoning"), "Encrypted reasoning without a summary must be skipped instead of failing the whole conversation.");
var encryptedInclude = new JsonObject { ["model"] = catalog[0].Id, ["input"] = "你好", ["include"] = new JsonArray("reasoning.encrypted_content") };
Check(!BuddyProtocol.Responses(Element(encryptedInclude), catalog).ContainsKey("include"), "Requesting encrypted reasoning must be accepted without forwarding include upstream.");
Bad(() => BuddyProtocol.Responses(Element(new JsonObject { ["model"] = catalog[0].Id, ["input"] = "你好", ["include"] = new JsonArray("message.output_text.logprobs") }), catalog), "Other unsupported include extras must still fail explicitly.");

// Image input: base64 data URLs only, validated locally before any upstream call.
string Png(int extra = 0) { var bytes = new byte[8 + extra]; new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0); return "data:image/png;base64," + Convert.ToBase64String(bytes); }
string jpg = "data:image/jpg;base64," + Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 });
string webp = "data:image/webp;base64," + Convert.ToBase64String("RIFF\0\0\0\0WEBPVP8 "u8.ToArray());
JsonObject TextPart(string text) => new() { ["type"] = "text", ["text"] = text };
JsonObject ImagePart(string url, string? detail = null) { var image = new JsonObject { ["url"] = url }; if (detail != null) image["detail"] = detail; return new JsonObject { ["type"] = "image_url", ["image_url"] = image }; }
JsonObject UserTurn(params JsonNode[] parts) => new() { ["role"] = "user", ["content"] = new JsonArray(parts) };
JsonObject Vision(params JsonNode[] parts) => new() { ["model"] = catalog[0].Id, ["messages"] = new JsonArray(UserTurn(parts)) };
var visionModel = catalog[0] with { SupportsImages = true }; var unknownModel = catalog[0] with { SupportsImages = null };
var visionChat = BuddyProtocol.Chat(Element(Vision(TextPart("图里是什么？"), ImagePart(Png(), "auto"))), [visionModel]);
var visionParts = visionChat["messages"]![1]!["content"] as JsonArray;
Check(visionParts?.Count == 2 && visionParts[0]!["type"]?.ToString() == "text" && visionParts[0]!["text"]?.ToString() == "图里是什么？" && visionParts[1]!["type"]?.ToString() == "image_url" && visionParts[1]!["image_url"]!["url"]?.ToString() == Png() && visionParts[1]!["image_url"]!.AsObject().Count == 1, "User images must reach the upstream as ordered image_url parts with the same data URL and without the undocumented detail hint.");
Check(BuddyProtocol.Chat(Element(Vision(TextPart("鲸"), TextPart("鱼"))), catalog)["messages"]![1]!["content"]?.ToString() == "鲸鱼", "Text-only block arrays must keep their flattened string form, even for models without images.");
var shorthand = BuddyProtocol.Chat(Element(Vision(new JsonObject { ["type"] = "image_url", ["image_url"] = jpg }, ImagePart(webp))), [unknownModel]);
Check(shorthand["messages"]![1]!["content"]![0]!["image_url"]!["url"]?.ToString() == jpg.Replace("image/jpg", "image/jpeg") && shorthand["messages"]![1]!["content"]![1]!["image_url"]!["url"]?.ToString() == webp, "String image_url, image/jpg aliases and WebP must be accepted when the catalog leaves image support unstated.");
Bad(() => BuddyProtocol.Chat(Element(Vision(ImagePart(Png()))), catalog), "A model whose catalog entry declares no image support must refuse images locally.");
foreach (var (url, label) in new[] { ("https://fixture.example/a.png", "remote link"), ("data:image/gif;base64,R0lGODlhAQABAAAAACw=", "gif"), (Png().Replace("image/png", "image/jpeg"), "mismatched format"), ("data:image/png;base64,iVBORw0KGgoA AAA", "whitespace"), ("data:image/png;base64,****", "invalid base64"), ("data:image/png,iVBORw0KGgo=", "not base64"), ("data:image/png;base64,", "empty"), ("", "missing") })
    Bad(() => BuddyProtocol.Chat(Element(Vision(ImagePart(url))), [visionModel]), $"Image data URL case '{label}' must fail before contacting the upstream.");
Bad(() => BuddyProtocol.Chat(Element(Vision(ImagePart(Png(), "ultra"))), [visionModel]), "Unknown image detail levels must fail.");
Bad(() => BuddyProtocol.Chat(Element(Vision(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = Png(), ["file_id"] = "file_fixture" } })), [visionModel]), "Unknown image_url fields must fail.");
Bad(() => BuddyProtocol.Chat(Element(Vision(new JsonObject { ["type"] = "input_audio", ["input_audio"] = new JsonObject { ["data"] = "AAAA", ["format"] = "wav" } })), [visionModel]), "Audio input must still fail explicitly.");
foreach (string role in new[] { "system", "developer", "assistant" })
    Bad(() => BuddyProtocol.Chat(Element(new JsonObject { ["model"] = catalog[0].Id, ["messages"] = new JsonArray(new JsonObject { ["role"] = role, ["content"] = new JsonArray(ImagePart(Png())) }, new JsonObject { ["role"] = "user", ["content"] = "你好" }) }), [visionModel]), $"Images in {role} messages must fail; only user messages may carry images.");
JsonNode[] Images(int count, int extra = 0) => Enumerable.Range(0, count).Select(_ => (JsonNode)ImagePart(Png(extra))).ToArray();
Check(BuddyProtocol.Chat(Element(Vision(Images(30))), [visionModel])["messages"]![1]!["content"]!.AsArray().Count == 30, "More than twenty images per request must be accepted; no local image count cap remains.");
Check(BuddyProtocol.Chat(Element(new JsonObject { ["model"] = catalog[0].Id, ["messages"] = new JsonArray(UserTurn(Images(11)), new JsonObject { ["role"] = "assistant", ["content"] = "看到了" }, UserTurn(Images(10))) }), [visionModel])["messages"]!.AsArray().Count == 4, "Images resent in history must not hit a local image count cap.");
Check(BuddyProtocol.Chat(Element(Vision(ImagePart(Png(10 * 1024 * 1024 + 1)))), [visionModel])["messages"]![1]!["content"]!.AsArray().Count == 1, "A single image above 10 MB must be accepted; the 32 MB request body is the only size bound.");
Check(BuddyProtocol.Chat(Element(Vision(Images(3, 7 * 1024 * 1024))), [visionModel])["messages"]![1]!["content"]!.AsArray().Count == 3, "Images totalling more than 20 MB must be accepted when the body fits.");
JsonObject ResponsesUser(params JsonNode[] parts) => new() { ["model"] = catalog[0].Id, ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(parts) }) };
var responsesImage = BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_text", ["text"] = "描述图片" }, new JsonObject { ["type"] = "input_image", ["image_url"] = webp, ["detail"] = "high" })), [visionModel]);
var responsesParts = responsesImage["messages"]![1]!["content"] as JsonArray;
Check(responsesParts?.Count == 2 && responsesParts[0]!["text"]?.ToString() == "描述图片" && responsesParts[1]!["type"]?.ToString() == "image_url" && responsesParts[1]!["image_url"]!["url"]?.ToString() == webp && responsesParts[1]!["image_url"]!.AsObject().Count == 1, "Responses input_image must become a validated Chat image_url part.");
Check(BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_text", ["text"] = "鲸" }, new JsonObject { ["type"] = "input_text", ["text"] = "鱼" })), catalog)["messages"]![1]!["content"]?.ToString() == "鲸鱼", "Responses text-only user blocks must stay a flattened string.");
Bad(() => BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_image", ["file_id"] = "file_fixture" })), [visionModel]), "Responses file_id image references must fail.");
Bad(() => BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_file", ["file_data"] = "AAAA" })), [visionModel]), "Responses file input must still fail explicitly.");
Bad(() => BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_image", ["image_url"] = webp })), catalog), "Responses images must also respect a catalog that declares no image support.");
Bad(() => BuddyProtocol.Responses(Element(new JsonObject { ["model"] = catalog[0].Id, ["instructions"] = "简短回答", ["input"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_image", ["image_url"] = webp }) }) }), [visionModel]), "Responses images outside user messages must fail.");
string? Refusal(Action action) { try { action(); return null; } catch (ArgumentException ex) { return ex.Message; } }
Check(Refusal(() => BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_image", ["image_url"] = new JsonObject { ["url"] = webp } })), [visionModel]))?.Contains("data URL 字符串") == true, "A Chat-style image_url object in Responses must be named as the wrong shape, not reported as a missing image.");
Check(Refusal(() => BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_image", ["image_url"] = webp, ["bogus"] = 1 })), [visionModel]))?.Contains("bogus") == true, "Unknown input_image fields must fail by name, as unknown fields in Chat image_url objects do.");
Bad(() => BuddyProtocol.Responses(Element(ResponsesUser(new JsonObject { ["type"] = "input_image", ["image_url"] = webp, ["detail"] = "ultra" })), [visionModel]), "Responses image detail must be validated like Chat's.");
Check(Refusal(() => BuddyProtocol.Chat(Element(Vision(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = Png() }, ["detail"] = "low" })), [visionModel]))?.Contains("detail") == true, "A detail placed beside image_url must fail with a hint instead of being dropped.");
string padded = Png(12); int data = padded.IndexOf(',') + 1;
Bad(() => BuddyProtocol.Chat(Element(Vision(ImagePart(padded[..(data + 20)] + "=" + padded[(data + 21)..]))), [visionModel]), "Padding inside the data, past the decoded file signature, must still fail.");

// A network or local proxy that is not up yet fails startup in a way automatic starts retry; a refusal does not.
foreach (var (respond, transient, what) in new (Func<HttpRequestMessage, HttpResponseMessage>, bool, string)[]
{
    (_ => throw new HttpRequestException("fixture: connection refused"), true, "an unreachable upstream"),
    (_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"code":401,"msg":"fixture"}""", Encoding.UTF8, "application/json") }, false, "a refused authorization")
})
{
    Exception? failure = null;
    await using (var failing = new BuddyGateway(Fixture(), handler: new RespondingHandler(respond)))
        try { await failing.StartAsync(); } catch (Exception ex) { failure = ex; }
    Check(failure != null && GatewayHttp.IsTransientStartFailure(failure) == transient,
        $"Startup against {what} must {(transient ? "" : "not ")}be retried by automatic starts: {failure?.GetType().Name} {failure?.Message}");
}

foreach (string provider in new[] { Providers.CodeBuddy, Providers.WorkBuddy })
{
    var settings = Fixture(provider); var handler = new FakeBuddy(provider); var logs = new List<string>();
    await using var gateway = new BuddyGateway(settings, log: logs.Add, handler: handler); await gateway.StartAsync();
    Check(handler.Requests == 0 && handler.Catalogs == 2, "Startup may load the dynamic catalogs but must not send any model conversation.");
    using var api = Api(settings);
    using (var unauthenticated = new HttpClient(new HttpClientHandler { UseProxy = false }))
    using (var response = await unauthenticated.GetAsync(settings.BaseUrl + "/models")) Check(response.StatusCode == HttpStatusCode.Unauthorized, "The local API requires its own API key.");
    using (var request = new HttpRequestMessage(HttpMethod.Get, "models")) { request.Headers.Add("Origin", "https://untrusted.example"); using var response = await api.SendAsync(request); Check(response.StatusCode == HttpStatusCode.Forbidden, "Browser origins must be rejected."); }
    using (var response = await api.GetAsync("models"))
    {
        string json = await response.Content.ReadAsStringAsync();
        Check(response.IsSuccessStatusCode && json.Contains(catalog[0].Id) && !json.Contains("completion-fixture"), "The local directory must expose actual chat models and exclude completion-only models.");
    }
    using (var response = await api.GetAsync("../admin/api/status")) Check(response.StatusCode == HttpStatusCode.NotFound, "Public API must not expose desktop internal status resources.");
    using (var response = await Send(api, Request().With("model", "invented-model"))) Check((int)response.StatusCode == 400 && handler.Requests == 0, "Bad model requests must not consume upstream calls or local quota.");
    JsonObject firstMessage;
    using (var response = await Send(api, Request()))
    {
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        firstMessage = json["choices"]![0]!["message"]!.AsObject();
        Check(response.IsSuccessStatusCode && firstMessage["content"] == null && firstMessage["tool_calls"]![0]!["function"]!["name"]?.ToString() == "mcp__exa__web_search_exa" && json["choices"]![0]!["finish_reason"]?.ToString() == "tool_calls", "Completed native calls must become standard OpenAI tool_calls.");
        Check(firstMessage["reasoning_content"]?.ToString() == "先查资料" && json["usage"]?["total_tokens"]?.GetValue<int>() == 15, "Reasoning and actual upstream usage must be preserved.");
    }
    var continuation = Request(); continuation["messages"]!.AsArray().Add(firstMessage.DeepClone()); continuation["messages"]!.AsArray().Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call_fixture", ["content"] = "模拟 Exa：鲸鱼是哺乳动物。" });
    using (var response = await Send(api, continuation))
    {
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Check(response.IsSuccessStatusCode && json["choices"]![0]!["message"]!["content"]?.ToString() == "鲸鱼是哺乳动物。", "Client-side tools must complete a native multi-turn round trip.");
        Check(handler.LastRequest!["messages"]![2]!["reasoning_content"]?.ToString() == "先查资料" && handler.LastRequest["messages"]![3]!["tool_call_id"]?.ToString() == "call_fixture", "Native reasoning and tool result IDs must survive the continuation without a replay cache.");
    }
    using (var response = await Send(api, Request(true)))
    {
        string body = await response.Content.ReadAsStringAsync();
        Check(response.IsSuccessStatusCode && body.Contains("\"index\":0") && body.Contains("\"finish_reason\":\"tool_calls\"") && body.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal), "Streaming tool calls must be indexed and emitted only after full validation.");
    }
    handler.Mode = "text";
    using (var response = await Send(api, Request(true).With("stream_options", new JsonObject { ["include_usage"] = true })))
    {
        string body = await response.Content.ReadAsStringAsync();
        Check(response.IsSuccessStatusCode && body.Contains("\"content\":") && body.Contains("\"finish_reason\":\"stop\"") && body.Contains("\"total_tokens\":15") && body.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal), "Live text SSE must finish normally and include requested actual usage.");
    }
    var native = new JsonObject { ["model"] = catalog[0].Id, ["input"] = "你好", ["store"] = false, ["reasoning"] = new JsonObject { ["effort"] = "low" } };
    using (var response = await Send(api, native, "responses"))
    {
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Check(response.IsSuccessStatusCode && json["object"]?.ToString() == "response" && json["status"]?.ToString() == "completed" && json["output"]![0]!["content"]![0]!["text"]?.ToString() == "鲸鱼是哺乳动物。" && json["usage"]?["input_tokens"]?.GetValue<int>() == 10, "Responses text and usage must convert from the native Chat reply.");
    }
    using (var response = await Send(api, native.With("stream", true), "responses"))
    {
        string body = await response.Content.ReadAsStringAsync();
        Check(response.IsSuccessStatusCode && body.Contains("event: response.output_text.delta") && body.Contains("event: response.completed") && !body.Contains("chat.completion.chunk"), "Responses SSE must emit correctly typed native-style events.");
    }
    handler.Mode = "calls";
    var responsesCall = new JsonObject { ["model"] = catalog[0].Id, ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "查鲸鱼" }), ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "mcp__exa__web_search_exa", ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } } } }), ["tool_choice"] = "required" };
    using (var response = await Send(api, responsesCall, "responses"))
    {
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Check(response.IsSuccessStatusCode && json["output"]!.AsArray().Any(v => v?["type"]?.ToString() == "function_call"), "Responses must expose real function_call output items.");
        var followup = (JsonObject)responsesCall.DeepClone(); followup["tool_choice"] = "auto";
        foreach (var item in json["output"]!.AsArray()) followup["input"]!.AsArray().Add(item!.DeepClone());
        followup["input"]!.AsArray().Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = "call_fixture", ["output"] = "模拟 Exa：鲸鱼是哺乳动物。" });
        using var final = await Send(api, followup, "responses");
        Check(final.IsSuccessStatusCode && handler.LastRequest!["messages"]!.AsArray().Any(m => m?["role"]?.ToString() == "tool") && handler.LastRequest["messages"]!.AsArray().Any(m => m?["reasoning_content"]?.ToString() == "先查资料"), "Responses function results and reasoning must round-trip into native Chat history.");
    }
    handler.Mode = "truncated";
    using (var response = await Send(api, Request(true)))
    {
        string body = await response.Content.ReadAsStringAsync();
        Check(!body.Contains("\"tool_calls\"") && !body.Contains("[DONE]") && !body.Contains("\"finish_reason\":\"tool_calls\""), "Truncated tool streams must never become executable calls or normal completion.");
    }
    handler.Mode = "badargs";
    using (var response = await Send(api, Request())) Check((int)response.StatusCode == 502 && !(await response.Content.ReadAsStringAsync()).Contains("\"tool_calls\""), "Incomplete tool arguments must fail even if upstream declares success.");
    handler.Mode = "undeclared";
    using (var response = await Send(api, Request())) Check((int)response.StatusCode == 502, "Upstream must not invoke undeclared tools.");
    handler.Mode = "rate";
    using (var response = await Send(api, Request())) Check((int)response.StatusCode == 429, "Upstream rate limits must be distinguishable from authorization errors.");
    // v0.6.3: 11158 plan restriction through the full local gateway must return HTTP 403 and keep the account usable (not invalid=1).
    foreach (string planMode in new[] { "plan-http", "plan-sse" })
    {
        handler.Mode = planMode;
        using var planResp = await Send(api, Request());
        string planBody = await planResp.Content.ReadAsStringAsync();
        Check((int)planResp.StatusCode == 403 && planBody.Contains("套餐") && planBody.Contains("11158") && gateway.Status("status").GetProperty("invalid").GetInt32() == 0,
            $"BuddyGateway must surface 11158 ({planMode}) as HTTP 403 plan error without invalidating the account.");
    }
    handler.Mode = "unauthorized-once"; int beforeRequests = handler.Requests;
    using (var response = await Send(api, Request())) Check(response.IsSuccessStatusCode && handler.Requests == beforeRequests + 2 && handler.Refreshes == 1, "A pre-stream HTTP 401 may refresh and retry only once.");
    Check(!string.Join('\n', logs).Contains("fixture-buddy-access", StringComparison.Ordinal) && gateway.Status("stats").GetProperty("failed_requests").GetInt32() == 6, "Stats must count failed calls while logs exclude credentials and raw private errors.");
}

var streamSettings = Fixture(Providers.WorkBuddy); var streamHandler = new FakeBuddy(Providers.WorkBuddy);
await using (var gateway = new BuddyGateway(streamSettings, handler: streamHandler))
{
    await gateway.StartAsync(); using var api = Api(streamSettings);
    streamHandler.Mode = "empty-finish-text";
    using (var response = await Send(api, Request(true)))
    {
        string body = await response.Content.ReadAsStringAsync();
        Check(response.IsSuccessStatusCode && body.Contains(JsonSerializer.Serialize("鲸鱼是"), StringComparison.Ordinal) && body.Contains(JsonSerializer.Serialize("哺乳动物。"), StringComparison.Ordinal) && body.Contains("\"finish_reason\":\"stop\"") && body.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal), "Empty intermediate finish_reason strings must allow later text deltas and the real terminal marker.");
    }
    streamHandler.Mode = "repeated-tool-metadata";
    using (var response = await Send(api, Request()))
    {
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var call = json["choices"]?[0]?["message"]?["tool_calls"]?[0];
        Check(response.IsSuccessStatusCode && call?["id"]?.ToString() == "call_fixture" && call?["function"]?["name"]?.ToString() == "mcp__exa__web_search_exa" && call?["function"]?["arguments"]?.ToString() == "{\"query\":\"鲸鱼\"}", "Identical complete tool IDs and names repeated across SSE fragments must remain stable while argument fragments accumulate.");
    }
    using (var response = await Send(api, Request(true)))
    {
        string body = await response.Content.ReadAsStringAsync();
        Check(response.IsSuccessStatusCode && body.Contains("\"id\":\"call_fixture\"") && !body.Contains("call_fixturecall_fixture") && body.EndsWith("data: [DONE]\n\n", StringComparison.Ordinal), "Stable repeated tool metadata must also produce one valid downstream streamed call.");
    }
    foreach (string mode in new[] { "conflicting-tool-id", "conflicting-tool-name" })
    {
        streamHandler.Mode = mode;
        using var response = await Send(api, Request()); string body = await response.Content.ReadAsStringAsync();
        Check((int)response.StatusCode == 502 && !body.Contains("\"tool_calls\""), "Conflicting metadata for one streamed tool index must fail without exposing executable calls.");
    }
    streamHandler.Mode = "text-calls";
    var native = new JsonObject { ["model"] = catalog[0].Id, ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "搜索两个来源" }), ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "mcp__exa__web_search_exa", ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["query"] = new JsonObject { ["type"] = "string" } } } }) };
    using (var response = await Send(api, native, "responses"))
    {
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Check(response.IsSuccessStatusCode && json["output"]!.AsArray().Count(item => item?["type"]?.ToString() == "function_call") == 2 && !streamHandler.LastRequest!.ContainsKey("tool_choice"), "Responses with omitted tool_choice must support reasoning, text, and multiple real function calls.");
        var followup = (JsonObject)native.DeepClone();
        foreach (var item in json["output"]!.AsArray()) followup["input"]!.AsArray().Add(item!.DeepClone());
        foreach (string callId in new[] { "call_fixture", "call_fixture_2" }) followup["input"]!.AsArray().Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = callId, ["output"] = "模拟搜索结果" });
        followup["input"]!.AsArray().Add(new JsonObject { ["type"] = "reasoning", ["summary"] = new JsonArray(new JsonObject { ["type"] = "summary_text", ["text"] = "根据结果整理" }) });
        followup["input"]!.AsArray().Add(new JsonObject { ["role"] = "assistant", ["content"] = "已整理两个来源" });
        followup["input"]!.AsArray().Add(new JsonObject { ["role"] = "user", ["content"] = "请继续" });
        using var final = await Send(api, followup, "responses");
        var history = streamHandler.LastRequest!["messages"]!.AsArray();
        var assistants = history.OfType<JsonObject>().Where(item => item["role"]?.ToString() == "assistant").ToArray();
        Check(final.IsSuccessStatusCode && assistants.Length == 2 && assistants[0]["reasoning_content"]?.ToString() == "先查资料" && assistants[0]["content"]?.ToString() == "我会搜索两个来源。" && assistants[0]["tool_calls"]!.AsArray().Count == 2, "One Responses reasoning/text/function-call round must become one Chat assistant preserving its reasoning and all calls.");
        Check(history.Count(item => item?["role"]?.ToString() == "tool") == 2 && assistants[1]["reasoning_content"]?.ToString() == "根据结果整理" && assistants[1]["content"]?.ToString() == "已整理两个来源", "Tool results and other roles must delimit assistant rounds without moving reasoning to another round.");
    }
}
foreach (var effortCase in effortCases)
{
    var settings = Fixture(); var handler = new FakeBuddy(Providers.CodeBuddy) { Mode = "text", CatalogEfforts = effortCase.Supported, CatalogDefaultEffort = effortCase.Default };
    await using var gateway = new BuddyGateway(settings, handler: handler); await gateway.StartAsync(); using var api = Api(settings);
    using var response = await Send(api, DefaultRequest());
    Check(response.IsSuccessStatusCode && handler.LastRequest!["reasoning_effort"]?.ToString() == effortCase.Expected, "Incomplete or inconsistent remote reasoning metadata must still allow a default mock-stream model call.");
}
var visionSettings = Fixture(Providers.WorkBuddy); var visionHandler = new FakeBuddy(Providers.WorkBuddy) { Mode = "text", CatalogImages = true, CatalogTier = "Pro Only" };
await using (var gateway = new BuddyGateway(visionSettings, handler: visionHandler))
{
    await gateway.StartAsync(); using var api = Api(visionSettings);
    using (var response = await api.GetAsync("models"))
    {
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Check(json["data"]![0]!["supports_images"]?.GetValue<bool>() == true, "Image support declared only by /v3/config must survive the catalog merge and be listed.");
        Check(json["data"]![0]!["tier"]?.ToString() == "Pro Only" && json["data"]![0]!.AsObject().TryGetPropertyValue("free", out var gatedFree) && gatedFree?.GetValue<bool>() == false,
            "A model behind a plan badge must be listed as not free.");
    }
    string large = Png(1536 * 1024);
    using (var response = await Send(api, Vision(TextPart("描述图片"), ImagePart(large))))
    {
        var parts = visionHandler.LastRequest?["messages"]?[1]?["content"] as JsonArray;
        Check(response.IsSuccessStatusCode && parts?.Count == 2 && parts[1]!["image_url"]!["url"]?.ToString() == large, "A 1.5 MB image above the former 1 MB body limit must reach the mock upstream intact.");
    }
    var plus = Enumerable.Repeat((byte)0xFB, 3008).ToArray(); new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(plus, 0);
    string plusImage = "data:image/png;base64," + Convert.ToBase64String(plus);
    using (var response = await Send(api, Vision(TextPart("描述图片"), ImagePart(plusImage))))
        Check(plusImage.Contains('+') && response.IsSuccessStatusCode && visionHandler.LastBody?.Contains(plusImage, StringComparison.Ordinal) == true && visionHandler.LastBody.Contains("描述图片", StringComparison.Ordinal) && !visionHandler.LastBody.Contains("\\u", StringComparison.Ordinal), "The upstream body must carry base64 and Chinese text unescaped instead of growing every '+' into \\u002B.");
    var responsesBody = ResponsesUser(new JsonObject { ["type"] = "input_text", ["text"] = "描述图片" }, new JsonObject { ["type"] = "input_image", ["image_url"] = webp });
    using (var response = await Send(api, responsesBody, "responses"))
        Check(response.IsSuccessStatusCode && visionHandler.LastRequest?["messages"]?[1]?["content"]?[1]?["image_url"]?["url"]?.ToString() == webp, "The local Responses endpoint must forward input_image as a Chat image_url part.");
}
var blindSettings = Fixture(); var blindHandler = new FakeBuddy(Providers.CodeBuddy) { Mode = "text", CatalogImages = false, CatalogTier = "订阅优先" };
await using (var gateway = new BuddyGateway(blindSettings, handler: blindHandler))
{
    await gateway.StartAsync(); using var api = Api(blindSettings);
    using (var models = await api.GetAsync("models"))
    {
        var listed = JsonNode.Parse(await models.Content.ReadAsStringAsync())!["data"]![0]!.AsObject();
        Check(listed["tier"]?.ToString() == "订阅优先" && listed.TryGetPropertyValue("free", out var queueFree) && queueFree == null,
            "A queue-priority badge must keep the model's cost unknown (null), neither free nor paid.");
    }
    using var response = await Send(api, Vision(ImagePart(Png())));
    Check((int)response.StatusCode == 400 && blindHandler.Requests == 0 && JsonNode.Parse(await response.Content.ReadAsStringAsync())?["error"]?["message"]?.ToString().Contains("不支持图片") == true,"Images for a model declared without image support must fail locally without an upstream call.");
}
var quotaSettings = Fixture(quota: 1); var quotaHandler = new FakeBuddy(Providers.CodeBuddy) { Mode = "text" };
await using (var gateway = new BuddyGateway(quotaSettings, handler: quotaHandler))
{
    await gateway.StartAsync(); using var api = Api(quotaSettings);
    using var first = await Send(api, Request()); using var second = await Send(api, Request());
    Check(first.IsSuccessStatusCode && (int)second.StatusCode == 429 && quotaHandler.Requests == 1, "The local hourly limit must prevent the extra upstream request.");
}
// Long reasoning arrives as many small deltas in large envelopes: the raw stream as a whole has no size cap, a single line still does.
var longSettings = Fixture(); var longHandler = new FakeBuddy(Providers.CodeBuddy) { Mode = "long-stream" };
await using (var gateway = new BuddyGateway(longSettings, handler: longHandler))
{
    await gateway.StartAsync(); using var api = Api(longSettings);
    using (var response = await Send(api, Request()))
    {
        string body = await response.Content.ReadAsStringAsync();
        Check(response.IsSuccessStatusCode && JsonNode.Parse(body)!["choices"]![0]!["message"]!["content"]?.ToString() == "答完了", "A complete reply whose raw event stream exceeds 16 MiB must not be cut off: " + body[..Math.Min(body.Length, 200)]);
    }
    longHandler.Mode = "oversized-line";
    using (var response = await Send(api, Request()))
        Check((int)response.StatusCode == 502 && (await response.Content.ReadAsStringAsync()).Contains("过大"), "A single event line above 4 MiB must still be refused.");
}
var canceledSettings = Fixture(); var waitingHandler = new FakeBuddy(Providers.CodeBuddy) { Mode = "wait" };
await using (var gateway = new BuddyGateway(canceledSettings, handler: waitingHandler))
{
    await gateway.StartAsync(); using var api = Api(canceledSettings); var pending = Send(api, Request());
    await waitingHandler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); var watch = Stopwatch.StartNew(); await gateway.DisposeAsync();
    try { using var response = await pending; } catch (HttpRequestException) { }
    var reuse = new TcpListener(IPAddress.Loopback, canceledSettings.Port); reuse.Start(); reuse.Stop();
    Check(watch.Elapsed < TimeSpan.FromSeconds(6), "Stopping must cancel upstream work and release the local port.");
}
// PR #30 review regressions: BuddyProduct with-expression, UTF-8 BOM body, and streaming error before first flush.
{
    var customProduct = BuddyProduct.ForProvider(Providers.CodeBuddy) with { Endpoint = "https://alt-buddy.invalid" };
    Check(customProduct.Host == "alt-buddy.invalid", "BuddyProduct with { Endpoint = ... } must update Host.");
    var edgeSettings = Fixture(Providers.CodeBuddy);
    var edgeHandler = new FakeBuddy(Providers.CodeBuddy) { Mode = "text" };
    await using var edgeGateway = new BuddyGateway(edgeSettings, handler: edgeHandler);
    await edgeGateway.StartAsync();
    using var edgeApi = Api(edgeSettings);
    byte[] bomBody = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Request().ToJsonString())];
    using (var bomContent = new ByteArrayContent(bomBody))
    {
        bomContent.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var bomResp = await edgeApi.PostAsync("chat/completions", bomContent);
        Check(bomResp.IsSuccessStatusCode, $"UTF-8 BOM JSON request body must succeed on BuddyGateway (got {(int)bomResp.StatusCode}).");
    }
    edgeHandler.Mode = "delta-then-error";
    using (var errResp = await Send(edgeApi, Request(true)))
    {
        string body = await errResp.Content.ReadAsStringAsync();
        string[] lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Check(errResp.StatusCode == HttpStatusCode.OK && errResp.Content.Headers.ContentType?.MediaType == "text/event-stream" && !errResp.Headers.Contains("Retry-After"),
            $"A streaming error after buffered deltas must stay 200 text/event-stream without Retry-After (got {(int)errResp.StatusCode}, ct={errResp.Content.Headers.ContentType?.MediaType}).");
        Check(lines.Length >= 3 && lines.All(l => l.StartsWith("data: ", StringComparison.Ordinal)) && lines.Last().Contains("\"error\"", StringComparison.Ordinal) && !body.Contains("[DONE]", StringComparison.Ordinal),
            "Every line of an errored SSE stream must remain properly framed with data: and end with an SSE error event.");
    }
}
Console.WriteLine($"PASS: {checks} Buddy auth, protocol, local API and mock tool round-trip checks (no real login or model calls)");

static class JsonTestExtensions
{
    public static JsonObject With(this JsonObject value, string key, JsonNode? content) { value[key] = content; return value; }
}
sealed class FakeBuddy(string provider) : HttpMessageHandler
{
    public string Mode = "calls";
    public string[]? CatalogEfforts = ["low", "medium", "high", "xhigh", "max"];
    public string? CatalogDefaultEffort = "high";
    public bool? CatalogImages;
    public string? CatalogTier;
    public int Requests, Refreshes, Catalogs;
    public JsonObject? LastRequest;
    public string? LastBody;
    private bool retried;
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        string expected = provider == Providers.CodeBuddy ? "copilot.tencent.com" : "www.workbuddy.ai";
        if (request.RequestUri?.Scheme != "https" || request.RequestUri.Host != expected || request.Headers.GetValues("X-Domain").Single() != expected) throw new Exception("A credential was sent outside its own fixed region.");
        string path = request.RequestUri.AbsolutePath;
        if (path is "/console/enterprises/personal/models" or "/v3/config")
        {
            Catalogs++;
            var catalogBody = JsonSerializer.SerializeToNode(new { code = 0, data = new { models = new object[] { new { id = "deepseek-v4.1-flash", name = "DeepSeek V4.1 Flash", maxInputTokens = 1000000, maxOutputTokens = 128000, reasoning = new { supportedEfforts = CatalogEfforts, defaultEffort = CatalogDefaultEffort } }, new { id = "completion-fixture", maxOutputTokens = 128 } }, agents = new[] { new { name = "craft", models = new[] { "deepseek-v4.1-flash" } } } } })!;
            // Only the second catalog states image support, so the merge must adopt it.
            if (path == "/v3/config" && CatalogImages is bool images) catalogBody["data"]!["models"]![0]!["supportsImages"] = images;
            if (path == "/v3/config" && CatalogTier != null) catalogBody["data"]!["modelTiers"] = JsonSerializer.SerializeToNode(new[] { new { enabled = true, priority = 1, modelIds = new[] { "deepseek-v4.1-flash" }, badge = new { label = CatalogTier } } });
            return Json(catalogBody);
        }
        if (path == "/v2/plugin/auth/token/refresh") { Refreshes++; return Json(new { code = 0, data = new { accessToken = "fixture-buddy-access-rotated", refreshToken = "fixture-buddy-refresh-rotated", expiresIn = 3600, refreshExpiresIn = 86400, domain = expected } }); }
        if (path != "/v2/chat/completions") throw new Exception("Unexpected upstream request in the gateway contract.");
        Requests++; Entered.TrySetResult();
        if (request.Headers.Authorization?.Parameter?.StartsWith("fixture-buddy-access-", StringComparison.Ordinal) != true) throw new Exception("Chat must use the access token rather than the refresh token.");
        if (Mode == "wait") await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
        if (Mode == "rate") return Json(new { code = 11135, message = "private upstream error fixture-buddy-access must not be reflected" }, HttpStatusCode.TooManyRequests);
        if (Mode == "plan-http") return Json(new { code = 11158, msg = "model [gemini] is not allowed for user type [personal_free_user]" }, HttpStatusCode.BadRequest);
        if (Mode == "plan-sse") return new(HttpStatusCode.OK) { Content = new StringContent("data: {\"code\":11158,\"msg\":\"model [gemini] is not allowed for user type [personal_free_user]\"}\n\n", Encoding.UTF8, "text/event-stream") };
        if (Mode == "delta-then-error") return new(HttpStatusCode.OK) { Content = new StringContent("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"半截\"},\"finish_reason\":null}]}\n\ndata: {\"code\":6004,\"msg\":\"rate limited\",\"retry_after\":30}\n\n", Encoding.UTF8, "text/event-stream") };
        if (Mode is "long-stream" or "oversized-line")
        {
            string pad = new('x', Mode == "long-stream" ? 1024 * 1024 : 4 * 1024 * 1024);
            var stream = new StringBuilder();
            for (int i = 0; i < (Mode == "long-stream" ? 17 : 1); i++)
                stream.Append("data: {\"pad\":\"").Append(pad).Append("\",\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"想\"},\"finish_reason\":null}]}\n\n");
            stream.Append("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"答完了\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");
            return new(HttpStatusCode.OK) { Content = new StringContent(stream.ToString(), Encoding.UTF8, "text/event-stream") };
        }
        if (Mode == "unauthorized-once" && !retried) { retried = true; return Json(new { code = 401 }, HttpStatusCode.Unauthorized); }
        if (request.Content?.Headers.ContentType?.MediaType != "application/json" || request.Content.Headers.ContentType.CharSet != "utf-8") throw new Exception("The upstream chat body must be declared as UTF-8 JSON.");
        LastBody = await request.Content.ReadAsStringAsync(cancellation);
        LastRequest = JsonNode.Parse(LastBody)!.AsObject();
        if (LastRequest.ContainsKey("tool_choice") && LastRequest["tool_choice"] == null) return Json(new { code = 400 }, HttpStatusCode.BadRequest);
        if (LastRequest["stream"]?.GetValue<bool>() != true || LastRequest["messages"] is not JsonArray messages) throw new Exception("Expected native streamed Chat request.");
        if (messages[0]?["role"]?.ToString() != "system") throw new Exception("The upstream requires a leading system message.");
        bool final = Mode is "text" or "empty-finish-text" or "unauthorized-once" || messages.Any(m => m?["role"]?.ToString() == "tool");
        string Frame(JsonObject delta, string? finish = null) => "data: " + new JsonObject { ["id"] = "chatcmpl-fixture", ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = Mode == "empty-finish-text" && finish == null ? "" : finish }) }.ToJsonString() + "\r\n\r\n";
        var output = new StringBuilder(Frame(new JsonObject { ["role"] = "assistant" }));
        if (final) output.Append(Frame(new JsonObject { ["content"] = "鲸鱼是" })).Append(Frame(new JsonObject { ["content"] = "哺乳动物。" }));
        else
        {
            output.Append(Frame(new JsonObject { ["reasoning_content"] = "先查资料" }));
            if (Mode == "text-calls") output.Append(Frame(new JsonObject { ["content"] = "我会搜索两个来源。" }));
            output.Append(Frame(new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = 0, ["id"] = "call_fixture", ["type"] = "function", ["function"] = new JsonObject { ["name"] = Mode == "undeclared" ? "invented_tool" : "mcp__exa__web_search_exa", ["arguments"] = "{\"query\":" } }) }));
            if (Mode != "badargs")
            {
                var continuation = new JsonObject { ["index"] = 0, ["function"] = new JsonObject { ["arguments"] = "\"鲸鱼\"}" } };
                if (Mode is "repeated-tool-metadata" or "conflicting-tool-id" or "conflicting-tool-name")
                {
                    continuation["id"] = Mode == "conflicting-tool-id" ? "call_other" : "call_fixture";
                    continuation["function"]!["name"] = Mode == "conflicting-tool-name" ? "another_tool" : "mcp__exa__web_search_exa";
                }
                output.Append(Frame(new JsonObject { ["tool_calls"] = new JsonArray(continuation) }));
            }
            if (Mode == "text-calls") output.Append(Frame(new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = 1, ["id"] = "call_fixture_2", ["type"] = "function", ["function"] = new JsonObject { ["name"] = "mcp__exa__web_search_exa", ["arguments"] = "{\"query\":\"鲸鱼第二个来源\"}" } }) }));
        }
        if (Mode != "truncated")
        {
            output.Append(Frame(new JsonObject(), final ? "stop" : "tool_calls"));
            output.Append("data: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\r\n\r\n");
            output.Append("data: [DONE]\r\n\r\n");
        }
        return new(HttpStatusCode.OK) { Content = new StreamContent(new Fragmented(Encoding.UTF8.GetBytes(output.ToString()))) { Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") } } };
    }
}
sealed class Fragmented(byte[] bytes) : MemoryStream(bytes)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
}

sealed class RespondingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
}
