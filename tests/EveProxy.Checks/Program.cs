using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveProxy.Core;

int assertions = 0;
void Check(bool value, string message) { assertions++; if (!value) throw new Exception(message); }
void Invalid(Action action, string message) { bool rejected = false; try { action(); } catch (ArgumentException) { rejected = true; } Check(rejected, message); }

var s = new Settings();
Check(s.ApiKey.Length >= 48 && s.ApiKey != Settings.NewKey(), "Generated keys must be independent.");
Invalid(() => s.Validate(), "Starting with no enabled accounts must fail.");
s.Validate(false);
s.Accounts.Add(new Account { Name = "Fixture", Login = "fixture@example.test", Password = "test-quote\"\\\n密码🐳", DeviceId = "fixture-device-only-not-real" });
s.Validate();
var config = EngineConfig.Render(s, "fixture-admin-secret");
Check(config.Contains("host = \"127.0.0.1\""), "Only loopback may be exposed.");
Check(config.Contains("cors_origins = []"), "Untrusted browser origins must not be enabled.");
Check(config.Contains("password_hash = \"!desktop-managed-disabled\""), "Web setup must be locked before listening.");
Check(config.Contains("密码🐳"), "Unicode scalars must remain valid TOML.");
Check(EngineConfig.Quote("\"\n[server]\nhost=\"0.0.0.0\"\\") == "\"\\\"\\n[server]\\nhost=\\\"0.0.0.0\\\"\\\\\"", "Strings must not inject TOML tables.");
Check(EngineConfig.Quote("\0\u007f\b\t") == "\"\\u0000\\u007F\\u0008\\t\"", "Control characters must be escaped.");
var originalPort = s.Port; s.Port = 80; Invalid(() => s.Validate(), "Privileged ports must be rejected."); s.Port = originalPort;
s.Accounts.Add(new Account { Name = "Duplicate", Login = "FIXTURE@EXAMPLE.TEST", Password = "different", DeviceId = "other-device" });
Invalid(() => s.Validate(), "Duplicate enabled logins must fail."); s.Accounts.RemoveAt(1);
s.Accounts.Add(new Account { Login = "13800138000", Password = "other-password", DeviceId = s.Accounts[0].DeviceId });
Invalid(() => s.Validate(), "Reusing an enabled device ID must fail.");
s.Accounts[1].Enabled = false; s.Validate();
Check(!EngineConfig.Render(s, "fixture-admin-secret").Contains("13800138000"), "Disabled accounts must not reach the engine.");
var before = s.ApiKey; s.ApiKey = "x\n"; Invalid(() => s.Validate(), "API keys must not inject headers."); s.ApiKey = before;
s.ProxyUrl = "file:///tmp/test"; Invalid(() => s.Validate(), "Non-network proxies must fail."); s.ProxyUrl = "";
var redacted = LogRedactor.Redact($"{s.Accounts[0].Password} {s.Accounts[0].Login} {s.ApiKey} fixture-admin-secret", s, "fixture-admin-secret");
Check(!redacted.Contains(s.ApiKey) && !redacted.Contains(s.Accounts[0].Password) && !redacted.Contains("fixture@example.test"), "Logs must hide saved credentials.");
Check(LogRedactor.Redact("authorization: Bearer not-in-settings", s, "fixture-admin-secret").Contains("隐藏整行"), "Unknown upstream tokens must also be hidden.");
string jwt = AdminToken.Create("fixture-admin-secret");
var parts = jwt.Split('.');
string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
Check(parts[2] == B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes("fixture-admin-secret"), Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]))), "Admin JWT signatures must match engine HMAC verification.");
var bytes = Convert.FromBase64String(parts[1].Replace('-', '+').Replace('_', '/').PadRight((parts[1].Length + 3) / 4 * 4, '='));
using var payload = JsonDocument.Parse(bytes);
Check(payload.RootElement.GetProperty("exp").GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "Admin JWT must be current.");
if (args.Length == 2 && args[0] == "--fixture")
{
    s.ApiKey = "sk-local-fixture-only-01234567890123456789";
    File.WriteAllText(args[1], EngineConfig.Render(s, "fixture-admin-secret"), new UTF8Encoding(false));
}
Check(JsonSerializer.Deserialize<Settings>("""{"Port":22217}""")!.ServiceDesired == null, "Settings saved by older versions must load with no recorded service state.");
Check(JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(new Settings { ServiceDesired = true }))!.ServiceDesired == true, "The remembered service state must survive saving.");
Check(ServiceLaunch.ShouldStart(true, false, false), "A remembered running service must start on launch.");
Check(!ServiceLaunch.ShouldStart(false, false, false) && !ServiceLaunch.ShouldStart(null, false, false), "A stopped or never-started service must stay stopped.");
Check(ServiceLaunch.ShouldStart(false, true, false) && ServiceLaunch.ShouldStart(null, true, false), "--start-service must override the saved state.");
Check(ServiceLaunch.ShouldStart(false, false, true), "An update must restore a service that was running.");
Check(ServiceLaunch.AfterUpdateResume(null, true) == true && ServiceLaunch.AfterUpdateResume(null, false) == null, "Updating from a version without the field must record only a running service.");
Check(ServiceLaunch.AfterUpdateResume(false, true) == false && ServiceLaunch.AfterUpdateResume(true, false) == true, "An update must not overwrite a recorded choice.");
Check(ServiceLaunch.RetryDelay(0) == TimeSpan.FromSeconds(10) && ServiceLaunch.RetryDelays.Zip(ServiceLaunch.RetryDelays.Skip(1)).All(p => p.First <= p.Second), "Automatic-start retries must back off.");
Check(ServiceLaunch.RetryDelay(ServiceLaunch.RetryDelays.Count) == null && ServiceLaunch.RetryDelay(-1) == null, "Automatic-start retries must stop after the last delay.");
Check(ServiceLaunch.RetryDelays.Aggregate(TimeSpan.Zero, (sum, d) => sum + d) == TimeSpan.FromMinutes(3), "All automatic-start retries together must span about three minutes.");
Check(ServiceLaunch.Has(["--tray", "--START-SERVICE"], ServiceLaunch.StartServiceArgument) && !ServiceLaunch.Has(["--tray"], ServiceLaunch.StartServiceArgument), "Launch arguments must match exactly, ignoring case.");
using var unavailable = JsonDocument.Parse("""{"idle":0,"busy":0,"error":0,"invalid":1}""");
Check(!PoolStatus.Parse(unavailable.RootElement).HasUsableAccount, "Listening with an invalid account must not imply chat readiness.");
using var busyPool = JsonDocument.Parse("""{"idle":0,"busy":1,"error":0,"invalid":0}""");
Check(PoolStatus.Parse(busyPool.RootElement).HasUsableAccount, "Busy accounts must not be classified as failed.");
using var partialPool = JsonDocument.Parse("""{"idle":1,"busy":0,"error":1,"invalid":0}""");
Check(PoolStatus.Parse(partialPool.RootElement).HasFailures && PoolStatus.Parse(partialPool.RootElement).HasUsableAccount, "Partial account failures must remain visible.");
using var blockedPool = JsonDocument.Parse("""{"idle":0,"busy":0,"error":0,"invalid":0,"blocked":1}""");
var blocked = PoolStatus.Parse(blockedPool.RootElement);
Check(blocked.Blocked == 1 && blocked.HasUsableAccount && blocked.HasFailures && blocked.Title == "出口网络被拒" && blocked.Detail.Contains("更换代理节点") && !blocked.Detail.Contains("登录错误"), "An exit-network refusal must name the network, not the login, and keep retests possible.");
Check(PoolStatus.Parse(unavailable.RootElement).Blocked == 0 && PoolStatus.Parse(unavailable.RootElement).Title == "无可用账号", "Status without a blocked field must keep the former reading.");
bool rejectedMissing = false;
using var missingPool = JsonDocument.Parse("{}");
try { PoolStatus.Parse(missingPool.RootElement); } catch (KeyNotFoundException) { rejectedMissing = true; }
Check(rejectedMissing, "Missing status data must not be silently interpreted as zero.");
string Release(string tag, bool draft = false, bool package = true) => JsonSerializer.Serialize(new
{
    tag_name = tag, draft, prerelease = true, html_url = "https://untrusted.example/",
    assets = package ? new[] { new { name = $"EveProxy-{tag[1..]}-win-x64.zip" } } : []
});
var latest = UpdateFeed.Latest("[" + string.Join(',', Release("v0.2.9"), Release("v0.2.10"), Release("v9.0.0", draft: true), Release("v8.0.0", package: false), Release("vbad")) + "]");
Check(latest.Version == new Version(0, 2, 10), "Update checks must compare numeric versions and skip drafts, missing packages and malformed tags.");
Check(latest.PageUrl == UpdateFeed.ReleasesUrl + "/tag/v0.2.10", "Update links must stay on the project's trusted GitHub release page.");
Check(UpdateFeed.Latest("[" + Release("v0.1.3") + "]").Version == new Version(0, 1, 3), "Published preview releases must be discoverable.");
bool missingRelease = false;
try { _ = UpdateFeed.Latest("[" + Release("v9.0.0", draft: true) + "]"); } catch (InvalidDataException) { missingRelease = true; }
Check(missingRelease, "An empty compatible release feed must not claim the app is up to date.");
bool invalidFeed = false;
try { _ = UpdateFeed.Latest("{}"); } catch (InvalidDataException) { invalidFeed = true; }
Check(invalidFeed, "An API error object must not be interpreted as a release list.");
Check(latest.PackageSize == 0, "Releases without a reported asset size must fall back to byte counts without a percentage.");
var sized = UpdateFeed.Latest("""[{"tag_name":"v0.7.0","draft":false,"assets":[{"name":"EveProxy-0.7.0-win-x64.zip.sha256","size":100},{"name":"EveProxy-0.7.0-win-x64.zip","size":160280982}]}]""");
Check(sized.PackageSize == 160280982, "The update package size must come from the matching ZIP asset, not its checksum file.");
var half = DownloadWatch.Report(80140491, sized.PackageSize);
Check(half.Fraction is > 0.49 and < 0.51 && half.Message.Contains("76.4 / 152.9 MB") && half.Message.Contains("50%"), "Download progress must show megabytes and a percentage when the size is known.");
Check(DownloadWatch.Report(200_000_000, sized.PackageSize).Fraction == 1 && DownloadWatch.Report(1048576, 0) is { Fraction: null } unknown && unknown.Message.Contains("已下载 1.0 MB"), "Progress must clamp overshoot and stay indeterminate without a known size.");
var watch = new DownloadWatch(TimeSpan.FromSeconds(60)); var clock = DateTimeOffset.UnixEpoch;
Check(!watch.Stalled(0, clock) && !watch.Stalled(0, clock.AddSeconds(59)) && watch.Stalled(0, clock.AddSeconds(60)), "A download receiving no data for the stall limit must be reported as stalled.");
Check(!watch.Stalled(10, clock.AddSeconds(61)) && !watch.Stalled(10, clock.AddSeconds(120)) && watch.Stalled(10, clock.AddSeconds(121)), "New data must restart the stall timer.");

