using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeepSeekDesktop.Gateway;

internal sealed class ImageBudget { public int Count; public long Bytes; }

// Image input shared by channels whose upstream accepts OpenAI image_url parts carrying
// base64 data URLs only (CodeBuddy/WorkBuddy and DeepAI Code); remote links are refused.
// Images are decoded locally so that a malformed or oversized image fails here instead of
// costing an upstream call. `provider` only labels the error messages.
internal static class GatewayImages
{
    public const long MaxRequestBytes = 32L * 1024 * 1024;
    public const int MaxImages = 20, MaxImageBytes = 10 * 1024 * 1024, MaxTotalImageBytes = 20 * 1024 * 1024;
    private static readonly SearchValues<char> Base64Alphabet = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=");

    private static string SafeName(string value) => Regex.IsMatch(value, "^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant) ? value : "（无效字段名）";

    // supportsImages is null when the catalog does not say; only an explicit false blocks images locally.
    public static JsonNode UserContent(JsonNode? value, ImageBudget budget, bool? supportsImages, string modelId, string provider)
    {
        if (value is JsonValue primitive && primitive.TryGetValue<string>(out var plain)) return JsonValue.Create(plain)!;
        if (value is not JsonArray blocks) throw new ArgumentException("消息内容应为文本或内容块数组。");
        var parts = new JsonArray(); var text = new StringBuilder(); bool images = false;
        foreach (var block in blocks)
        {
            if (block is not JsonObject item) throw new ArgumentException("消息内容块格式无效。");
            string? type = item["type"] is JsonValue kind && kind.TryGetValue<string>(out var name) ? name : null;
            if (type == "text")
            {
                if (item["text"] is not JsonValue data || !data.TryGetValue<string>(out var part)) throw new ArgumentException("文本内容块缺少 text 字符串。");
                text.Append(part); parts.Add(new JsonObject { ["type"] = "text", ["text"] = part });
            }
            else if (type == "image_url")
            {
                // A detail placed beside image_url instead of inside it would otherwise be lost silently.
                foreach (var field in item)
                    if (field.Key is not ("type" or "image_url")) throw new ArgumentException($"image_url 内容块不支持字段 {SafeName(field.Key)}，只能包含 type 与 image_url；detail 应写在 image_url 对象内。");
                parts.Add(ChatImage(item, budget, supportsImages, modelId, provider)); images = true;
            }
            else throw new ArgumentException($"{provider} 暂不支持音频与文件内容；图片请使用 image_url。");
        }
        // Text-only block arrays keep their former flattened form.
        return images ? parts : JsonValue.Create(text.ToString())!;
    }

    private static JsonObject ChatImage(JsonObject item, ImageBudget budget, bool? supportsImages, string modelId, string provider)
    {
        RequireSupport(supportsImages, modelId);
        string? url = null, detail = null;
        if (item["image_url"] is JsonValue direct && direct.TryGetValue<string>(out var link)) url = link;
        else if (item["image_url"] is JsonObject source)
        {
            if (source.Any(p => p.Key is not ("url" or "detail"))) throw new ArgumentException("image_url 仅支持 url 与 detail 字段。");
            if (source["url"] is JsonValue value && value.TryGetValue<string>(out var address)) url = address;
            if (source["detail"] != null && !(source["detail"] is JsonValue level && level.TryGetValue<string>(out detail))) throw new ArgumentException("image_url.detail 应为字符串。");
        }
        CheckDetail(detail, "image_url.detail");
        // detail is a resolution hint that the upstream does not document; it is not forwarded.
        return new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = DataUrl(url, budget, provider) } };
    }

    private static void RequireSupport(bool? supportsImages, string modelId)
    {
        if (supportsImages == false) throw new ArgumentException($"模型 {modelId} 在目录中声明不支持图片输入，请改用支持图片的模型。");
    }

    private static void CheckDetail(string? detail, string field)
    {
        if (detail is not (null or "auto" or "low" or "high")) throw new ArgumentException($"{field} 仅支持 auto、low 或 high。");
    }

    public static string DataUrl(string? url, ImageBudget budget, string provider)
    {
        if (++budget.Count > MaxImages) throw new ArgumentException($"每次请求（含历史消息）最多 {MaxImages} 张图片。");
        if (string.IsNullOrEmpty(url)) throw new ArgumentException("image_url 缺少图片地址。");
        if (!url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"{provider} 上游只接受 base64 data URL 图片（如 data:image/png;base64,...），不支持网络图片链接或文件引用。");
        int comma = url.IndexOf(',');
        if (comma is < 0 or > 64) throw new ArgumentException("图片 data URL 格式无效。");
        string mime = url[5..comma].ToLowerInvariant() switch
        {
            "image/png;base64" => "image/png",
            "image/jpeg;base64" or "image/jpg;base64" => "image/jpeg",
            "image/webp;base64" => "image/webp",
            _ => throw new ArgumentException("图片仅支持 PNG、JPEG、WebP 格式的 base64 data URL。")
        };
        var encoded = url.AsSpan(comma + 1);
        if (encoded.Length > (MaxImageBytes + 2) / 3 * 4) throw new ArgumentException("单张图片不能超过 10 MB。");
        // The alphabet check also refuses whitespace, which Base64.IsValid would skip over.
        // IsValid checks the padding and yields the decoded size without decoding the image.
        if (encoded.Length == 0 || encoded.Length % 4 != 0 || encoded.ContainsAnyExcept(Base64Alphabet) || !Base64.IsValid(encoded, out int size) || size == 0) throw new ArgumentException("图片 base64 数据无效。");
        if (size > MaxImageBytes) throw new ArgumentException("单张图片不能超过 10 MB。");
        budget.Bytes += size;
        if (budget.Bytes > MaxTotalImageBytes) throw new ArgumentException("每次请求（含历史消息）的图片合计不能超过 20 MB。");
        // Only the file signature is compared, so 16 characters (12 bytes) are decoded.
        Span<byte> head = stackalloc byte[12];
        if (!Convert.TryFromBase64Chars(encoded[..Math.Min(16, encoded.Length)], head, out int written)) throw new ArgumentException("图片 base64 数据无效。");
        var data = head[..written];
        bool matches = mime switch
        {
            "image/png" => data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
            "image/jpeg" => data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
            _ => data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)
        };
        if (!matches) throw new ArgumentException("图片数据与 data URL 声明的格式不一致。");
        string prefix = "data:" + mime + ";base64,";
        return url.StartsWith(prefix, StringComparison.Ordinal) ? url : string.Concat(prefix, encoded);
    }

    // Reads one Responses input_image part with the same strictness as Chat image_url parts,
    // so a stray field fails instead of vanishing. Returns the unvalidated data URL and detail.
    private static (string Url, JsonNode? Detail) ResponsesImage(JsonObject item, string provider)
    {
        foreach (var field in item)
            if (field.Key is not ("type" or "image_url" or "detail" or "file_id")) throw new ArgumentException($"input_image 不支持字段 {SafeName(field.Key)}，只能包含 type、image_url 与 detail。");
        if (item["file_id"] != null) throw new ArgumentException($"{provider} 不支持 file_id 图片引用，请直接传入 base64 data URL。");
        // Responses takes the data URL itself; the Chat-style {"url": ...} object would
        // otherwise surface later as a misleading "missing image" error.
        if (item["image_url"] is not JsonValue address || !address.TryGetValue<string>(out var url)) throw new ArgumentException("input_image.image_url 应为 data URL 字符串，不使用 Chat 的 {\"url\": ...} 对象写法。");
        return (url, item["detail"]);
    }

    // Converts a Responses user message into Chat content parts; input_image becomes an
    // image_url part that the channel's Chat validation then checks once.
    public static JsonNode ResponsesUserContent(JsonNode? value, string provider)
    {
        if (value is JsonValue primitive && primitive.TryGetValue<string>(out var plain)) return JsonValue.Create(plain)!;
        if (value is not JsonArray blocks) throw new ArgumentException("Responses 消息内容应为文本或内容块数组。");
        var parts = new JsonArray();
        foreach (var block in blocks)
        {
            if (block is not JsonObject item) throw new ArgumentException("Responses 内容块格式无效。");
            switch (item["type"] is JsonValue kind && kind.TryGetValue<string>(out var type) ? type : null)
            {
                case "input_text" or "output_text" or "text":
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = item["text"]?.DeepClone() }); break;
                case "input_image":
                    var (url, detail) = ResponsesImage(item, provider);
                    var image = new JsonObject { ["url"] = url };
                    if (detail != null) image["detail"] = detail.DeepClone();
                    parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = image }); break;
                default: throw new ArgumentException($"{provider} 暂不支持音频与文件内容；图片请使用 input_image。");
            }
        }
        return parts;
    }

    // Validates a user message forwarded to an upstream Responses endpoint without
    // converting it: input_text parts and input_image parts with a checked data URL.
    // Returns the plain text, or a rebuilt part array with only the known fields.
    public static JsonNode NativeResponsesUserContent(JsonNode? value, ImageBudget budget, bool? supportsImages, string modelId, string provider)
    {
        if (value is JsonValue primitive && primitive.TryGetValue<string>(out var plain)) return JsonValue.Create(plain)!;
        if (value is not JsonArray blocks) throw new ArgumentException("Responses 消息内容应为文本或内容块数组。");
        var parts = new JsonArray();
        foreach (var block in blocks)
        {
            if (block is not JsonObject item) throw new ArgumentException("Responses 内容块格式无效。");
            string? type = item["type"] is JsonValue kind && kind.TryGetValue<string>(out var name) ? name : null;
            switch (type)
            {
                case "input_text" or "output_text" or "text":
                    if (item["text"] is not JsonValue data || !data.TryGetValue<string>(out var part)) throw new ArgumentException("文本内容块缺少 text 字符串。");
                    parts.Add(new JsonObject { ["type"] = type, ["text"] = part }); break;
                case "input_image":
                    RequireSupport(supportsImages, modelId);
                    var (url, detail) = ResponsesImage(item, provider);
                    string? level = null;
                    if (detail != null && !(detail is JsonValue d && d.TryGetValue<string>(out level))) throw new ArgumentException("input_image.detail 应为字符串。");
                    CheckDetail(level, "input_image.detail");
                    var image = new JsonObject { ["type"] = "input_image", ["image_url"] = DataUrl(url, budget, provider) };
                    if (level != null) image["detail"] = level;
                    parts.Add(image); break;
                default: throw new ArgumentException($"{provider} 暂不支持音频与文件内容；图片请使用 input_image。");
            }
        }
        return parts;
    }
}
