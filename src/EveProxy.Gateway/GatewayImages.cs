using System.Buffers.Text;

namespace EveProxy.Gateway;

internal static class GatewayImages
{
    public const long MaxRequestBytes = 32L * 1024 * 1024;
    private static readonly SearchValues<char> Whitespace = SearchValues.Create(" \t\r\n");
    internal static string SafeName(string v) => Regex.IsMatch(v, "^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant) ? v : "（无效字段名）";
    private static void CheckDetail(string? d, string f) => Arg(d is null or "auto" or "low" or "high", $"{f} 仅支持 auto、low 或 high。");

    public static JsonNode UserContent(JsonNode? value, bool? supportsImages, string modelId, string provider)
    {
        if (Str(value) is { } plain) return JsonValue.Create(plain)!;
        var blocks = value as JsonArray ?? throw new ArgumentException("消息内容应为文本或内容块数组。");
        var parts = new JsonArray(); var text = new StringBuilder(); bool images = false;
        foreach (var block in blocks)
        {
            var item = block as JsonObject ?? throw new ArgumentException("消息内容块格式无效。"); string? type = Str(item["type"]);
            if (type == "text") { string part = ReqStr(item["text"], "文本内容块缺少 text 字符串。"); text.Append(part); parts.Add(new JsonObject { ["type"] = "text", ["text"] = part }); }
            else if (type == "image_url")
            {
                foreach (var f in item) Arg(f.Key is "type" or "image_url", $"image_url 内容块不支持字段 {SafeName(f.Key)}，只能包含 type 与 image_url；detail 应写在 image_url 对象内。");
                Arg(supportsImages != false, $"模型 {modelId} 在目录中声明不支持图片输入，请改用支持图片的模型。");
                string? url = Str(item["image_url"]), detail = null;
                if (url == null && item["image_url"] is JsonObject src) { Arg(src.All(x => x.Key is "url" or "detail"), "image_url 仅支持 url 与 detail 字段。"); url = Str(src["url"]); if (src["detail"] != null) detail = ReqStr(src["detail"], "image_url.detail 应为字符串。"); }
                CheckDetail(detail, "image_url.detail"); parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = DataUrl(url, provider) } }); images = true;
            }
            else throw new ArgumentException($"{provider} 暂不支持音频与文件内容；图片请使用 image_url。");
        }
        return images ? parts : JsonValue.Create(text.ToString())!;
    }

    public static string DataUrl(string? url, string provider)
    {
        Arg(!string.IsNullOrEmpty(url), "image_url 缺少图片地址。");
        Arg(url!.StartsWith("data:", StringComparison.OrdinalIgnoreCase), $"{provider} 上游只接受 base64 data URL 图片（如 data:image/png;base64,...），不支持网络图片链接或文件引用。");
        int comma = url.IndexOf(','); Arg(comma is >= 0 and <= 64, "图片 data URL 格式无效。");
        string mime = url[5..comma].ToLowerInvariant() switch { "image/png;base64" => "image/png", "image/jpeg;base64" or "image/jpg;base64" => "image/jpeg", "image/webp;base64" => "image/webp", _ => throw new ArgumentException("图片仅支持 PNG、JPEG、WebP 格式的 base64 data URL。") };
        var enc = url.AsSpan(comma + 1);
        Arg(enc.Length > 0 && enc.Length % 4 == 0 && !enc.ContainsAny(Whitespace) && Base64.IsValid(enc, out int sz) && sz > 0, "图片 base64 数据无效。");
        Span<byte> head = stackalloc byte[12]; Arg(Convert.TryFromBase64Chars(enc[..Math.Min(16, enc.Length)], head, out int w), "图片 base64 数据无效。");
        var d = head[..w];
        Arg(mime switch { "image/png" => d.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]), "image/jpeg" => d.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]), _ => d.Length >= 12 && d.StartsWith("RIFF"u8) && d[8..12].SequenceEqual("WEBP"u8) }, "图片数据与 data URL 声明的格式不一致。");
        string prefix = "data:" + mime + ";base64,"; return url.StartsWith(prefix, StringComparison.Ordinal) ? url : string.Concat(prefix, enc);
    }

    public static JsonNode ResponsesUserContent(JsonNode? value, string provider, bool native = false, bool? supportsImages = null, string modelId = "")
    {
        if (Str(value) is { } plain) return JsonValue.Create(plain)!;
        var blocks = value as JsonArray ?? throw new ArgumentException("Responses 消息内容应为文本或内容块数组。"); var parts = new JsonArray();
        foreach (var block in blocks)
        {
            var item = block as JsonObject ?? throw new ArgumentException("Responses 内容块格式无效。"); string? type = Str(item["type"]);
            if (type is "input_text" or "output_text" or "text") parts.Add(new JsonObject { ["type"] = native ? type : "text", ["text"] = native ? ReqStr(item["text"], "文本内容块缺少 text 字符串。") : item["text"]?.DeepClone() });
            else if (type == "input_image")
            {
                foreach (var f in item) Arg(f.Key is "type" or "image_url" or "detail" or "file_id", $"input_image 不支持字段 {SafeName(f.Key)}，只能包含 type、image_url 与 detail。");
                Arg(item["file_id"] == null, $"{provider} 不支持 file_id 图片引用，请直接传入 base64 data URL。");
                string url = ReqStr(item["image_url"], "input_image.image_url 应为 data URL 字符串，不使用 Chat 的 {\"url\": ...} 对象写法。");
                if (native) { Arg(supportsImages != false, $"模型 {modelId} 在目录中声明不支持图片输入，请改用支持图片的模型。"); string? lv = item["detail"] == null ? null : ReqStr(item["detail"], "input_image.detail 应为字符串。"); CheckDetail(lv, "input_image.detail"); var img = new JsonObject { ["type"] = "input_image", ["image_url"] = DataUrl(url, provider) }; if (lv != null) img["detail"] = lv; parts.Add(img); }
                else { var img = new JsonObject { ["url"] = url }; if (item["detail"] != null) img["detail"] = item["detail"]!.DeepClone(); parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = img }); }
            }
            else throw new ArgumentException($"{provider} 暂不支持音频与文件内容；图片请使用 input_image。");
        }
        return parts;
    }
}