// Split updates: the release manifest, choosing components by the installed files, verified component
// extraction and pruning of the previous runtime. Temporary directories only.
string SplitRelease(string version, params string[] skip) => JsonSerializer.Serialize(new[] { new
{
    tag_name = "v" + version, draft = false,
    assets = new[] { $"EveProxy-{version}-win-x64.zip", UpdateManifest.FileName(new Version(version)) }
        .Concat(UpdateManifest.Names.Select(n => UpdateManifest.PackageName(new Version(version), n)))
        .Where(n => !skip.Contains(n)).Select((n, i) => new { name = n, size = 1000 + i }).ToArray()
} });
var split = UpdateFeed.Latest(SplitRelease("1.1.0"));
Check(split.Split && split.ComponentSizes!["app"] == 1002 && split.ComponentSizes["runtime"] == 1003 && split.ComponentSizes["engine"] == 1004 && split.PackageSize == 1000,
    "A release with a manifest and all three component packages must offer a split update with each package size.");
Check(!UpdateFeed.Latest(SplitRelease("1.1.0", UpdateManifest.PackageName(new Version(1, 1, 0), "runtime"))).Split &&
      !UpdateFeed.Latest(SplitRelease("1.1.0", UpdateManifest.FileName(new Version(1, 1, 0)))).Split,
    "A release missing the manifest or any component package must fall back to the full package.");
Check(UpdateFeed.ReleasesUrl == "https://github.com/" + UpdateFeed.Repository + "/releases", "Release links must point at the project's repository.");
string Interrupted(string name, string field) => SplitRelease("1.1.0").Replace($"{{\"name\":\"{name}\",\"size\":", $"{{\"name\":\"{name}\",{field},\"ignored\":");
Check(!UpdateFeed.Latest(Interrupted(UpdateManifest.PackageName(new Version(1, 1, 0), "runtime"), "\"size\":0")).Split &&
      !UpdateFeed.Latest(Interrupted(UpdateManifest.FileName(new Version(1, 1, 0)), "\"state\":\"starter\",\"size\":5")).Split &&
      UpdateFeed.Latest(Interrupted(UpdateManifest.FileName(new Version(1, 1, 0)), "\"state\":\"uploaded\",\"size\":5")).Split,
    "A component or manifest left empty or unfinished by an interrupted upload must fall back to the full package.");
Check(UpdateFeed.Latest("[" + SplitRelease("1.0.0")[1..^1] + "," + Interrupted("EveProxy-1.1.0-win-x64.zip", "\"size\":0")[1..^1] + "]").Version == new Version(1, 0, 0),
    "A release whose full package is empty must not be offered.");
var plan = DownloadWatch.Report(512 * 1024, 1024 * 1024, "程序", "运行时与引擎未变化，无需下载；");
Check(plan.Message.StartsWith("正在下载程序：0.5 / 1.0 MB（50%）", StringComparison.Ordinal) && plan.Message.Contains("运行时与引擎未变化，无需下载；完成后"), "Split download progress must name what is downloaded and what is not.");

// Rename bridge: builds up to 1.2.2 recognize only legacy-named packages, so the last legacy-named release is the newest
// version they are offered, however far EveProxy-named releases have gone; the bridge recognizes both and goes on.
string NamedRelease(string version, UpdateProduct product) => JsonSerializer.Serialize(new
{
    tag_name = "v" + version, draft = false,
    assets = new[] { product.Package(new Version(version)) + ".zip", UpdateManifest.FileName(new Version(version), product) }
        .Concat(UpdateManifest.Names.Select(n => UpdateManifest.PackageName(new Version(version), n, product)))
        .Select((n, i) => new { name = n, size = 1000 + i }).ToArray()
});
string renamedFeed = "[" + string.Join(',', NamedRelease("100.0.0", UpdateProduct.EveProxy), NamedRelease("1.3.0", UpdateProduct.EveProxy),
    NamedRelease("1.2.3", UpdateProduct.Legacy), NamedRelease("1.2.2", UpdateProduct.Legacy)) + "]";
var legacyView = UpdateFeed.Latest(renamedFeed, [UpdateProduct.Legacy]);
Check(legacyView.Version == new Version(1, 2, 3) && legacyView.Names == UpdateProduct.Legacy && legacyView.Split && legacyView.PackageName == "DeepSeekDesktop-1.2.3-win-x64.zip",
    "A build that knows only the legacy names must be offered the last legacy-named release, not a newer EveProxy release.");
var bridgeView = UpdateFeed.Latest(renamedFeed);
Check(bridgeView.Version == new Version(100, 0, 0) && bridgeView.Names == UpdateProduct.EveProxy && bridgeView.Split &&
      bridgeView.PackageName == "EveProxy-100.0.0-win-x64.zip" && bridgeView.ManifestName == "EveProxy-100.0.0-win-x64.manifest.json" &&
      bridgeView.ComponentSizes!["app"] == 1002,
    "The bridge must offer the newest EveProxy-named release with its own package names.");
Check(UpdateFeed.Latest("[" + NamedRelease("1.2.3", UpdateProduct.Legacy) + "]").Names == UpdateProduct.Legacy, "Legacy-named releases must stay recognizable.");
Check(UpdateProduct.Known.Contains(UpdateProduct.Current) && UpdateProduct.Known[0] == UpdateProduct.EveProxy && UpdateProduct.EveProxy.Updater == "EveProxy.Updater.exe",
    "This build's names must be among those it recognizes, EveProxy first.");

