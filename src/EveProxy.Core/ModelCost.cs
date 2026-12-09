using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EveProxy.Core;

// Whether calling a model spends paid quota, as far as the channel says. A model counts as free
// only on positive evidence: a catalog price of zero, or a channel whose web service has no paid
// model at all. Whatever a catalog leaves unstated stays Unknown and is never shown as free.
public enum ModelCost { Unknown, Free, Paid }

public sealed record ModelEntry(string Id, ModelCost Cost);

public static class ModelCosts
{
    // DeepSeek and Qingyan reverse the free web chat and expose no paid model. Grok's list is a
    // preset whose access depends on the xAI subscription, and DeepAI Code and Buddy decide per
    // model from their catalogs, so for them the channel alone says nothing.
    public static ModelCost ForChannel(string provider) => provider is Providers.DeepSeek or Providers.Qingyan ? ModelCost.Free : ModelCost.Unknown;

    // The local /v1/models "free" field: true, false, or null when the channel does not say.
    public static bool? ToFlag(this ModelCost cost) => cost switch { ModelCost.Free => true, ModelCost.Paid => false, _ => null };

    // DeepAI Code prices each model in Theos per request. Only a price that reads as zero is free;
    // any other price is paid, and "premier" without a price also marks a paid model.
    public static ModelCost FromTheos(string? theosPerRequest, bool premier)
    {
        string price = (theosPerRequest ?? "").Trim();
        if (price.Length > 0)
            return decimal.TryParse(price, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal cost) && cost == 0 ? ModelCost.Free : ModelCost.Paid;
        return premier ? ModelCost.Paid : ModelCost.Unknown;
    }

    // Buddy catalogs carry no price. Only a badge that reads as a plan restriction ("Pro Only", "Pro",
    // "会员专享", "仅限…", "付费") marks a model free accounts cannot call (upstream code 11158).
    // CodeBuddy's "订阅优先" only moves subscribers ahead in the queue, and a badge not recognised
    // here ("New", "限时免费") says nothing about cost, so those and unbadged models stay Unknown.
    public static ModelCost FromBuddyTier(string? tier)
    {
        string label = (tier ?? "").Trim();
        if (label.Length == 0 || label.Contains("优先", StringComparison.Ordinal) || label.Contains("免费", StringComparison.Ordinal)) return ModelCost.Unknown;
        return BuddyPlanBadge.IsMatch(label) ? ModelCost.Paid : ModelCost.Unknown;
    }

    private static readonly Regex BuddyPlanBadge = new(@"\b(only|pro)\b|专享|仅限|付费|会员", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Label(ModelCost cost) => cost switch { ModelCost.Free => "免费", ModelCost.Paid => "付费", _ => "未标明" };

    // Reads a local /v1/models answer. Entries without a "free" field (the DeepSeek engine, or a
    // gateway from an older build) take the channel default; any other value counts as unknown.
    public static List<ModelEntry> ParseList(JsonElement root, string provider)
    {
        var result = new List<ModelEntry>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new FormatException("本地模型列表格式无效。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String) continue;
            string id = idValue.GetString()!;
            if (id.Length == 0 || !seen.Add(id)) continue;
            ModelCost cost = !item.TryGetProperty("free", out var free) ? ForChannel(provider) : free.ValueKind switch
            {
                JsonValueKind.True => ModelCost.Free,
                JsonValueKind.False => ModelCost.Paid,
                _ => ModelCost.Unknown
            };
            result.Add(new(id, cost));
        }
        return result;
    }

    // One sentence for the probe notice and the catalog status. Counts come first; the free IDs are
    // listed only when they are a strict subset, since otherwise they repeat the whole list. A
    // catalog that marks no model as free (Buddy) must not read as "zero free models".
    public static string Summary(IReadOnlyCollection<ModelEntry> models)
    {
        if (models.Count == 0) return "";
        int free = models.Count(m => m.Cost == ModelCost.Free), paid = models.Count(m => m.Cost == ModelCost.Paid);
        int unknown = models.Count - free - paid;
        if (unknown == models.Count) return "目录未标明哪些模型免费，实际以账号权限和上游计费为准。";
        if (free == 0 && unknown > 0) return $"目录未标明哪些模型免费：明确付费 {paid} 个，其余 {unknown} 个未标明，实际以账号权限和上游计费为准。";
        string text = $"免费 {free} 个，付费 {paid} 个" + (unknown > 0 ? $"，未标明 {unknown} 个" : "") + "。";
        if (free > 0 && free < models.Count) text += "免费模型：" + string.Join("、", models.Where(m => m.Cost == ModelCost.Free).Select(m => m.Id)) + "。";
        return text;
    }
}
