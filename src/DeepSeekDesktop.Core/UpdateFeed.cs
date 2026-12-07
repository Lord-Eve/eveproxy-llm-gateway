using System.Text.Json;

namespace DeepSeekDesktop.Core;

// Split: the release also publishes its manifest and one package per component (UpdateManifest), with their sizes.
// Product: the names the release's packages carry (UpdateProduct); null means this build's own.
public sealed record DesktopRelease(Version Version, string PageUrl, long PackageSize = 0, IReadOnlyDictionary<string, long>? ComponentSizes = null, UpdateProduct? Product = null)
{
    public UpdateProduct Names => Product ?? UpdateProduct.Current;
    public string PackageName => Names.Package(Version) + ".zip";
    public string ManifestName => UpdateManifest.FileName(Version, Names);
    public bool Split => ComponentSizes != null;
}

public sealed record UpdateProgress(string Message, double? Fraction = null);

// Tracks a download by the size of its destination file; the GitHub CLI reports no progress when redirected.
public sealed class DownloadWatch(TimeSpan stallLimit)
{
    private long last = -1;
    private DateTimeOffset since;

    public bool Stalled(long bytes, DateTimeOffset now)
    {
        if (bytes != last) { last = bytes; since = now; return false; }
        return now - since >= stallLimit;
    }

    public static UpdateProgress Report(long bytes, long total, string what = "更新包", string note = "")
    {
        static string Megabytes(long value) => (value / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        if (total <= 0) return new($"正在下载{what}：已下载 {Megabytes(bytes)} MB，可取消；{note}完成后将退出并重启程序…");
        double fraction = Math.Clamp((double)bytes / total, 0, 1);
        return new($"正在下载{what}：{Megabytes(bytes)} / {Megabytes(total)} MB（{fraction:0%}），可取消；{note}完成后将退出并重启程序…", fraction);
    }
}

public static class UpdateFeed
{
    // The only place the GitHub repository is named; release lookup, download and the releases page derive from it.
    public const string Repository = "Lord-Eve/eveproxy-llm-gateway";
    public const string ReleasesUrl = "https://github.com/" + Repository + "/releases";

    public static DesktopRelease Latest(string json) => Latest(json, UpdateProduct.Known);

    // The newest release carrying the Windows package under one of `products`' names (the first that matches).
    // Builds up to 1.2.2 behave as Latest(json, [UpdateProduct.Legacy]): they never see an EveProxy-only release.
    public static DesktopRelease Latest(string json, IReadOnlyList<UpdateProduct> products)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("更新信息格式不正确，请稍后重试。");
        DesktopRelease? latest = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object ||
                !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String)
                continue;
            string value = tag.GetString()!;
            if (!value.StartsWith('v') || !Version.TryParse(value[1..], out var version) || version.Build < 0 || version.Revision >= 0)
                continue;
            // The project's published previews have numeric tags and prerelease=true.
            // Only advertise releases containing the matching Windows desktop package.
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;
            static long Size(JsonElement asset) => asset.TryGetProperty("size", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long bytes) && bytes > 0 ? bytes : 0;
            // An interrupted upload can leave an asset with size 0 or a state other than "uploaded"; such an asset
            // counts as missing. Assets that report neither field are accepted.
            static bool Usable(JsonElement asset) =>
                !(asset.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && (!size.TryGetInt64(out long bytes) || bytes <= 0)) &&
                !(asset.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String && state.GetString() != "uploaded");
            JsonElement Asset(string wanted) => assets.EnumerateArray().FirstOrDefault(a => a.ValueKind == JsonValueKind.Object &&
                a.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() == wanted && Usable(a));
            UpdateProduct? product = null; JsonElement package = default;
            foreach (var candidate in products)
            {
                package = Asset(candidate.Package(version) + ".zip");
                if (package.ValueKind == JsonValueKind.Object) { product = candidate; break; }
            }
            if (product == null)
                continue;
            // Split updates need the manifest and every component package; otherwise the full package is used.
            Dictionary<string, long>? components = new();
            foreach (string component in UpdateManifest.Names)
            {
                var asset = Asset(UpdateManifest.PackageName(version, component, product));
                if (asset.ValueKind != JsonValueKind.Object) { components = null; break; }
                components[component] = Size(asset);
            }
            if (Asset(UpdateManifest.FileName(version, product)).ValueKind != JsonValueKind.Object) components = null;
            if (latest == null || version > latest.Version)
                latest = new DesktopRelease(version, $"{ReleasesUrl}/tag/v{version}", Size(package), components, product);
        }
        return latest ?? throw new InvalidDataException("暂未找到可下载的 Windows 版本，请前往下载页查看。");
    }
}