string splitRoot = Path.Combine(Path.GetTempPath(), "eveproxy-split-checks-" + Guid.NewGuid().ToString("N"));
try
{
    var version = new Version(1, 1, 0);
    string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    var files = new Dictionary<string, string>
    {
        ["EveProxy.exe"] = "app-1.1.0", ["EveProxy.Updater.exe"] = "updater-1.1.0", ["docs/README.md"] = "docs",
        ["runtime/host/fxr/10.0.16/hostfxr.dll"] = "fxr-16", ["runtime/shared/Microsoft.NETCore.App/10.0.16/coreclr.dll"] = "clr-16",
        ["engine/ds-free-api.exe"] = "engine-0.5.1", ["engine-lock.json"] = "lock-0.5.1",
        ["source/vendor/ds-free-api-v0.5.1-source.tar.gz"] = "engine-source", ["source/vendor/engine-lock.json"] = "source-lock",
    };
    string ManifestJson(Dictionary<string, string> content, string release = "1.1.0") => JsonSerializer.Serialize(new
    {
        version = release,
        components = UpdateManifest.Names.ToDictionary(n => n, n => new { files = content.Where(f => UpdateManifest.ComponentOf(f.Key) == n).ToDictionary(f => f.Key, f => Hash(f.Value)) })
    });
    var manifest = UpdateManifest.Parse(ManifestJson(files), version);
    Check(manifest.Components.Select(c => c.Name).SequenceEqual(UpdateManifest.Names) && manifest["runtime"].Files.Count == 2 && manifest["app"].Files.ContainsKey("docs/README.md"),
        "A valid manifest must list the app, runtime and engine files.");
    Check(manifest["engine"].Files.ContainsKey("source/vendor/ds-free-api-v0.5.1-source.tar.gz") && manifest["app"].Files.ContainsKey("source/vendor/engine-lock.json"),
        "The engine's corresponding source travels with the engine; the rest of the source with the app.");
    bool Rejected(string json) { try { UpdateManifest.Parse(json, version); return false; } catch (InvalidDataException) { return true; } catch (JsonException) { return true; } }
    Check(Rejected(ManifestJson(files, "1.0.9")), "A manifest of another release must be rejected.");
    Check(Rejected(ManifestJson(files).Replace("\"engine\":", "\"extras\":")), "Unknown or missing components must be rejected.");
    Check(Rejected(ManifestJson(files).Replace("\"docs/README.md\"", "\"runtime/README.md\"")), "A file listed under the wrong component must be rejected.");
    foreach (string unsafePath in new[] { "../escape.txt", "docs/CON.txt", "docs/a:b", "docs/trailing. ", "docs//x",
        "docs/COM¹.txt", "docs/COM².txt", "docs/COM³.txt", "docs/LPT¹.txt", "docs/LPT².txt", "docs/lpt³.log" })
        Check(Rejected(ManifestJson(files).Replace("\"docs/README.md\"", JsonSerializer.Serialize(unsafePath))), "Unsafe manifest paths must be rejected: " + unsafePath);
    // v1.0.3: CheckRelative must reject all six Windows superscript device names regardless of case or extension.
    foreach (string dev in new[] { "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", "com¹.dll", "lpt².exe", "sub/COM³" })
    {
        bool devRejected = false;
        try { UpdatePackage.CheckRelative(dev); } catch (InvalidDataException) { devRejected = true; }
        Check(devRejected, "CheckRelative must reject Windows superscript reserved device name: " + dev);
    }
    Check(Rejected(ManifestJson(files).Replace(Hash("docs"), Hash("docs").ToUpperInvariant())) && Rejected(ManifestJson(files).Replace(Hash("docs"), "abc")), "Malformed hashes must be rejected.");
    Check(Rejected(ManifestJson(files.Where(f => !f.Key.Contains("hostfxr")).ToDictionary(f => f.Key, f => f.Value))) &&
          Rejected(ManifestJson(files.Where(f => f.Key != "EveProxy.Updater.exe").ToDictionary(f => f.Key, f => f.Value))),
        "A manifest without the runtime's host resolver or the updater must be rejected.");
    Check(Rejected(ManifestJson(new Dictionary<string, string>(files) { ["docs/readme.MD"] = "twice" })), "Case-insensitive duplicate paths must be rejected.");

    // Choose components by comparing the installed files with the manifest.
    string install = Path.Combine(splitRoot, "install");
    void Install(string relative, string text) { string path = Path.Combine(install, relative); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
    foreach (var (relative, text) in files) Install(relative, text);
    Install("EveProxy.exe", "app-1.0.9");
    var needed = manifest.Needed(install);
    Check(needed.Select(c => c.Name).SequenceEqual(new[] { "app" }) && manifest.Unchanged(needed) == "运行时与引擎未变化，无需下载；",
        "An installation with the release's runtime and engine must download only the app.");
    Install("engine/ds-free-api.exe", "engine-0.5.0");
    File.Delete(Path.Combine(install, "runtime/shared/Microsoft.NETCore.App/10.0.16/coreclr.dll"));
    needed = manifest.Needed(install);
    Check(needed.Select(c => c.Name).SequenceEqual(new[] { "app", "runtime", "engine" }) && manifest.Unchanged(needed) == "",
        "A changed engine file or a missing runtime file must download that component.");

    // Verified component extraction into one shared staging directory.
    string Package(string component, Dictionary<string, string> content, params (string Path, string Text)[] extra)
    {
        string zip = Path.Combine(splitRoot, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (relative, text) in content.Where(f => UpdateManifest.ComponentOf(f.Key) == component).Select(f => (f.Key, f.Value)).Concat(extra))
            using (var writer = new StreamWriter(archive.CreateEntry("EveProxy-1.1.0-win-x64\\" + relative.Replace('/', '\\')).Open())) writer.Write(text);
        return zip;
    }
    bool ExtractRejected(string zip, string component, string destination)
    {
        try { UpdatePackage.ExtractComponent(zip, version, manifest[component], destination); return false; }
        catch (InvalidDataException) { return true; } catch (IOException) { return true; }
    }
    string staged = Path.Combine(splitRoot, "session", "staged");
    foreach (string component in UpdateManifest.Names) UpdatePackage.ExtractComponent(Package(component, files), version, manifest[component], staged);
    Check(File.ReadAllText(Path.Combine(staged, "runtime", "host", "fxr", "10.0.16", "hostfxr.dll")) == "fxr-16" && File.ReadAllText(Path.Combine(staged, "engine-lock.json")) == "lock-0.5.1" &&
          Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories).Count() == files.Count, "Component packages must extract exactly their manifest files into the shared staging directory.");
    Check(ExtractRejected(Package("app", files), "app", staged), "Extracting a component twice must not overwrite staged files.");
    Check(ExtractRejected(Package("engine", new Dictionary<string, string>(files) { ["engine/ds-free-api.exe"] = "tampered" }), "engine", Path.Combine(splitRoot, "tampered")) &&
          !Directory.EnumerateFiles(Path.Combine(splitRoot, "tampered"), "*", SearchOption.AllDirectories).Any(),
        "A component file whose SHA-256 differs from the manifest must be rejected, leaving no unverified file behind.");
    // An entry that expands beyond the size its header declares: a stored entry whose declared size is patched down.
    string oversized = Path.Combine(splitRoot, "oversized.zip");
    using (var archive = System.IO.Compression.ZipFile.Open(oversized, System.IO.Compression.ZipArchiveMode.Create))
        foreach (var (relative, text) in files.Where(f => UpdateManifest.ComponentOf(f.Key) == "engine"))
            using (var writer = new StreamWriter(archive.CreateEntry("EveProxy-1.1.0-win-x64/" + relative, System.IO.Compression.CompressionLevel.NoCompression).Open())) writer.Write(text);
    byte[] zipBytes = File.ReadAllBytes(oversized);
    for (int i = zipBytes.Length - 4; i >= 0; i--)
        if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4b && zipBytes[i + 2] == 0x01 && zipBytes[i + 3] == 0x02 && BitConverter.ToUInt32(zipBytes, i + 24) > 1)
        { BitConverter.GetBytes(BitConverter.ToUInt32(zipBytes, i + 24) - 1).CopyTo(zipBytes, i + 24); break; }
    File.WriteAllBytes(oversized, zipBytes);
    Check(ExtractRejected(oversized, "engine", Path.Combine(splitRoot, "oversized")) &&
          !(Directory.Exists(Path.Combine(splitRoot, "oversized")) && Directory.EnumerateFiles(Path.Combine(splitRoot, "oversized"), "*", SearchOption.AllDirectories).Any()),
        "An entry that expands beyond its declared size must be rejected without leaving files behind.");
    Check(ExtractRejected(Package("engine", files, ("engine/extra.dll", "x")), "engine", Path.Combine(splitRoot, "extra")) &&
          ExtractRejected(Package("engine", files.Where(f => f.Key != "engine-lock.json").ToDictionary(f => f.Key, f => f.Value)), "engine", Path.Combine(splitRoot, "missing")),
        "A component package with files the manifest does not list, or without listed files, must be rejected.");
    Check(ExtractRejected(Package("engine", files, ("../escape.txt", "x")), "engine", Path.Combine(splitRoot, "escape")) && !File.Exists(Path.Combine(splitRoot, "escape.txt")),
        "Unsafe component entries must be rejected without writing outside the staging directory.");

    // A staged runtime replaces the installed one in the same transaction: files of another .NET patch (here a higher
    // one, which the application host would prefer) are gone before the new version starts, and a rollback restores them.
    Install("EveProxy.exe", "app-1.0.9");
    Install("runtime/host/fxr/10.0.17/hostfxr.dll", "fxr-17");
    Install("runtime/shared/Microsoft.NETCore.App/10.0.17/coreclr.dll", "clr-17");
    Install("my-notes.txt", "keep");
    string higherFxr = Path.Combine(install, "runtime", "host", "fxr", "10.0.17", "hostfxr.dll");
    bool staleAtRestart = true;
    UpdatePackage.InstallAsync(staged, install, Path.Combine(splitRoot, "session", "backup-1"), () =>
    {
        staleAtRestart = File.Exists(higherFxr) || Directory.Exists(Path.Combine(install, "runtime", "shared", "Microsoft.NETCore.App", "10.0.17"));
        return Task.CompletedTask;
    }, TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
    Check(!staleAtRestart && !Directory.Exists(Path.Combine(install, "runtime", "host", "fxr", "10.0.17")) &&
          File.ReadAllText(Path.Combine(install, "runtime", "host", "fxr", "10.0.16", "hostfxr.dll")) == "fxr-16" && File.ReadAllText(Path.Combine(install, "EveProxy.exe")) == "app-1.1.0" &&
          File.ReadAllText(Path.Combine(install, "my-notes.txt")) == "keep" && File.Exists(Path.Combine(install, "engine-lock.json")),
        "Installing a staged runtime must remove other runtime patches before the new version starts, and nothing outside runtime\\.");
    Install("runtime/host/fxr/10.0.17/hostfxr.dll", "fxr-17");
    bool rolledBack = false;
    try
    {
        UpdatePackage.InstallAsync(staged, install, Path.Combine(splitRoot, "session", "backup-2"), () => throw new IOException("fixture: the new version did not start"),
            TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
    }
    catch (IOException) { rolledBack = true; }
    Check(rolledBack && File.ReadAllText(higherFxr) == "fxr-17", "A failed start must restore the removed runtime files from the backup.");
    string appOnly = Path.Combine(splitRoot, "session-app", "staged");
    Directory.CreateDirectory(appOnly); File.WriteAllText(Path.Combine(appOnly, "EveProxy.exe"), "app-1.1.1");
    UpdatePackage.InstallAsync(appOnly, install, Path.Combine(splitRoot, "session-app", "backup"), () => Task.CompletedTask).GetAwaiter().GetResult();
    Check(File.ReadAllText(higherFxr) == "fxr-17", "An update without a staged runtime must leave the installed runtime alone.");

    // The full package must carry the private runtime.
    string full = Path.Combine(splitRoot, "EveProxy-1.1.0-win-x64.zip");
    void FullPackage(bool withRuntime)
    {
        File.Delete(full);
        using (var archive = System.IO.Compression.ZipFile.Open(full, System.IO.Compression.ZipArchiveMode.Create))
            foreach (var (relative, text) in files.Where(f => withRuntime || !f.Key.StartsWith("runtime/")))
                using (var writer = new StreamWriter(archive.CreateEntry("EveProxy-1.1.0-win-x64/" + relative).Open())) writer.Write(text);
        using var stream = File.OpenRead(full);
        File.WriteAllText(full + ".sha256", Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() + "  EveProxy-1.1.0-win-x64.zip\n");
    }
    FullPackage(false);
    bool noRuntime = false;
    try { UpdatePackage.ExtractVerified(full, full + ".sha256", version, Path.Combine(splitRoot, "full-a")); } catch (InvalidDataException) { noRuntime = true; }
    FullPackage(true);
    UpdatePackage.ExtractVerified(full, full + ".sha256", version, Path.Combine(splitRoot, "full-b"));
    Check(noRuntime && File.Exists(Path.Combine(splitRoot, "full-b", "runtime", "host", "fxr", "10.0.16", "hostfxr.dll")), "A full package without the private runtime must be rejected.");

    // A legacy-named (bridge) release: its manifest and packages carry DeepSeekDesktop names and programs, and each
    // name set is refused under the other.
    var legacy = UpdateProduct.Legacy;
    var legacyFiles = files.Where(f => !f.Key.StartsWith("EveProxy", StringComparison.Ordinal)).ToDictionary(f => f.Key, f => f.Value);
    legacyFiles["DeepSeekDesktop.exe"] = "app-1.1.0"; legacyFiles["DeepSeekDesktop.Updater.exe"] = "updater-1.1.0";
    var legacyManifest = UpdateManifest.Parse(ManifestJson(legacyFiles), version, legacy);
    bool RejectedAs(string json, UpdateProduct product) { try { UpdateManifest.Parse(json, version, product); return false; } catch (InvalidDataException) { return true; } }
    Check(legacyManifest["app"].Files.ContainsKey("DeepSeekDesktop.exe") && RejectedAs(ManifestJson(legacyFiles), UpdateProduct.EveProxy) && RejectedAs(ManifestJson(files), legacy),
        "A manifest must hold the programs under the names of the release it belongs to.");
    string LegacyPackage(string component, string prefix)
    {
        string zip = Path.Combine(splitRoot, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (relative, text) in legacyFiles.Where(f => UpdateManifest.ComponentOf(f.Key) == component))
            using (var writer = new StreamWriter(archive.CreateEntry(prefix + "/" + relative).Open())) writer.Write(text);
        return zip;
    }
    string legacyStaged = Path.Combine(splitRoot, "legacy", "staged");
    UpdatePackage.ExtractComponent(LegacyPackage("app", "DeepSeekDesktop-1.1.0-win-x64"), version, legacyManifest["app"], legacyStaged, legacy);
    bool wrongPrefix = false;
    try { UpdatePackage.ExtractComponent(LegacyPackage("engine", "EveProxy-1.1.0-win-x64"), version, legacyManifest["engine"], legacyStaged, legacy); } catch (InvalidDataException) { wrongPrefix = true; }
    Check(File.ReadAllText(Path.Combine(legacyStaged, "DeepSeekDesktop.exe")) == "app-1.1.0" && wrongPrefix, "Legacy packages must extract under their own folder name and refuse another.");
    string legacyInstall = Path.Combine(splitRoot, "legacy-install"), emptyInstall = Path.Combine(splitRoot, "empty-install");
    Directory.CreateDirectory(legacyInstall); Directory.CreateDirectory(emptyInstall); File.WriteAllText(Path.Combine(legacyInstall, "DeepSeekDesktop.exe"), "app");
    UpdatePackage.ValidateInstall(legacyInstall, Path.Combine(splitRoot, "legacy-session"));
    bool emptyRejected = false;
    try { UpdatePackage.ValidateInstall(emptyInstall, Path.Combine(splitRoot, "legacy-session")); } catch (IOException) { emptyRejected = true; }
    Check(emptyRejected, "An installation must hold the program under a known name to be updated; the bridge's legacy one counts.");

    // Installing EveProxy over the bridge's installation: the legacy programs go in the same transaction, before the
    // restart, and come back on a rollback; unrelated files stay.
    File.WriteAllText(Path.Combine(legacyInstall, "DeepSeekDesktop.Updater.exe"), "old-updater"); File.WriteAllText(Path.Combine(legacyInstall, "my-notes.txt"), "keep");
    // The app's corresponding source: its project folders changed names too, and the package owns source/src whole.
    string legacySource = Path.Combine(legacyInstall, "source", "src", "DeepSeekDesktop.Core", "Settings.cs");
    Directory.CreateDirectory(Path.GetDirectoryName(legacySource)!); File.WriteAllText(legacySource, "old-source");
    Directory.CreateDirectory(Path.Combine(legacyInstall, "source", "vendor")); File.WriteAllText(Path.Combine(legacyInstall, "source", "vendor", "engine-lock.json"), "engine-source-kept");
    string renameStage = Path.Combine(splitRoot, "rename", "staged");
    Directory.CreateDirectory(Path.Combine(renameStage, "source", "src", "EveProxy.Core"));
    File.WriteAllText(Path.Combine(renameStage, "EveProxy.exe"), "eve-app"); File.WriteAllText(Path.Combine(renameStage, "EveProxy.Updater.exe"), "eve-updater");
    File.WriteAllText(Path.Combine(renameStage, "source", "src", "EveProxy.Core", "Settings.cs"), "new-source");
    bool legacyAtRestart = true;
    try
    {
        UpdatePackage.InstallAsync(renameStage, legacyInstall, Path.Combine(splitRoot, "rename", "backup-1"), () =>
        {
            legacyAtRestart = File.Exists(Path.Combine(legacyInstall, "DeepSeekDesktop.exe")) || File.Exists(Path.Combine(legacyInstall, "DeepSeekDesktop.Updater.exe"));
            throw new IOException("fixture: EveProxy did not start");
        }, TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
    }
    catch (IOException) { }
    Check(!legacyAtRestart && File.ReadAllText(Path.Combine(legacyInstall, "DeepSeekDesktop.exe")) == "app" && File.ReadAllText(Path.Combine(legacyInstall, "DeepSeekDesktop.Updater.exe")) == "old-updater" &&
          !File.Exists(Path.Combine(legacyInstall, "EveProxy.exe")) && File.ReadAllText(legacySource) == "old-source" && !Directory.Exists(Path.Combine(legacyInstall, "source", "src", "EveProxy.Core")),
        "A failed first EveProxy start must restore the legacy programs and source and remove the new ones.");
    Check(UpdatePackage.InstalledExecutable(legacyInstall) == Path.Combine(legacyInstall, "DeepSeekDesktop.exe"),
        "After that rollback, the updater must restart the restored legacy program, not the missing EveProxy.exe.");
    UpdatePackage.InstallAsync(renameStage, legacyInstall, Path.Combine(splitRoot, "rename", "backup-2"), () => Task.CompletedTask, TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
    Check(File.ReadAllText(Path.Combine(legacyInstall, "EveProxy.exe")) == "eve-app" && File.ReadAllText(Path.Combine(legacyInstall, "EveProxy.Updater.exe")) == "eve-updater" &&
          !File.Exists(Path.Combine(legacyInstall, "DeepSeekDesktop.exe")) && !File.Exists(Path.Combine(legacyInstall, "DeepSeekDesktop.Updater.exe")) &&
          File.ReadAllText(Path.Combine(legacyInstall, "my-notes.txt")) == "keep",
        "Installing EveProxy over the bridge must replace the legacy programs and keep unrelated files.");
    Check(!Directory.Exists(Path.Combine(legacyInstall, "source", "src", "DeepSeekDesktop.Core")) && File.ReadAllText(Path.Combine(legacyInstall, "source", "src", "EveProxy.Core", "Settings.cs")) == "new-source" &&
          File.ReadAllText(Path.Combine(legacyInstall, "source", "vendor", "engine-lock.json")) == "engine-source-kept" &&
          UpdatePackage.InstalledExecutable(legacyInstall) == Path.Combine(legacyInstall, "EveProxy.exe"),
        "The legacy source folders must go with the legacy programs, emptied folders included, and nothing outside source/src.");
}
finally { if (Directory.Exists(splitRoot)) Directory.Delete(splitRoot, true); }
var migrated = JsonSerializer.Deserialize<Settings>("""{"Port":22217,"ApiKey":"sk-local-previous-0123456789012345","Accounts":[{"Login":"old@example.test","Password":"old-password","DeviceId":"old-device"}]}""")!;
Check(migrated.Provider == Providers.DeepSeek && migrated.Accounts[0].Provider == Providers.DeepSeek, "Old settings without provider fields must remain DeepSeek settings.");
migrated.Accounts.Add(new Account { Provider = Providers.Qingyan, RefreshToken = "fixture-qingyan-refresh-0123456789" });
var previousKey = migrated.ApiKey;
migrated.Provider = Providers.Qingyan; migrated.Validate();
Check(migrated.ApiKey == previousKey && migrated.Accounts[0].Password == "old-password", "Switching platform must preserve the shared key and other platform credentials.");
Check(!EngineConfig.Render(migrated, "fixture-admin-secret").Contains("fixture-qingyan-refresh"), "Qingyan tokens must never enter the Rust engine configuration.");
Check(!LogRedactor.Redact("credential=" + migrated.Accounts[1].RefreshToken, migrated, "").Contains("fixture-qingyan-refresh"), "Qingyan refresh tokens must be redacted even without an auth field name.");
migrated.Accounts[1].RefreshToken = "token\r\ninjection";
Invalid(() => migrated.Validate(), "Qingyan credentials must not inject HTTP headers.");
var grok = new Settings { Provider = Providers.Grok, Accounts = [new Account { Provider = Providers.Grok, AccessToken = "fixture-access-0123456789", RefreshToken = "fixture-refresh-0123456789", TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() }] };
grok.Validate();
Check(grok.ProviderName == "Grok OAuth" && grok.Model == "grok-build", "The Grok platform must expose its own display name and default model.");
Check(!EngineConfig.Render(grok, "fixture-admin").Contains("fixture-refresh") && !EngineConfig.Render(grok, "fixture-admin").Contains("fixture-access"), "Grok credentials must never enter the Rust engine config.");
Check(!LogRedactor.Redact("credential=" + grok.Accounts[0].AccessToken, grok, "").Contains("fixture-access"), "Grok OAuth access tokens must be redacted even without an auth label.");
var serialized = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(grok))!;
Check(serialized.Accounts[0].Id == grok.Accounts[0].Id && serialized.Accounts[0].TokenExpiresAt == grok.Accounts[0].TokenExpiresAt, "Account IDs and OAuth expiry must remain stable through settings serialization.");
grok.Accounts.Add(new Account { Provider = Providers.Grok, RefreshToken = "fixture-other-refresh-0123456789" });
Invalid(() => grok.Validate(), "The initial Grok adapter must not mix concurrent active accounts and replay contexts.");
grok.Accounts[1].Enabled = false; grok.Validate();
grok.Accounts[0].AccessToken = "injected\r\nheader"; Invalid(() => grok.Validate(), "Access tokens must not inject headers.");
foreach (string provider in new[] { Providers.CodeBuddy, Providers.WorkBuddy })
{
    var buddy = new Settings { Provider = provider, Accounts = [new Account { Provider = provider, Name = "Buddy fixture", AccessToken = "fixture-buddy-access-0123456789", RefreshToken = "fixture-buddy-refresh-0123456789", TokenExpiresAt = 1234567890, BuddyUserId = "fixture-buddy-user", BuddyDomain = provider == Providers.CodeBuddy ? "www.codebuddy.cn" : "www.workbuddy.ai", BuddyAccountType = "personal", BuddyRefreshExpiresAt = 2234567890 }] };
    buddy.Validate();
    Check(buddy.Model == "deepseek-v4.1-flash" && buddy.ProviderName.Contains(provider == Providers.CodeBuddy ? "国内" : "国际"), "Buddy regions must have distinct identities and their own default models.");
    var restored = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(buddy))!;
    Check(restored.Accounts[0].BuddyUserId == "fixture-buddy-user" && restored.Accounts[0].BuddyRefreshExpiresAt == 2234567890 && restored.Accounts[0].Id == buddy.Accounts[0].Id, "Buddy account metadata and expiry must survive settings serialization.");
    Check(!EngineConfig.Render(buddy, "fixture-admin").Contains("fixture-buddy"), "Buddy credentials must not enter the Rust engine configuration.");
    Check(!LogRedactor.Redact("credential=fixture-buddy-access-0123456789 user=fixture-buddy-user", buddy, "").Contains("fixture-buddy"), "Buddy access tokens and user IDs must be hidden in logs.");
    buddy.Accounts.Add(new Account { Provider = provider, RefreshToken = "fixture-second-refresh-0123456789" });
    Invalid(() => buddy.Validate(), "The Buddy adapter must not mix simultaneously enabled accounts.");
    buddy.Accounts[1].Enabled = false; buddy.Validate();
    buddy.Accounts[0].BuddyDomain = provider == Providers.CodeBuddy ? "www.workbuddy.ai" : "www.codebuddy.cn";
    Invalid(() => buddy.Validate(), "Buddy authorization metadata must not cross regions.");
    buddy.Accounts[0].BuddyDomain = ""; buddy.Accounts[0].BuddyUserId = "injected\r\nheader";
    Invalid(() => buddy.Validate(), "Buddy metadata must not inject HTTP headers.");
}
var regional = new Settings { Provider = Providers.CodeBuddy, CodeBuddyModel = "deepseek-v4.1-flash", WorkBuddyModel = "deepseek-v4.1-flash-sg" };
foreach (var domainCase in new[]
{
    (Provider: Providers.CodeBuddy, Host: "copilot.tencent.com", Login: true, Credential: true),
    (Provider: Providers.CodeBuddy, Host: "www.codebuddy.cn", Login: true, Credential: true),
    (Provider: Providers.CodeBuddy, Host: "codebuddy.cn", Login: true, Credential: true),
    (Provider: Providers.CodeBuddy, Host: "www.workbuddy.cn", Login: true, Credential: true),
    (Provider: Providers.CodeBuddy, Host: "WORKBUDDY.CN", Login: true, Credential: true),
    (Provider: Providers.WorkBuddy, Host: "www.workbuddy.ai", Login: true, Credential: true),
    (Provider: Providers.WorkBuddy, Host: "WORKBUDDY.AI", Login: true, Credential: true),
    (Provider: Providers.WorkBuddy, Host: "www.codebuddy.ai", Login: true, Credential: true),
    (Provider: Providers.WorkBuddy, Host: "codebuddy.ai", Login: true, Credential: true),
    (Provider: Providers.WorkBuddy, Host: "auth.workbuddy.ai", Login: true, Credential: true),
    (Provider: Providers.WorkBuddy, Host: "API.WORKBUDDY.AI", Login: false, Credential: true),
    (Provider: Providers.CodeBuddy, Host: "www.workbuddy.ai", Login: false, Credential: false),
    (Provider: Providers.WorkBuddy, Host: "www.codebuddy.cn", Login: false, Credential: false),
    (Provider: Providers.WorkBuddy, Host: "www.workbuddy.ai.example.test", Login: false, Credential: false),
    (Provider: Providers.CodeBuddy, Host: "evilcodebuddy.cn", Login: false, Credential: false),
    (Provider: Providers.WorkBuddy, Host: "https://www.workbuddy.ai", Login: false, Credential: false),
    (Provider: Providers.Grok, Host: "www.workbuddy.ai", Login: false, Credential: false)
})
{
    Check(Providers.IsBuddyLoginHost(domainCase.Provider, domainCase.Host) == domainCase.Login, "Buddy browser authorization hosts must use exact, regional, case-insensitive allowlists.");
    Check(Providers.IsBuddyCredentialDomain(domainCase.Provider, domainCase.Host) == domainCase.Credential, "Buddy credential realms must remain distinct from browser destinations.");
    if (!Providers.IsBuddy(domainCase.Provider)) continue;
    var domainSettings = new Settings { Provider = domainCase.Provider, Accounts = [new Account { Provider = domainCase.Provider, RefreshToken = "fixture-domain-refresh-0123456789", BuddyDomain = domainCase.Host }] };
    if (domainCase.Credential) domainSettings.Validate();
    else Invalid(() => domainSettings.Validate(), "Settings validation must use the same regional credential-realm rules as authentication.");
}
regional.Validate(false); regional.Provider = Providers.WorkBuddy;
Check(regional.Model == "deepseek-v4.1-flash-sg" && regional.CodeBuddyModel == "deepseek-v4.1-flash", "Changing Buddy regions must preserve separate default models.");
regional.WorkBuddyModel = "model\r\ninvalid"; Invalid(() => regional.Validate(false), "Buddy model IDs must reject header and request injection.");
var deepAi = new Settings { Provider = Providers.DeepAi, DeepAiModel = "glm-5.3-flash", Accounts = [new Account { Provider = Providers.DeepAi, Name = "DeepAI fixture", AccessToken = "fixture-deepai-key-0123456789", Login = "fixture-deepai-user" }] };
deepAi.Validate();
Check(deepAi.ProviderName == "DeepAI Code" && deepAi.Model == "glm-5.3-flash", "DeepAI Code must expose its display name and default model.");
var deepAiRestored = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(deepAi))!;
Check(deepAiRestored.DeepAiModel == "glm-5.3-flash" && deepAiRestored.Accounts[0].AccessToken == deepAi.Accounts[0].AccessToken && deepAiRestored.Accounts[0].Id == deepAi.Accounts[0].Id, "DeepAI Code settings and Api-Key must survive serialization.");
Check(!EngineConfig.Render(deepAi, "fixture-admin").Contains("fixture-deepai"), "DeepAI Code credentials must not enter the Rust engine configuration.");
Check(!LogRedactor.Redact("credential=fixture-deepai-key-0123456789", deepAi, "").Contains("fixture-deepai"), "DeepAI Code Api-Keys must be redacted from logs.");
Check(LogRedactor.Redact("Api-Key: unknown-upstream-key", deepAi, "").Contains("隐藏整行"), "Unknown Api-Key headers must also be hidden.");
Check(LogRedactor.Redact("""{"api_key":"secret-not-in-settings"}""", deepAi, "").Contains("隐藏整行"), "JSON-formatted api_key fields must also be hidden.");
deepAi.Accounts.Add(new Account { Provider = Providers.DeepAi, Name = "Second", AccessToken = "fixture-second-deepai-key-012345" });
Invalid(() => deepAi.Validate(), "DeepAI Code must not mix simultaneously enabled accounts.");
deepAi.Accounts[1].Enabled = false; deepAi.Validate();
deepAi.Accounts[0].AccessToken = "short"; Invalid(() => deepAi.Validate(), "DeepAI Code Api-Key must meet minimum length.");
deepAi.Accounts[0].AccessToken = "injected\r\nheader-0123456789"; Invalid(() => deepAi.Validate(), "DeepAI Code Api-Key must not inject headers.");
deepAi.Accounts[0].AccessToken = "fixture-deepai-key-0123456789"; deepAi.DeepAiModel = "bad\nmodel";
Invalid(() => deepAi.Validate(), "DeepAI Code model IDs must reject control characters.");

