using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeepSeekDesktop.Core;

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
Check(ServiceLaunch.Has(["--tray", "--START-SERVICE"], ServiceLaunch.StartServiceArgument) && !ServiceLaunch.Has(["--tray"], ServiceLaunch.StartServiceArgument), "Launch arguments must match exactly, ignoring case.");
using var unavailable = JsonDocument.Parse("""{"idle":0,"busy":0,"error":0,"invalid":1}""");
Check(!PoolStatus.Parse(unavailable.RootElement).HasUsableAccount, "Listening with an invalid account must not imply chat readiness.");
using var busyPool = JsonDocument.Parse("""{"idle":0,"busy":1,"error":0,"invalid":0}""");
Check(PoolStatus.Parse(busyPool.RootElement).HasUsableAccount, "Busy accounts must not be classified as failed.");
using var partialPool = JsonDocument.Parse("""{"idle":1,"busy":0,"error":1,"invalid":0}""");
Check(PoolStatus.Parse(partialPool.RootElement).HasFailures && PoolStatus.Parse(partialPool.RootElement).HasUsableAccount, "Partial account failures must remain visible.");
bool rejectedMissing = false;
using var missingPool = JsonDocument.Parse("{}");
try { PoolStatus.Parse(missingPool.RootElement); } catch (KeyNotFoundException) { rejectedMissing = true; }
Check(rejectedMissing, "Missing status data must not be silently interpreted as zero.");
string Release(string tag, bool draft = false, bool package = true) => JsonSerializer.Serialize(new
{
    tag_name = tag, draft, prerelease = true, html_url = "https://untrusted.example/",
    assets = package ? new[] { new { name = $"DeepSeekDesktop-{tag[1..]}-win-x64.zip" } } : []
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
var sized = UpdateFeed.Latest("""[{"tag_name":"v0.7.0","draft":false,"assets":[{"name":"DeepSeekDesktop-0.7.0-win-x64.zip.sha256","size":100},{"name":"DeepSeekDesktop-0.7.0-win-x64.zip","size":160280982}]}]""");
Check(sized.PackageSize == 160280982, "The update package size must come from the matching ZIP asset, not its checksum file.");
var half = DownloadWatch.Report(80140491, sized.PackageSize);
Check(half.Fraction is > 0.49 and < 0.51 && half.Message.Contains("76.4 / 152.9 MB") && half.Message.Contains("50%"), "Download progress must show megabytes and a percentage when the size is known.");
Check(DownloadWatch.Report(200_000_000, sized.PackageSize).Fraction == 1 && DownloadWatch.Report(1048576, 0) is { Fraction: null } unknown && unknown.Message.Contains("已下载 1.0 MB"), "Progress must clamp overshoot and stay indeterminate without a known size.");
var watch = new DownloadWatch(TimeSpan.FromSeconds(60)); var clock = DateTimeOffset.UnixEpoch;
Check(!watch.Stalled(0, clock) && !watch.Stalled(0, clock.AddSeconds(59)) && watch.Stalled(0, clock.AddSeconds(60)), "A download receiving no data for the stall limit must be reported as stalled.");
Check(!watch.Stalled(10, clock.AddSeconds(61)) && !watch.Stalled(10, clock.AddSeconds(120)) && watch.Stalled(10, clock.AddSeconds(121)), "New data must restart the stall timer.");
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

// Request pulses: the change in the engine's running totals between two polls.
var pulses = new RequestPulseTracker();
Check(pulses.Observe(0, 0) == (0, 0), "No requests must mean no pulse.");
Check(pulses.Observe(3, 0) == (3, 0) && pulses.Observe(3, 0) == (0, 0), "Each poll must report only the requests since the previous poll.");
Check(pulses.Observe(9, 1) == (6, 1), "Failures must be reported with the requests that include them.");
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

// Counter bars: full request bar once anything was asked, shares for the others with a 2% floor.
Check(CountBars.Of(0, 0, 0) == (0, 0, 0), "Without requests all bars must be empty.");
Check(CountBars.Of(200, 190, 10) == (1, 0.95, 0.05), "Bars must show each count's share of all requests.");
Check(CountBars.Of(1000, 1000, 0) == (1, 1, 0.02) && CountBars.Of(1000, 1, 0).Success == 0.02, "Small shares must still show a sliver.");
Check(CountBars.Of(5, 9, -1) == (1, 1, 0.02), "Out-of-range counts must stay within the bar.");
Console.WriteLine($"PASS: {assertions} core checks");
