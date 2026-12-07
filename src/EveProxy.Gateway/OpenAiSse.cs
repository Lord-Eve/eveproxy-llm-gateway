using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace EveProxy.Gateway;

internal static class OpenAiSse
{
    public static void PrepareStreamHeaders(HttpContext context)
    {
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
    }

    public static async Task WriteFrameAsync(HttpContext context, JsonObject frame, CancellationToken cancellation, string? eventName = null)
    {
        await context.Response.WriteAsync((eventName == null ? "" : "event: " + eventName + "\n") + "data: " + frame.ToJsonString() + "\n\n", cancellation);
        await context.Response.Body.FlushAsync(cancellation);
    }

    public static async Task WriteChatChunkAsync(HttpContext context, string completionId, long created, string model, object delta, string? finish, CancellationToken cancellation)
    {
        await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(new
        {
            id = completionId,
            @object = "chat.completion.chunk",
            created,
            model,
            choices = new[] { new { index = 0, delta, finish_reason = finish } }
        }) + "\n\n", cancellation);
        await context.Response.Body.FlushAsync(cancellation);
    }

    public static async Task WriteErrorAsync(HttpContext context, int status, string errorType, string message, CancellationToken cancellation)
    {
        var error = new { error = new { message, type = errorType, code = status } };
        if (context.Response.HasStarted)
        {
            await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(error) + "\n\n", cancellation);
            await context.Response.Body.FlushAsync(cancellation);
        }
        else
        {
            context.Response.StatusCode = status;
            await context.Response.WriteAsJsonAsync(error, cancellation);
        }
    }

    public static bool RequestsStreamUsage(JsonElement input) =>
        input.TryGetProperty("stream_options", out var options) && options.ValueKind == JsonValueKind.Object &&
        options.TryGetProperty("include_usage", out var include) && include.ValueKind == JsonValueKind.True;

    public static async Task WriteCompletedChatAsync(
        HttpContext context,
        JsonElement input,
        bool stream,
        Func<Task> ensureStreamStarted,
        string completionId,
        long created,
        string model,
        string text,
        string reasoning,
        IReadOnlyList<(string Id, string Name, string Arguments)> calls,
        string finishReason,
        JsonObject? usage,
        CancellationToken cancellation)
    {
        if (stream)
        {
            await ensureStreamStarted();
            for (int i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                await WriteChatChunkAsync(context, completionId, created, model, new
                {
                    tool_calls = new[] { new { index = i, id = call.Id, type = "function", function = new { name = call.Name, arguments = call.Arguments } } }
                }, null, cancellation);
            }
            await WriteChatChunkAsync(context, completionId, created, model, new { }, finishReason, cancellation);
            if (RequestsStreamUsage(input) && usage != null)
            {
                await WriteFrameAsync(context, new JsonObject
                {
                    ["id"] = completionId,
                    ["object"] = "chat.completion.chunk",
                    ["created"] = created,
                    ["model"] = model,
                    ["choices"] = new JsonArray(),
                    ["usage"] = usage.DeepClone()
                }, cancellation);
            }
            await context.Response.WriteAsync("data: [DONE]\n\n", cancellation);
            await context.Response.Body.FlushAsync(cancellation);
            return;
        }

        var message = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = text.Length == 0 && calls.Count > 0 ? null : JsonValue.Create(text),
            ["reasoning_content"] = reasoning
        };
        if (calls.Count > 0)
        {
            message["tool_calls"] = new JsonArray(calls.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments }
            }).ToArray());
        }
        var response = new JsonObject
        {
            ["id"] = completionId,
            ["object"] = "chat.completion",
            ["created"] = created,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = finishReason })
        };
        if (usage != null) response["usage"] = usage.DeepClone();
        await context.Response.WriteAsJsonAsync(response, cancellation);
    }

    public static async Task WriteSynthesizedResponsesStreamAsync(HttpContext context, JsonObject response, CancellationToken cancellation)
    {
        int sequence = 0;
        async Task Emit(string type, JsonObject body)
        {
            body["type"] = type;
            body["sequence_number"] = sequence++;
            await WriteFrameAsync(context, body, cancellation, type);
        }

        var initial = (JsonObject)response.DeepClone();
        initial["status"] = "in_progress";
        initial["output"] = new JsonArray();
        initial["usage"] = null;
        initial["incomplete_details"] = null;
        await Emit("response.created", new JsonObject { ["response"] = initial.DeepClone() });
        await Emit("response.in_progress", new JsonObject { ["response"] = initial.DeepClone() });

        var output = response["output"]!.AsArray();
        for (int i = 0; i < output.Count; i++)
        {
            var item = output[i]!.AsObject();
            string itemId = item["id"]!.ToString(), type = item["type"]!.ToString();
            var pending = (JsonObject)item.DeepClone();
            if (type == "message") { pending["status"] = "in_progress"; pending["content"] = new JsonArray(); }
            if (type == "function_call") { pending["status"] = "in_progress"; pending["arguments"] = ""; }
            if (type == "reasoning") pending["summary"] = new JsonArray();
            await Emit("response.output_item.added", new JsonObject { ["output_index"] = i, ["item"] = pending });

            if (type == "message")
            {
                var part = item["content"]![0]!.AsObject();
                await Emit("response.content_part.added", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["content_index"] = 0, ["part"] = new JsonObject { ["type"] = "output_text", ["text"] = "", ["annotations"] = new JsonArray(), ["logprobs"] = new JsonArray() } });
                await Emit("response.output_text.delta", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["content_index"] = 0, ["delta"] = part["text"]!.DeepClone(), ["logprobs"] = new JsonArray() });
                await Emit("response.output_text.done", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["content_index"] = 0, ["text"] = part["text"]!.DeepClone(), ["logprobs"] = new JsonArray() });
                await Emit("response.content_part.done", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["content_index"] = 0, ["part"] = part.DeepClone() });
            }
            if (type == "function_call")
            {
                await Emit("response.function_call_arguments.delta", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["delta"] = item["arguments"]!.DeepClone() });
                await Emit("response.function_call_arguments.done", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["arguments"] = item["arguments"]!.DeepClone() });
            }
            if (type == "reasoning")
            {
                var part = item["summary"]![0]!.AsObject();
                await Emit("response.reasoning_summary_part.added", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["summary_index"] = 0, ["part"] = new JsonObject { ["type"] = "summary_text", ["text"] = "" } });
                await Emit("response.reasoning_summary_text.delta", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["summary_index"] = 0, ["delta"] = part["text"]!.DeepClone() });
                await Emit("response.reasoning_summary_text.done", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["summary_index"] = 0, ["text"] = part["text"]!.DeepClone() });
                await Emit("response.reasoning_summary_part.done", new JsonObject { ["item_id"] = itemId, ["output_index"] = i, ["summary_index"] = 0, ["part"] = part.DeepClone() });
            }
            await Emit("response.output_item.done", new JsonObject { ["output_index"] = i, ["item"] = item.DeepClone() });
        }
        await Emit(response["status"]?.ToString() == "incomplete" ? "response.incomplete" : "response.completed", new JsonObject { ["response"] = response.DeepClone() });
    }
}