// Channel order: settings from older versions, invalid saved orders and valid saved orders.
string[] defaultOrder = [Providers.DeepSeek, Providers.Qingyan, Providers.Grok, Providers.CodeBuddy, Providers.WorkBuddy, Providers.DeepAi];
Check(Providers.DefaultOrder.SequenceEqual(defaultOrder), "The default channel order must stay DeepSeek, 清言, Grok, CodeBuddy, WorkBuddy, DeepAI.");
Check(new Settings().ProviderOrder.SequenceEqual(defaultOrder), "New settings must start with the default channel order.");
const string olderSettings = """{"Provider":"qingyan","Port":23456,"ApiKey":"sk-local-previous-0123456789012345","DarkTheme":true,"QingyanThinking":true,"Accounts":[{"Provider":"qingyan","RefreshToken":"fixture-order-refresh-0123456789"}]}""";
var older = JsonSerializer.Deserialize(olderSettings, SettingsJsonContext.Default.Settings)!;
Check(older.ProviderOrder.SequenceEqual(defaultOrder), "Settings saved before channel ordering existed must load with the default order.");
Check(older.Provider == Providers.Qingyan && older.Port == 23456 && older.DarkTheme && older.QingyanThinking && older.Accounts.Single().RefreshToken == "fixture-order-refresh-0123456789", "Loading settings without a channel order must keep every other setting.");
foreach (var (json, why) in new[]
{
    ("null", "a null order"),
    ("[]", "an empty order"),
    ("""["grok","deepseek","qingyan","codebuddy","workbuddy"]""", "a missing channel"),
    ("""["grok","deepseek","qingyan","codebuddy","workbuddy","deepai","deepai"]""", "an extra entry"),
    ("""["grok","deepseek","qingyan","codebuddy","grok","deepai"]""", "a duplicated channel"),
    ("""["grok","deepseek","qingyan","codebuddy","workbuddy","openai"]""", "an unknown channel"),
    ("""["Grok","deepseek","qingyan","codebuddy","workbuddy","deepai"]""", "a channel in the wrong case"),
    ("""["grok","deepseek",null,"codebuddy","workbuddy","deepai"]""", "a null entry")
})
{
    var loaded = JsonSerializer.Deserialize(olderSettings.Replace("\"DarkTheme\"", "\"ProviderOrder\":" + json + ",\"DarkTheme\""), SettingsJsonContext.Default.Settings)!;
    Check(loaded.ProviderOrder.SequenceEqual(defaultOrder), $"A saved channel order with {why} must fall back to the default order without an error.");
    Check(loaded.Provider == Providers.Qingyan && loaded.Port == 23456 && loaded.DarkTheme && loaded.Accounts.Count == 1, $"A saved channel order with {why} must not clear other settings.");
    loaded.Validate();
}
string[] customOrder = [Providers.DeepAi, Providers.Grok, Providers.DeepSeek, Providers.WorkBuddy, Providers.Qingyan, Providers.CodeBuddy];
var reordered = JsonSerializer.Deserialize(olderSettings.Replace("\"DarkTheme\"", "\"ProviderOrder\":" + JsonSerializer.Serialize(customOrder) + ",\"DarkTheme\""), SettingsJsonContext.Default.Settings)!;
Check(reordered.ProviderOrder.SequenceEqual(customOrder), "A valid saved channel order must load as saved.");
var roundTrip = JsonSerializer.Deserialize(JsonSerializer.Serialize(reordered, SettingsJsonContext.Default.Settings), SettingsJsonContext.Default.Settings)!;
Check(roundTrip.ProviderOrder.SequenceEqual(customOrder) && reordered.Clone().ProviderOrder.SequenceEqual(customOrder), "A valid channel order must survive saving and cloning.");
Check(!ReferenceEquals(reordered.Clone().ProviderOrder, reordered.ProviderOrder), "A cloned settings object must not share the channel order list.");
reordered.ProviderOrder = [Providers.DeepAi];
Check(reordered.ProviderOrder.SequenceEqual(defaultOrder), "Assigning an incomplete order must fall back to the default order.");

