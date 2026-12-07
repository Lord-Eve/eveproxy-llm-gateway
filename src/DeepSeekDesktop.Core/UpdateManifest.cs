using System.Security.Cryptography;
using System.Text.Json;

namespace DeepSeekDesktop.Core;

// The files of one update component, by '/'-separated path relative to the installation, with their SHA-256.
public sealed record UpdateComponent(string Name, IReadOnlyDictionary<string, string> Files);

// A release's three separately downloadable components. The app component (executable, updater, documents and
// corresponding source) changes with every release; the private .NET runtime and the engine change only when
// their pinned versions do, so an update downloads them only when the installed files differ from the release.
// Published as {product}-{version}-win-x64.manifest.json next to one package per component (UpdateProduct).
public sealed class UpdateManifest
{
    public const string App = "app", Runtime = "runtime", Engine = "engine";
    public static readonly IReadOnlyList<string> Names = [App, Runtime, Engine];

    private UpdateManifest(Version version, IReadOnlyList<UpdateComponent> components) { Version = version; Components = components; }

    public Version Version { get; }
    public IReadOnlyList<UpdateComponent> Components { get; }
    public UpdateComponent this[string name] => Components.First(c => c.Name == name);

    public static string FileName(Version version, UpdateProduct? product = null) => (product ?? UpdateProduct.Current).Package(version) + ".manifest.json";
    public static string PackageName(Version version, string component, UpdateProduct? product = null) => (product ?? UpdateProduct.Current).Package(version) + $"-{component}.zip";

    // Components partition the package: runtime\ is the private runtime; engine\, engine-lock.json and the
    // engine's corresponding source archive are the pinned engine; every other file belongs to the app.
    // tools/publish-windows.ps1 partitions the release the same way.
    public static string ComponentOf(string relative) =>
        relative.StartsWith(UpdatePackage.RuntimeFolder + "/", StringComparison.OrdinalIgnoreCase) ? Runtime
        : relative.StartsWith("engine/", StringComparison.OrdinalIgnoreCase) || relative.Equals("engine-lock.json", StringComparison.OrdinalIgnoreCase) ||
          (relative.StartsWith("source/vendor/", StringComparison.OrdinalIgnoreCase) && relative.EndsWith("-source.tar.gz", StringComparison.OrdinalIgnoreCase)) ? Engine
        : App;

    public static string Label(string component) => component switch { App => "程序", Runtime => "运行时", Engine => "引擎", _ => component };

    public static UpdateManifest Parse(string json, Version version, UpdateProduct? product = null)
    {
        product ??= UpdateProduct.Current;
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var tag) || tag.ValueKind != JsonValueKind.String || tag.GetString() != version.ToString())
            throw new InvalidDataException("更新清单与发布版本不一致。");
        if (!root.TryGetProperty("components", out var listed) || listed.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("更新清单格式不正确。");
        var components = new Dictionary<string, UpdateComponent>();
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in listed.EnumerateObject())
        {
            if (!Names.Contains(component.Name) || components.ContainsKey(component.Name))
                throw new InvalidDataException("更新清单包含未知或重复的组件。");
            if (component.Value.ValueKind != JsonValueKind.Object || !component.Value.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("更新清单格式不正确。");
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.EnumerateObject())
            {
                UpdatePackage.CheckRelative(file.Name);
                if (ComponentOf(file.Name) != component.Name || !all.Add(file.Name))
                    throw new InvalidDataException("更新清单的文件归属不正确。");
                string? hash = file.Value.ValueKind == JsonValueKind.String ? file.Value.GetString() : null;
                if (hash is not { Length: 64 } || !hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                    throw new InvalidDataException("更新清单的校验值格式不正确。");
                if (all.Count > UpdatePackage.MaxFiles) throw new InvalidDataException("更新清单文件数量异常。");
                map.Add(file.Name, hash);
            }
            components.Add(component.Name, new UpdateComponent(component.Name, map));
        }
        if (components.Count != Names.Count) throw new InvalidDataException("更新清单缺少组件。");
        var app = components[App].Files; var engine = components[Engine].Files;
        if (!app.ContainsKey(product.Executable) || !app.ContainsKey(product.Updater) ||
            !engine.ContainsKey("engine/ds-free-api.exe") || !engine.ContainsKey("engine-lock.json") ||
            !components[Runtime].Files.Keys.Any(UpdatePackage.IsHostResolver))
            throw new InvalidDataException("更新清单缺少必要程序文件。");
        return new UpdateManifest(version, Names.Select(n => components[n]).ToList());
    }

    // The components to download: the app always (it carries the new executable and updater), and the runtime
    // or engine when any of their files is missing from the installation or differs from the release.
    public IReadOnlyList<UpdateComponent> Needed(string install, CancellationToken cancellation = default) =>
        Components.Where(c => c.Name == App || !Installed(install, c, cancellation)).ToList();

    public static bool Installed(string install, UpdateComponent component, CancellationToken cancellation = default)
    {
        foreach (var (relative, hash) in component.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            string path = Path.Combine(install, relative.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                using var stream = File.OpenRead(path);
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(hash, StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        return true;
    }

    // "运行时与引擎未变化，无需下载；" for the components that the installation already has.
    public string Unchanged(IReadOnlyList<UpdateComponent> needed)
    {
        var kept = Components.Where(c => !needed.Contains(c)).Select(c => Label(c.Name)).ToList();
        return kept.Count == 0 ? "" : string.Join("与", kept) + "未变化，无需下载；";
    }
}