// Service visual state follows the same precedence as the status text.
Check(ServiceVisuals.Of(stopping: false, starting: false, running: false, ready: false, failed: false) == ServiceVisual.Stopped, "An idle service must show as stopped.");
Check(ServiceVisuals.Of(stopping: false, starting: true, running: false, ready: false, failed: false) == ServiceVisual.Starting, "A start in progress must show as starting.");
Check(ServiceVisuals.Of(stopping: false, starting: false, running: true, ready: false, failed: false) == ServiceVisual.Starting, "A listening engine that is not ready must still show as starting.");
Check(ServiceVisuals.Of(stopping: false, starting: false, running: true, ready: true, failed: false) == ServiceVisual.Running, "A ready engine must show as running.");
Check(ServiceVisuals.Of(stopping: true, starting: true, running: true, ready: true, failed: false) == ServiceVisual.Stopping, "A stop in progress must win over every other state.");
Check(ServiceVisuals.Of(stopping: false, starting: false, running: false, ready: false, failed: true) == ServiceVisual.Error, "A failed start must show as an error.");
Check(ServiceVisuals.Of(stopping: false, starting: true, running: false, ready: false, failed: true) == ServiceVisual.Starting, "Retrying after a failure must show as starting.");
Check(ServiceVisuals.Tone(ServiceVisual.Running, accountsHealthy: true) == "EpOk" && ServiceVisuals.Tone(ServiceVisual.Running, accountsHealthy: false) == "EpBusy",
    "Only a running service with healthy accounts may show green.");
Check(ServiceVisuals.Tone(ServiceVisuals.Of(stopping: true, starting: false, running: true, ready: true, failed: false), accountsHealthy: true) == "EpBusy",
    "Stopping a healthy service must turn the pill amber, not keep it green.");
Check(ServiceVisuals.Tone(ServiceVisuals.Of(stopping: false, starting: false, running: true, ready: false, failed: true), accountsHealthy: false) == "EpBusy",
    "An engine that is still initializing must show amber, even after an earlier failure.");
Check(ServiceVisuals.Tone(ServiceVisual.Error, accountsHealthy: false) == "EpErr" && ServiceVisuals.Tone(ServiceVisual.Stopped, accountsHealthy: true) == "EpIdle",
    "A failed start must show rose and a stopped service grey.");

// Request pulses: the change in the engine's running totals between two polls.
var pulses = new RequestPulseTracker();
Check(pulses.Observe(0, 0) == (0, 0), "No requests must mean no pulse.");
Check(pulses.Observe(3, 0) == (3, 0) && pulses.Observe(3, 0) == (0, 0), "Each poll must report only the requests since the previous poll.");
Check(pulses.Observe(9, 1) == (6, 1), "Failures must be reported with the requests that include them.");
Check(pulses.Observe(10, 1) == (1, 0) && pulses.Observe(10, 2) == (1, 1), "A failure that ends a poll after its request must still get its own pulse.");
Check(pulses.Observe(2, 0) == (0, 0) && pulses.Observe(4, 1) == (2, 1), "Counters that restart must rebase without a pulse.");
pulses.Reset();
Check(pulses.Observe(1, 0) == (1, 0), "A new service session must count from zero.");

// Moving a channel (drag and Alt+↑/↓): the others keep their order, positions clamp, unknown channels change nothing.
string[] baseOrder = [.. Providers.DefaultOrder];
Check(Providers.Move(baseOrder, Providers.Qingyan, 4).SequenceEqual(new[] { Providers.DeepSeek, Providers.Grok, Providers.CodeBuddy, Providers.WorkBuddy, Providers.Qingyan, Providers.DeepAi }), "Moving down must shift the passed channels up.");
Check(Providers.Move(baseOrder, Providers.DeepAi, 0).SequenceEqual(new[] { Providers.DeepAi, Providers.DeepSeek, Providers.Qingyan, Providers.Grok, Providers.CodeBuddy, Providers.WorkBuddy }), "Moving to the top must shift the others down.");
Check(Providers.Move(baseOrder, Providers.Grok, 99).Last() == Providers.Grok && Providers.Move(baseOrder, Providers.Grok, -3).First() == Providers.Grok, "Positions outside the list must clamp to its ends.");
Check(Providers.Move(baseOrder, "openai", 0).SequenceEqual(baseOrder), "An unknown channel must leave the order as it is.");
Check(Providers.Move(["grok"], Providers.Grok, 0).SequenceEqual(new[] { Providers.Grok, Providers.DeepSeek, Providers.Qingyan, Providers.CodeBuddy, Providers.WorkBuddy, Providers.DeepAi }), "An invalid saved order must fall back to the default order before the move.");

// Core card looks (§5.2): one lit, breathing, spinning state; the others still.
var looks = Enum.GetValues<ServiceVisual>().ToDictionary(v => v, CoreLook.Of);
Check(looks[ServiceVisual.Stopped] is { Off: 1, Fault: 0, Halo: 0, Ring: 0.4, Label: "CORE · OFFLINE", Breathe: false, Spin: false, Shake: false }, "Stopped must show the grey, still orb.");
Check(looks[ServiceVisual.Starting] is { Off: 0, Dim: > 0, Halo: 0.5, BreatheFast: true, SpinFast: true, Breathe: false, Spin: false, Label: "CORE · BOOTING" }, "Starting must breathe and spin fast at half glow.");
Check(looks[ServiceVisual.Running] is { Off: 0, Dim: 0, Halo: 1, Ring: 1, Breathe: true, Spin: true, BreatheFast: false, SpinFast: false, Label: "CORE · ONLINE", LabelBrush: "EpAccentText" }, "Running must be fully lit, breathing slowly with the ring turning.");
Check(looks[ServiceVisual.Stopping] is { Off: 1, Halo: 0, Breathe: false, Spin: false, Label: "CORE · SHUTDOWN" }, "Stopping must dim and stop moving.");
Check(looks[ServiceVisual.Error] is { Fault: 1, HaloFault: > 0, RingBrush: "EpErrDot", LabelBrush: "EpErrText", Shake: true, Breathe: false, Spin: false, Label: "CORE · FAULT" }, "A failed start must turn rose and shake once.");
Check(looks.Values.All(l => (l.Breathe ? 1 : 0) + (l.BreatheFast ? 1 : 0) <= 1 && (l.Spin ? 1 : 0) + (l.SpinFast ? 1 : 0) <= 1), "At most one breath and one spin may run at a time.");
Check(looks[ServiceVisual.Running].Hint.Contains("长按") && looks[ServiceVisual.Running].OrbName.Contains("长按") && looks[ServiceVisual.Stopped].OrbName.Contains("启动"), "The orb must tell how it starts and stops the service.");
// The armillary bezel (v3 §6): dim and unlit when stopped, lit by the start sweep, rose after a failed start.
var armillary = Enum.GetValues<ServiceVisual>().ToDictionary(v => v, ArmillaryLook.Of);
Check(armillary[ServiceVisual.Stopped] is { Ticks: 0.35, Sweep: 0, TickBrush: "EpTick", MajorBrush: "EpTickMajor" } && armillary[ServiceVisual.Stopping] is { Ticks: 0.35, Sweep: 0 },
    "Stopped and stopping must dim the bezel ticks and hide the sweep.");
Check(armillary[ServiceVisual.Starting] is { Sweep: 0.5 } && armillary[ServiceVisual.Running] is { Ticks: 0.6, Sweep: 0.5, TickBrush: "EpTick" }, "Starting must light the bezel and running keep it lit.");
Check(armillary[ServiceVisual.Error] is { Ticks: 0.5, Sweep: 0, TickBrush: "EpErrDot", MajorBrush: "EpErrDot" }, "A failed start must turn the bezel ticks rose at half strength.");
// Orbits and satellites: still and faint when stopped, turning while the service starts or runs; a failed start keeps
// them still with rose orbits and a rose halo on the active channel's satellite.
Check(armillary[ServiceVisual.Stopped] is { Orbits: 0.35, Turn: false, Satellites: 0.45, Halo: false, Fault: false } && armillary[ServiceVisual.Stopping] is { Orbits: 0.35, Turn: false, Satellites: 0.45, Halo: false },
    "Stopped and stopping must rest the orbits and dim the satellites without a halo.");
Check(armillary[ServiceVisual.Starting] is { Orbits: 1, Turn: true, Satellites: 1, Halo: true } && armillary[ServiceVisual.Running] is { Orbits: 1, Turn: true, Satellites: 1, Halo: true, Fault: false },
    "Starting and running must turn the orbits and ring the active channel's satellite.");
Check(armillary[ServiceVisual.Error] is { Orbits: 0.5, Turn: false, Halo: true, Fault: true }, "A failed start must hold the orbits still in rose and ring the active satellite in rose.");
Check(armillary.All(pair => pair.Value.Turn == CoreLook.Of(pair.Key) is { Spin: true } or { SpinFast: true }), "The outer and inner orbits must turn exactly when the core ring does.");

// Counter bars: full request bar once anything was asked, shares for the others with a 2% floor.
Check(CountBars.Of(0, 0, 0) == (0, 0, 0), "Without requests all bars must be empty.");
Check(CountBars.Of(200, 190, 10) == (1, 0.95, 0.05), "Bars must show each count's share of all requests.");
Check(CountBars.Of(1000, 1000, 0) == (1, 1, 0.02) && CountBars.Of(1000, 1, 0).Success == 0.02, "Small shares must still show a sliver.");
Check(CountBars.Of(5, 9, -1) == (1, 1, 0.02), "Out-of-range counts must stay within the bar.");
// Update lookup through github.com's redirects (UpdateLookup), against a stubbed GitHub: no network, no CLI.
{
    var origin = UpdateLookup.Origin(null);
    Check(origin == UpdateLookup.GitHub && UpdateLookup.Origin("http://127.0.0.1:47123/x") == new Uri("http://127.0.0.1:47123/"), "Lookups must use github.com unless pointed at a local test server.");
    foreach (string remote in new[] { "https://evil.example/", "file:///C:/x", "http://user:pw@127.0.0.1:1/" })
    {
        bool refused = false; try { UpdateLookup.Origin(remote); } catch (InvalidOperationException) { refused = true; }
        Check(refused, $"The lookup origin must refuse {remote}.");
    }
    string releases = "https://github.com/" + UpdateFeed.Repository + "/releases/";
    Check(UpdateLookup.ParseLatestLocation(new Uri(releases), new Uri(releases + "tag/v1.4.0")) == new Version(1, 4, 0) &&
          UpdateLookup.ParseLatestLocation(new Uri(releases), new Uri("/" + UpdateFeed.Repository + "/releases/tag/v2.0.1", UriKind.Relative)) == new Version(2, 0, 1), "The latest redirect must yield the tag's version.");
    foreach (string bad in new[] { "https://github.com/other/repo/releases/tag/v9.0.0", "https://evil.example/" + UpdateFeed.Repository + "/releases/tag/v9.0.0", releases + "tag/v1.4", releases + "tag/v1.4.0.1", releases + "tag/latest",
        "http://github.com/" + UpdateFeed.Repository + "/releases/tag/v9.0.0", "https://github.com:8443/" + UpdateFeed.Repository + "/releases/tag/v9.0.0", "https://x@github.com/" + UpdateFeed.Repository + "/releases/tag/v9.0.0" })
    {
        bool refused = false; try { UpdateLookup.ParseLatestLocation(new Uri(releases), new Uri(bad)); } catch (InvalidDataException) { refused = true; }
        Check(refused, $"A latest redirect to {bad} must be refused.");
    }

    // The stub publishes v1.4.0: `assets` maps asset names to sizes; downloads redirect to a second host, as GitHub's do.
    async Task<(DesktopRelease? Release, Exception? Error, StubGitHub Stub)> Lookup(Dictionary<string, long> assets, Func<int, Exception?>? latestFailure = null, string? latestTag = "v1.4.0", TimeSpan? latestDelay = null, Action<StubGitHub>? configure = null)
    {
        var stub = new StubGitHub(releases, assets, latestFailure, latestTag, latestDelay);
        configure?.Invoke(stub);
        using var http = new HttpClient(stub);
        try { return (await UpdateLookup.LatestAsync(http, UpdateLookup.GitHub, CancellationToken.None, [TimeSpan.Zero, TimeSpan.Zero], TimeSpan.FromMilliseconds(300)), null, stub); }
        catch (Exception ex) { return (null, ex, stub); }
    }
    Dictionary<string, long> Split(UpdateProduct product, bool manifest = true)
    {
        var v = new Version(1, 4, 0);
        var assets = new Dictionary<string, long> { [product.Package(v) + ".zip"] = 110_000_000, [product.Package(v) + ".zip.sha256"] = 100, [product.Package(v) + "-app.zip"] = 11_000_000, [product.Package(v) + "-runtime.zip"] = 86_000_000, [product.Package(v) + "-engine.zip"] = 12_000_000 };
        if (manifest) assets[UpdateManifest.FileName(v, product)] = 150_000;
        return assets;
    }
    var (found, error, stub1) = await Lookup(Split(UpdateProduct.EveProxy));
    Check(error == null && found is { Split: true, PackageSize: 110_000_000 } && found.Version == new Version(1, 4, 0) && found.Names == UpdateProduct.EveProxy &&
          found.ComponentSizes![UpdateManifest.Runtime] == 86_000_000 && found.PageUrl == UpdateFeed.ReleasesUrl + "/tag/v1.4.0", "A complete EveProxy release must be found with its split sizes.");
    Check(stub1.Gets == 1 && stub1.Methods.All(m => m == "GET" || m == "HEAD") && !stub1.Paths.Any(p => p.Contains("/api", StringComparison.Ordinal)), "The lookup must read one redirect and only HEAD the assets, never the API.");
    (found, error, _) = await Lookup(Split(UpdateProduct.EveProxy, manifest: false));
    Check(found is { Split: false, PackageSize: 110_000_000 }, "Without the manifest the full package must be used.");
    (found, error, _) = await Lookup(Split(UpdateProduct.Legacy));
    Check(found?.Names == UpdateProduct.Legacy, "A release with legacy names only must be offered under those names.");
    var empty = Split(UpdateProduct.EveProxy); empty["EveProxy-1.4.0-win-x64.zip"] = 0;
    (found, error, _) = await Lookup(empty);
    Check(error is InvalidDataException && found == null, "An empty package (interrupted upload) must count as missing.");

    // Transient failures are retried; the first of each kind below fails, the second succeeds.
    foreach (var failure in new Func<Exception>[] {
        () => new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS handshake timeout"),
        () => new HttpRequestException(HttpRequestError.ResponseEnded, "unexpected EOF"),
        () => new HttpRequestException(HttpRequestError.ProxyTunnelError, "proxy refused tunnel"),
        () => new IOException("connection reset"),
        () => new HttpRequestException("rate limited", null, System.Net.HttpStatusCode.TooManyRequests),
        () => new HttpRequestException("busy", null, System.Net.HttpStatusCode.BadGateway) })
    {
        (found, error, var stub) = await Lookup(Split(UpdateProduct.EveProxy), attempt => attempt == 0 ? failure() : null);
        Check(error == null && found?.Version == new Version(1, 4, 0) && stub.Gets == 2, $"A transient {failure().GetType().Name} must be retried.");
    }
    Check(UpdateLookup.Describe(new HttpRequestException(HttpRequestError.ProxyTunnelError, "proxy")) == "代理拒绝或无法建立到 GitHub 的连接", "ProxyTunnelError must produce a clear Chinese proxy description.");
    // HTTP 429 on an asset HEAD hop must also be retried.
    (found, error, var rateRetry) = await Lookup(Split(UpdateProduct.EveProxy), configure: g => g.RateLimitOnceAtStorage = "EveProxy-1.4.0-win-x64-app.zip");
    Check(error == null && found?.Split == true && rateRetry.StorageHits["EveProxy-1.4.0-win-x64-app.zip"] == 2, "HTTP 429 from the asset download host must be retried on that hop.");
    (found, error, var always) = await Lookup(Split(UpdateProduct.EveProxy), _ => new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS"));
    Check(error is HttpRequestException && always.Gets == 3 && UpdateLookup.Describe(error).Contains("TLS"), "Retries must stop after three attempts and name the TLS failure.");
    (found, error, var slow) = await Lookup(Split(UpdateProduct.EveProxy), latestDelay: TimeSpan.FromSeconds(5));
    Check(error is TimeoutException && slow.Gets == 3 && error.Message.Contains("超时"), "A stalled request must time out per attempt and be retried.");
    (found, error, var gone) = await Lookup(Split(UpdateProduct.EveProxy), latestTag: null);
    Check(error is InvalidDataException && gone.Gets == 1, "A repository without releases must fail at once, without retries.");
    (found, error, var denied) = await Lookup(Split(UpdateProduct.EveProxy), _ => new HttpRequestException("forbidden", null, System.Net.HttpStatusCode.Forbidden));
    Check(denied.Gets == 1, "A 4xx answer must not be retried.");

    Check(UpdateLookup.GhReason("Get \"https://api.github.com/repos/x/releases?per_page=100\": net/http: TLS handshake timeout\n") == "net/http: TLS handshake timeout" &&
          UpdateLookup.GhReason("Get \"https://api.github.com/x\": unexpected EOF") == "unexpected EOF" && UpdateLookup.GhReason("") == "" &&
          UpdateLookup.GhReason("see https://example.test/token") == "", "gh errors must keep the cause and drop URLs.");
    Check(UpdateLookup.GhReason("error connecting to api.github.com\ncheck your internet connection or https://www.githubstatus.com\n") == "error connecting to api.github.com",
          "In gh's two-line network error the cause is the first line, not the status-page hint.");
    Check(UpdateLookup.GhReason("To get started with GitHub CLI, please run:  gh auth login\nAlternatively, populate the GH_TOKEN environment variable with a GitHub API authentication token.\n") == UpdateLookup.GhSignedOut &&
          UpdateLookup.GhReason("HTTP 502\nAlternatively, try again later") == "HTTP 502", "A signed-out gh must be named, and Alternatively hints dropped.");

    // Review fixes: each redirect hop is checked, a 404 after the redirect is a missing asset, and every request has
    // its own limit and retries.
    foreach (string target in new[] { "http://release-assets.example.test/", "https://127.0.0.1/", "https://localhost/", "https://u:p@release-assets.example.test/" })
    {
        (found, error, _) = await Lookup(Split(UpdateProduct.EveProxy), configure: g => g.DownloadBase = target);
        Check(error is InvalidDataException, $"A download redirect to {target} must be refused.");
    }
    (found, error, _) = await Lookup(Split(UpdateProduct.EveProxy), configure: g => g.MissingAtStorage.Add("EveProxy-1.4.0-win-x64-runtime.zip"));
    Check(error == null && found is { Split: false, PackageSize: 110_000_000 }, "A component that 404s after the redirect must count as missing, leaving the full package.");
    (found, error, _) = await Lookup(Split(UpdateProduct.EveProxy), configure: g => g.HopDelay = TimeSpan.FromMilliseconds(200));
    Check(error == null && found?.Split == true, "Two hops that each stay within the limit must succeed even when together they exceed it.");
    (found, error, var hopRetry) = await Lookup(Split(UpdateProduct.EveProxy), configure: g => g.FailOnceAtStorage = "EveProxy-1.4.0-win-x64-app.zip");
    Check(error == null && found?.Split == true && hopRetry.FirstHopHits["EveProxy-1.4.0-win-x64-app.zip"] == 1 && hopRetry.StorageHits["EveProxy-1.4.0-win-x64-app.zip"] == 2,
          "A failure at the download host must retry that hop only, without asking github.com again.");
}

// Free-model labelling: a model is free only on positive evidence, never because a catalog is silent.
Check(ModelCosts.ForChannel(Providers.DeepSeek) == ModelCost.Free && ModelCosts.ForChannel(Providers.Qingyan) == ModelCost.Free, "The free web channels must count their models as free.");
Check(new[] { Providers.Grok, Providers.CodeBuddy, Providers.WorkBuddy, Providers.DeepAi, "unknown" }.All(p => ModelCosts.ForChannel(p) == ModelCost.Unknown), "Channels that price per model or by subscription must not default to free.");
Check(ModelCost.Free.ToFlag() == true && ModelCost.Paid.ToFlag() == false && ModelCost.Unknown.ToFlag() == null, "The free flag must keep all three states.");
Check(ModelCosts.FromTheos("0", false) == ModelCost.Free && ModelCosts.FromTheos(" 0.0 ", true) == ModelCost.Free, "A zero Theos price must be free, even with a premier flag.");
Check(ModelCosts.FromTheos("3", false) == ModelCost.Paid && ModelCosts.FromTheos("~2", false) == ModelCost.Paid, "Any other Theos price must be paid.");
Check(ModelCosts.FromTheos(null, true) == ModelCost.Paid && ModelCosts.FromTheos("", true) == ModelCost.Paid, "Premier without a price must be paid.");
Check(ModelCosts.FromTheos(null, false) == ModelCost.Unknown && ModelCosts.FromTheos("  ", false) == ModelCost.Unknown, "No price and no premier must stay unknown, not free.");
Check(new[] { "Pro Only", "PRO", "Pro 专享", "会员专享", "仅限订阅用户", "付费模型" }.All(t => ModelCosts.FromBuddyTier(t) == ModelCost.Paid), "A Buddy badge that reads as a plan restriction must mark the model as paid.");
Check(new[] { "Higher tier", "New", "限时免费", "Pro 限时免费", "Product", "Promo" }.All(t => ModelCosts.FromBuddyTier(t) == ModelCost.Unknown),
    "An unrecognised badge, a free-trial badge or a word merely containing \"pro\" must keep the model unknown rather than paid.");
Check(ModelCosts.FromBuddyTier("订阅优先") == ModelCost.Unknown && ModelCosts.FromBuddyTier("Subscriber Priority") == ModelCost.Unknown, "A queue-priority badge must not mark the model as paid.");
Check(ModelCosts.FromBuddyTier(null) == ModelCost.Unknown && ModelCosts.FromBuddyTier(" ") == ModelCost.Unknown, "An unbadged Buddy model must stay unknown, since it may still spend credits.");
using (var listed = JsonDocument.Parse("""{"data":[{"id":"a","free":true},{"id":"b","free":false},{"id":"c","free":null},{"id":"d"},{"id":"e","free":"yes"},{"id":"a","free":false},{"id":""},{"name":"no id"}]}"""))
{
    var entries = ModelCosts.ParseList(listed.RootElement, Providers.DeepSeek);
    Check(string.Join(",", entries.Select(e => $"{e.Id}:{e.Cost}")) == "a:Free,b:Paid,c:Unknown,d:Free,e:Unknown",
        "Listed flags must be read as given, a missing flag must take the channel default, odd values must be unknown, and duplicates or blank IDs dropped.");
    Check(ModelCosts.ParseList(listed.RootElement, Providers.Grok).Single(e => e.Id == "d").Cost == ModelCost.Unknown, "A missing flag on a per-model channel must stay unknown.");
}
using (var malformed = JsonDocument.Parse("""{"object":"list"}"""))
{
    bool refused = false;
    try { ModelCosts.ParseList(malformed.RootElement, Providers.DeepSeek); } catch (FormatException) { refused = true; }
    Check(refused, "A model list without data must be refused rather than read as empty.");
}
Check(ModelCosts.Summary(Array.Empty<ModelEntry>()) == "", "An empty list must produce no summary.");
Check(ModelCosts.Summary(new[] { new ModelEntry("g", ModelCost.Unknown) }).Contains("未标明哪些模型免费", StringComparison.Ordinal), "An all-unknown list must say so instead of reporting zero free models.");
Check(ModelCosts.Summary(new[] { new ModelEntry("x", ModelCost.Free), new ModelEntry("y", ModelCost.Paid), new ModelEntry("z", ModelCost.Unknown) }) == "免费 1 个，付费 1 个，未标明 1 个。免费模型：x。",
    "A mixed list must give every count and name the free models.");
Check(ModelCosts.Summary(new[] { new ModelEntry("x", ModelCost.Free), new ModelEntry("w", ModelCost.Free) }) == "免费 2 个，付费 0 个。", "An all-free list must not repeat every ID.");
Check(ModelCosts.Summary(new[] { new ModelEntry("p", ModelCost.Paid), new ModelEntry("u", ModelCost.Unknown), new ModelEntry("v", ModelCost.Unknown) }) == "目录未标明哪些模型免费：明确付费 1 个，其余 2 个未标明，实际以账号权限和上游计费为准。",
    "A list that marks some models paid and none free must not claim zero free models.");
Check(ModelCosts.Summary(new[] { new ModelEntry("p", ModelCost.Paid) }) == "免费 0 个，付费 1 个。", "An all-paid list may say there is no free model.");
Check(ModelCosts.Label(ModelCost.Free) == "免费" && ModelCosts.Label(ModelCost.Paid) == "付费" && ModelCosts.Label(ModelCost.Unknown) == "未标明", "Labels must read as free, paid and unstated.");

// Logon start: the Run command, parsing an existing entry, and the state the switch shows.
const string startupExe = @"C:\Program Files\EveProxy\EveProxy.exe";
Check(StartupEntry.Command(startupExe) == "\"C:\\Program Files\\EveProxy\\EveProxy.exe\" --tray", "The Run command must quote the path and start in the tray.");
Check(StartupEntry.Command(@"\\server\share\EveProxy.exe").StartsWith("\"\\\\server", StringComparison.Ordinal), "A UNC path must be accepted.");
foreach (string bad in new[] { "", "EveProxy.exe", @"relative\EveProxy.exe", @"C:\EveProxy.bat", "C:\\Eve\"Proxy.exe", "C:\\Eve\nProxy.exe" })
    Invalid(() => StartupEntry.Command(bad), $"A startup entry must not be written for {bad.Replace("\n", "\\n")}.");
Check(StartupEntry.ExecutableOf("\"C:\\A B\\EveProxy.exe\" --tray") == @"C:\A B\EveProxy.exe", "A quoted command must yield its quoted path.");
Check(StartupEntry.ExecutableOf(@"C:\A B\EveProxy.exe --tray") == @"C:\A B\EveProxy.exe" && StartupEntry.ExecutableOf(@"C:\Tools\a.exe.bak\EveProxy.exe") == @"C:\Tools\a.exe.bak\EveProxy.exe",
    "An unquoted command must end at the first .exe followed by a space or the end.");
Check(StartupEntry.ExecutableOf("") == null && StartupEntry.ExecutableOf("\"unterminated") == null && StartupEntry.ExecutableOf("notepad") == null, "Unreadable commands must yield no path.");
Check(StartupEntry.SamePath(@"c:/program files/eveproxy/EVEPROXY.EXE", startupExe) && !StartupEntry.SamePath(@"D:\EveProxy\EveProxy.exe", startupExe), "Paths must compare case-insensitively with either separator.");
Check(!StartupEntry.DisabledBySystem(null) && !StartupEntry.DisabledBySystem([]) && !StartupEntry.DisabledBySystem([2, 0, 0]) && !StartupEntry.DisabledBySystem([6]), "Even StartupApproved flags or no flag must leave the entry enabled.");
Check(StartupEntry.DisabledBySystem([3, 0, 0]) && StartupEntry.DisabledBySystem([7]), "Odd StartupApproved flags must count as disabled by the user.");
Check(StartupEntry.Evaluate(null, null, startupExe).State == StartupState.Off, "No Run value must read as off.");
Check(StartupEntry.Evaluate(StartupEntry.Command(startupExe), [2, 0], startupExe).State == StartupState.On, "Our own entry for this copy must read as on.");
Check(StartupEntry.Evaluate(StartupEntry.Command(startupExe), [3, 0], startupExe).State == StartupState.DisabledBySystem, "An entry disabled in Task Manager must not read as on.");
var elsewhere = StartupEntry.Evaluate("\"D:\\Old\\EveProxy.exe\" --tray", null, startupExe, _ => false);
Check(elsewhere is { State: StartupState.OtherLocation, OtherExecutable: @"D:\Old\EveProxy.exe", OtherExists: false } && StartupEntry.Describe(elsewhere).Contains("文件不存在", StringComparison.Ordinal),
    "An entry for a moved or other copy must read as pointing elsewhere and say when that file is gone.");
Check(StartupEntry.Evaluate("garbage", null, startupExe).OtherExecutable == "garbage", "An unreadable value under our name must be shown as is, not as on.");
Check(new[] { StartupState.Off, StartupState.On, StartupState.DisabledBySystem }.All(s => StartupEntry.Describe(new StartupStatus(s)).Length > 0), "Every startup state must have a description.");
int probes = 0;
var unc = StartupEntry.Evaluate(@"""\\nas\apps\EveProxy.exe"" --tray", null, startupExe, _ => { probes++; return false; });
Check(unc is { State: StartupState.OtherLocation, OtherExists: null } && probes == 0 && StartupEntry.Describe(unc).Contains("网络位置", StringComparison.Ordinal),
    "An entry on a UNC path must not be probed (an offline share would block the UI) and must say its existence is unchecked.");
Check(StartupEntry.Evaluate(@"""D:\Old\EveProxy.exe""", null, startupExe, _ => null).OtherExists == null, "A caller that declines to probe (a mapped network drive) must leave existence unknown.");
string deep = @"C:\" + string.Join(@"\", Enumerable.Repeat("目录", 80)) + @"\EveProxy.exe";
string fits = @"C:\" + new string('a', 251 - @"C:\".Length - @"\EveProxy.exe".Length) + @"\EveProxy.exe";
Check(fits.Length == 251 && StartupEntry.FitsRunKey(fits) && StartupEntry.Command(fits).Length == StartupEntry.MaxCommandLength, "A command of exactly 260 characters must be written.");
Check(!StartupEntry.FitsRunKey(fits.Insert(3, "b")) && !StartupEntry.FitsRunKey(deep), "A command over 260 characters must not fit the Run key.");
Invalid(() => StartupEntry.Command(deep), "A Run command over 260 characters must be refused rather than stored and silently skipped by Windows.");
Console.WriteLine($"PASS: {assertions} core checks");


// A stand-in for github.com's release pages: /releases/latest redirects to the tag, asset URLs redirect to a
// download host that answers HEAD with the size. `latestFailure(attempt)` makes an attempt fail instead.
sealed class StubGitHub(string releases, Dictionary<string, long> assets, Func<int, Exception?>? latestFailure, string? latestTag, TimeSpan? latestDelay) : HttpMessageHandler
{
    public int Gets;
    public readonly List<string> Methods = [], Paths = [];
    public string DownloadBase = "https://release-assets.example.test/";
    public readonly HashSet<string> MissingAtStorage = [];
    public TimeSpan HopDelay = TimeSpan.Zero;
    public string? FailOnceAtStorage;
    public string? RateLimitOnceAtStorage;
    public readonly Dictionary<string, int> FirstHopHits = [], StorageHits = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        string url = request.RequestUri!.AbsoluteUri;
        lock (Methods) { Methods.Add(request.Method.Method); Paths.Add(request.RequestUri.AbsolutePath); }
        if (url == releases + "latest")
        {
            int attempt = Interlocked.Increment(ref Gets) - 1;
            if (latestDelay is { } delay) await Task.Delay(delay, cancellation);
            if (latestFailure?.Invoke(attempt) is { } failure) throw failure;
            if (latestTag == null) return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            var found = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
            found.Headers.Location = new Uri(releases + "tag/" + latestTag);
            return found;
        }
        string prefix = releases + "download/v1.4.0/";
        if (request.Method == HttpMethod.Head && url.StartsWith(prefix, StringComparison.Ordinal))
        {
            string name = Uri.UnescapeDataString(url[prefix.Length..]);
            lock (Methods) FirstHopHits[name] = FirstHopHits.GetValueOrDefault(name) + 1;
            await Task.Delay(HopDelay, cancellation);
            if (!assets.ContainsKey(name)) return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            var redirect = new HttpResponseMessage(System.Net.HttpStatusCode.Found);
            redirect.Headers.Location = new Uri(DownloadBase + Uri.EscapeDataString(name));
            return redirect;
        }
        if (request.Method == HttpMethod.Head && request.RequestUri.Host == "release-assets.example.test")
        {
            string name = Uri.UnescapeDataString(request.RequestUri.AbsolutePath.TrimStart('/'));
            int hits;
            lock (Methods) hits = StorageHits[name] = StorageHits.GetValueOrDefault(name) + 1;
            await Task.Delay(HopDelay, cancellation);
            if (name == FailOnceAtStorage && hits == 1) throw new HttpRequestException(HttpRequestError.SecureConnectionError, "TLS handshake timeout");
            if (name == RateLimitOnceAtStorage && hits == 1) return new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            if (MissingAtStorage.Contains(name)) return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            var ok = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            ok.Content.Headers.ContentLength = assets[name];
            return ok;
        }
        return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
    }
}
