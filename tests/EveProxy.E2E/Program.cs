using System.Diagnostics;
using System.Net;
using System.Text;
using EveProxy.Core;
using EveProxy.E2E;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

// End-to-end checks of the shipped desktop: a real process and window, driven only through UI Automation,
// the way a user or a screen reader drives it. Every launch uses a temporary data directory with fixture
// settings, a free loopback port and a fake `gh`; nothing reaches a real upstream, GitHub or user settings.
// The clipboard is touched only with --clipboard (CI).
if (FakeGh.InvokedAsGh()) return FakeGh.Run(args);

string? appArgument = null;
bool useClipboard = false;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--app" && i + 1 < args.Length) appArgument = args[++i];
    else if (args[i] == "--clipboard") useClipboard = true;
    else { Console.Error.WriteLine("Usage: EveProxy.E2E [--app <EveProxy.exe>] [--clipboard]"); return 2; }
}
string app = Path.GetFullPath(appArgument ?? Harness.DefaultApp());
if (!File.Exists(app)) { Console.Error.WriteLine("FAIL: desktop executable not found: " + app); return 1; }
FakeGh.Install();
using var h = new Harness(app, useClipboard, Path.Combine(Environment.CurrentDirectory, "artifacts", "e2e"));
try
{
    Scenarios.FirstRun(h);
    Scenarios.ServiceJourney(h);
    Console.WriteLine($"PASS: {h.Checks} end-to-end UI checks of {Path.GetFileName(app)} {h.Version} (isolated data, fake gh, no real accounts)");
    return 0;
}
catch (Exception ex)
{
    h.SaveEvidence("failure");
    Console.Error.WriteLine($"FAIL: end-to-end UI checks: {ex.Message}");
    Console.Error.WriteLine(ex.StackTrace);
    return 1;
}

internal static class Scenarios
{
    private const string Password = "e2e-fixture-password-not-real";
    private const string Device = "e2e-fixture-device-not-real";

    // A first run with no account.
    public static void FirstRun(Harness h)
    {
        string data = h.NewDataDirectory();
        var process = h.Launch(data);
        var window = h.MainWindow(process);

        // A packaged program runs on the private .NET runtime beside it (AppHostRelativeDotNet), never on a
        // machine-wide installation such as the SDK on this runner.
        string runtime = Path.Combine(Path.GetDirectoryName(h.App)!, "runtime");
        if (Directory.Exists(runtime))
        {
            process.Refresh();
            var modules = process.Modules.Cast<ProcessModule>().Select(m => m.FileName).ToList();
            bool LoadedFrom(string module, string folder) => modules.Any(m =>
                string.Equals(Path.GetFileName(m), module, StringComparison.OrdinalIgnoreCase) && UpdatePackage.Within(m, Path.Combine(runtime, folder)));
            h.Check(LoadedFrom("hostfxr.dll", "host") && LoadedFrom("coreclr.dll", @"shared\Microsoft.NETCore.App") &&
                LoadedFrom("wpfgfx_cor3.dll", @"shared\Microsoft.WindowsDesktop.App") &&
                !modules.Any(m => string.Equals(Path.GetFileName(m), "coreclr.dll", StringComparison.OrdinalIgnoreCase) && !UpdatePackage.Within(m, runtime)),
                "The packaged program must load .NET and WPF only from its own runtime folder.");
        }

        // The window fits the screen (small or highly scaled work areas shrink it), shows the build version,
        // and starts stopped with the empty-account guidance.
        var screen = h.Automation.GetDesktop().BoundingRectangle;
        var frame = window.BoundingRectangle;
        h.Check(frame.Left >= screen.Left - 16 && frame.Top >= screen.Top - 16 && frame.Right <= screen.Right + 16 && frame.Bottom <= screen.Bottom + 16,
            $"The window {frame} must fit the screen {screen}.");
        h.Check(h.TextOf(window, "VersionLabel") == "v" + h.Version, "The title bar must show the version of the running executable.");
        h.WaitFor(() => Harness.Find(window, "ProviderBox"), "the page content to be reachable through UI Automation, as screen readers need it");
        h.WaitUntil(() => h.TextOf(window, "ServiceStatus") == "已停止", "the stopped status");
        h.Check(h.TextOf(window, "ServiceDetail") == "服务已停止，账号和连接设置可修改。", "The stopped service must say that settings can be changed.");
        h.Check(h.TextOf(window, "AccountSummary") == "DeepSeek · 0 个账号 · 0 个启用", "A first run must start on DeepSeek without accounts.");
        var addFirst = h.Named(window, "+ 添加首个账号", ControlType.Button);
        h.Check(Harness.IsShown(addFirst), "An empty channel must offer to add its first account.");

        // Settings are encrypted at rest from the first start.
        string file = Path.Combine(data, "settings.dpapi");
        h.WaitUntil(() => File.Exists(file), "settings.dpapi to be created");
        string key = h.ReadSettings(data).ApiKey;
        byte[] raw = File.ReadAllBytes(file);
        h.Check(IndexOf(raw, Encoding.UTF8.GetBytes(key)) < 0 && IndexOf(raw, Encoding.Unicode.GetBytes(key)) < 0,
            "settings.dpapi must not contain the local API key in clear text.");

        // The startup update check finds the newer release and leads to it.
        var banner = h.WaitFor(() => Harness.Find(window, "SidebarUpdateButton") is { } b && Harness.IsShown(b) ? b : null, "the new-version banner", 45);
        Harness.Invoke(banner);
        h.WaitUntil(() => Harness.IsSelected(h.Get(window, "NavSettings")), "the banner to open 设置与更新");
        h.WaitUntil(() => h.TextOf(window, "UpdateStatus").Contains($"发现新版本 {FakeGh.Release}"), "the update status to name the new release");
        h.Check(h.Get(window, "DownloadUpdateButton").IsEnabled, "A newer release must enable 下载并重启更新.");
        h.CheckAccessibleNames(window, "设置与更新");

        // Navigation by UI Automation selection, as screen readers do it, opens each page.
        foreach (var (nav, marker) in new[] { ("NavConnect", "ProbeButton"), ("NavLogs", "LogsBox"), ("NavSettings", "PortBox"), ("NavWorkspace", "ProviderBox") })
        {
            Harness.Select(h.Get(window, nav));
            h.WaitUntil(() => Harness.IsShown(Harness.Find(window, marker)), $"{nav} to open its page");
            h.CheckAccessibleNames(window, nav);
            if (nav == "NavConnect")
            {
                h.Check(!h.Get(window, "ProbeButton").IsEnabled && !h.Get(window, "TestButton").IsEnabled, "Probes must wait for a running service.");
                h.Check(h.TextOf(window, "SnippetBox").Contains("http://127.0.0.1:22217/v1/chat/completions"), "The self-test command must use the local endpoint.");
            }
        }

        // The key is masked until asked for.
        h.Check(h.TextOf(window, "ApiKeyBox").StartsWith("sk-local-••••", StringComparison.Ordinal) && h.TextOf(window, "ApiKeyBox") != key, "The API key must be masked by default.");
        Harness.Invoke(h.Get(window, "ToggleKeyMaskButton"));
        h.WaitUntil(() => h.TextOf(window, "ApiKeyBox") == key, "the eye button to reveal the key");
        Harness.Invoke(h.Get(window, "ToggleKeyMaskButton"));
        h.WaitUntil(() => h.TextOf(window, "ApiKeyBox").StartsWith("sk-local-••••", StringComparison.Ordinal), "the eye button to mask the key again");

        // The theme switches at once and is remembered.
        h.Check(h.TextOf(window, "ThemeLabel") == "夜空深色", "The light theme must offer the dark one.");
        Harness.Invoke(h.Get(window, "ThemeToggleButton"));
        h.WaitUntil(() => h.TextOf(window, "ThemeLabel") == "晴空浅色", "the theme to switch");
        h.WaitUntil(() => h.ReadSettings(data).DarkTheme, "the theme to be saved");

        // The account editor rejects incomplete credentials with a clear message and saves nothing.
        // Pages are detached while another page is shown, so elements are looked up again after navigating.
        Harness.Invoke(h.Named(window, "+ 添加首个账号", ControlType.Button));
        h.WaitUntil(() => Harness.IsShown(Harness.Find(window, "AccountName")) && h.TextOf(window, "AccountEditorTitle") == "添加账号", "the account editor");
        h.Check(h.TextOf(window, "AccountName") == "我的 DeepSeek", "A new account must get a default name.");
        Harness.Invoke(h.Get(window, "SaveAccountButton"));
        h.Check(h.DismissDialog(window).Contains("需要登录名、密码和真实 device_id"), "Saving without credentials must explain what is missing.");
        h.Check(h.TextOf(window, "AccountSummary") == "DeepSeek · 0 个账号 · 0 个启用", "A rejected account must not be saved.");

        // A complete account is saved encrypted and shown without its secrets.
        Harness.SetValue(h.Get(window, "AccountName"), "E2E 测试账号");
        Harness.SetValue(h.Get(window, "AccountLogin"), "e2e.user@example.test");
        Harness.SetValue(h.Get(window, "AccountPassword"), Password);
        Harness.SetValue(h.Get(window, "AccountDevice"), Device);
        Harness.Invoke(h.Get(window, "SaveAccountButton"));
        h.WaitUntil(() => h.TextOf(window, "AccountSummary") == "DeepSeek · 1 个账号 · 1 个启用", "the account to be saved");
        h.WaitUntil(() => h.TextOf(window, "Notice").Contains("账号已加密保存"), "the save confirmation");
        h.Check(Harness.FindByName(window, "e2•••@example.test", ControlType.Text) != null && Harness.FindByName(window, "独立 device_id · 已启用", ControlType.Text) != null, "The account card must mask the login and name its credential.");
        h.CheckNotShown(window, "account list", Password, Device);
        var saved = h.ReadSettings(data).Accounts.Single();
        h.Check(saved.Password == Password && saved.DeviceId == Device && saved.Login == "e2e.user@example.test", "The account must be saved as entered.");
        h.CheckAccessibleNames(window, "account list");

        // Switching channels keeps every channel's accounts; Qingyan switches save through UI Automation.
        Harness.Select(h.Named(window, "智谱清言", ControlType.ListItem));
        h.WaitUntil(() => h.TextOf(window, "ChannelTitle") == "智谱清言" && h.TextOf(window, "AccountSummary") == "智谱清言 · 0 个账号 · 0 个启用", "the switch to 智谱清言");
        h.WaitUntil(() => h.TextOf(window, "Notice").Contains("已切换到智谱清言"), "the channel switch notice");
        var thinking = h.Get(window, "QingyanThinkingBox");
        Harness.Toggle(thinking);
        h.WaitUntil(() => h.ReadSettings(data).QingyanThinking, "the deep-thinking switch to be saved");
        Harness.Toggle(h.Get(window, "QingyanThinkingBox"));
        h.WaitUntil(() => !h.ReadSettings(data).QingyanThinking, "the deep-thinking switch to be cleared");
        Harness.Select(h.Named(window, "DeepSeek", ControlType.ListItem));
        h.WaitUntil(() => h.TextOf(window, "AccountSummary") == "DeepSeek · 1 个账号 · 1 个启用", "the DeepSeek account to be kept");

        // Invalid settings are explained and not applied; valid ones update the endpoint at once.
        Harness.Select(h.Get(window, "NavSettings"));
        // A run on an isolated data directory must never register itself in the user's startup list.
        h.Check(!h.Get(window, "AutoStartBox").IsEnabled && h.TextOf(window, "AutoStartStatus").Contains("EVEPROXY_DATA_DIR"), "Logon start must be unavailable on an isolated data directory.");
        Harness.SetValue(h.Get(window, "PortBox"), "80");
        var save = h.Named(window, "保存设置", ControlType.Button);
        Harness.Invoke(save);
        h.Check(h.DismissDialog(window).Contains("端口必须在 1024–65535 之间"), "A privileged port must be rejected with its valid range.");
        h.Check(h.TextOf(window, "EndpointBox") == "http://127.0.0.1:22217/v1", "A rejected port must not change the endpoint.");
        int port = Harness.FreePort();
        Harness.SetValue(h.Get(window, "PortBox"), port.ToString());
        Harness.Invoke(save);
        h.WaitUntil(() => h.TextOf(window, "EndpointBox") == $"http://127.0.0.1:{port}/v1", "the endpoint to follow the saved port");
        Harness.Select(h.Get(window, "NavConnect"));
        h.WaitUntil(() => h.TextOf(window, "HintRootUrlText").Contains($"http://127.0.0.1:{port}") && h.TextOf(window, "SnippetBox").Contains($"127.0.0.1:{port}/v1"), "the connection hints to follow the port");
        Harness.Select(h.Get(window, "NavWorkspace"));

        if (h.UseClipboard)
        {
            Harness.Invoke(h.Get(window, "CopyKeyButton"));
            h.WaitUntil(() => h.TextOf(window, "CopyKeyButton") == "✓ 已复制", "copy feedback on the button", 5);
            h.WaitUntil(() => Harness.ClipboardText() == key, "the API key on the clipboard", 5);
            h.WaitUntil(() => h.TextOf(window, "Notice").StartsWith("API Key 已复制", StringComparison.Ordinal), "the copy notice", 5);
            h.WaitUntil(() => h.TextOf(window, "CopyKeyButton") == "复制 Key", "the copy button label to come back", 5);
        }

        // At the minimum width the top bar wraps instead of pushing its buttons out of the window (v1.0.2).
        var transform = window.Patterns.Transform.Pattern;
        h.Check(transform.CanResize.ValueOrDefault, "The window must be resizable.");
        transform.Resize(920, 600);
        Thread.Sleep(800);
        h.CheckInside(window, "920 px wide", "CopyUrlButton", "ToggleKeyMaskButton", "CopyKeyButton", "StartButton", "ExitButton");
        transform.Resize(700, 500);
        Thread.Sleep(800);
        h.Check(window.BoundingRectangle.Width > 700, "The window must not shrink below its minimum width.");
        transform.Resize(1080, 740);
        Thread.Sleep(500);

        // 退出程序 ends the process; everything set above survives a restart, and the service stays stopped.
        Harness.Invoke(h.Get(window, "ExitButton"));
        h.WaitUntil(() => process.HasExited, "the program to exit after 退出程序", 30);
        var again = h.Launch(data);
        var window2 = h.MainWindow(again);
        h.WaitUntil(() => h.TextOf(window2, "ThemeLabel") == "晴空浅色", "the dark theme after a restart");
        h.WaitUntil(() => h.TextOf(window2, "AccountSummary") == "DeepSeek · 1 个账号 · 1 个启用", "the account after a restart");
        h.Check(h.TextOf(window2, "EndpointBox") == $"http://127.0.0.1:{port}/v1", "The port must survive a restart.");
        Thread.Sleep(3000);
        h.Check(h.TextOf(window2, "ServiceStatus") == "已停止" && !Harness.Accepts(IPAddress.Loopback, port), "A service that was never started must stay stopped.");

        // Closing the window keeps the program in the tray; a second launch says where it is and exits.
        window2.Close();
        h.WaitUntil(() => !Harness.IsVisible(window2), "the window to hide in the tray");
        Thread.Sleep(1000);
        h.Check(!again.HasExited, "Closing the window must keep the program running in the tray.");
        var second = h.Launch(data);
        h.Check(h.DismissProcessDialog(second).Contains("EveProxy 已在运行，请从系统托盘打开。"), "A second launch must point to the running program.");
        h.WaitUntil(() => second.HasExited, "the second launch to exit", 15);
        Harness.Kill(again);
    }

    // Starting, stopping and remembering the service, and the boundary of the local API it opens.
    public static void ServiceJourney(Harness h)
    {
        string data = h.NewDataDirectory();
        int port = Harness.FreePort();
        // An unexpired fixture Grok authorization: the gateway starts without contacting xAI.
        var fixture = new Settings
        {
            Provider = Providers.Grok, Port = port, ServiceDesired = true,
            Accounts = [new Account { Provider = Providers.Grok, Name = "E2E Grok", AccessToken = "e2e-fixture-access-not-real", RefreshToken = "e2e-fixture-refresh-not-real-0123456789", TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() }]
        };
        h.WriteSettings(data, fixture);
        string key = fixture.ApiKey;
        bool Listening() => Harness.Accepts(IPAddress.Loopback, port);

        // A service left running starts with the program, without any dialog, and locks the configuration.
        var process = h.Launch(data);
        var window = h.MainWindow(process);
        h.WaitUntil(() => h.TextOf(window, "ServiceStatus") == "账号已就绪", "the remembered service to start", 60);
        h.Check(Harness.IsShown(Harness.Find(window, "StopButton")) && !Harness.IsShown(Harness.Find(window, "StartButton")), "A running service must offer 停止服务 instead of 启动服务.");
        h.Check(!h.Get(window, "ProviderBox").IsEnabled, "Channels must be locked while the service runs.");
        h.Check(Harness.IsShown(Harness.FindByName(window, "服务运行期间配置只读；停止服务后可切换通道或修改账号。", ControlType.Text)), "The read-only banner must explain the lock.");
        h.Check(window.ModalWindows.Length == 0, "An automatic start must not open a dialog.");

        // The local API: the local key is required, browser pages are refused, and only loopback listens.
        var (status, body) = Harness.Models(port, key);
        h.Check(status == HttpStatusCode.OK && body.Contains("grok-build"), $"/v1/models with the local key must list the Grok models (got {(int)status}).");
        h.Check(Harness.Models(port, null).Status == HttpStatusCode.Unauthorized, "A request without the key must get 401.");
        h.Check(Harness.Models(port, key + "x").Status == HttpStatusCode.Unauthorized, "A wrong key must get 401.");
        h.Check(Harness.Models(port, key, "https://page.example").Status == HttpStatusCode.Forbidden, "A browser page must get 403 even with the key.");
        foreach (var address in Harness.NonLoopbackAddresses())
            h.Check(!Harness.Accepts(address, port), $"The service must not listen on {address}.");

        // The probe lists models without sending a chat.
        Harness.Select(h.Get(window, "NavConnect"));
        var probe = h.Get(window, "ProbeButton");
        h.WaitUntil(() => probe.IsEnabled, "the probe to be available");
        Harness.Invoke(probe);
        h.WaitUntil(() => h.TextOf(window, "Notice").Contains("本地接口正常，可用模型：") && h.TextOf(window, "Notice").Contains("grok-build"), "the probe result");
        // Grok's preset list says nothing about cost, so the probe must not report any model as free.
        h.WaitUntil(() => h.TextOf(window, "Notice").Contains("未标明哪些模型免费"), "the probe to report that Grok models carry no free label");
        h.CheckAccessibleNames(window, "running service");
        Harness.Select(h.Get(window, "NavWorkspace"));

        // 停止服务 frees the port and is remembered.
        Harness.Invoke(h.Get(window, "StopButton"));
        h.WaitUntil(() => h.TextOf(window, "ServiceStatus") == "已停止", "the service to stop", 30);
        h.WaitUntil(() => !Listening(), "the port to be released");
        h.WaitUntil(() => h.ReadSettings(data).ServiceDesired == false, "the stop to be remembered");

        // A manual start is remembered.
        Harness.Invoke(h.Get(window, "StartButton"));
        h.WaitUntil(() => h.TextOf(window, "ServiceStatus") == "账号已就绪", "the manual start", 60);
        h.WaitUntil(() => h.ReadSettings(data).ServiceDesired == true, "the start to be remembered");

        // Quitting stops the service but does not count as stopping it.
        Harness.Invoke(h.Get(window, "ExitButton"));
        h.WaitUntil(() => process.HasExited, "the program to exit", 30);
        h.Check(!Listening(), "Quitting must stop the service.");
        h.Check(h.ReadSettings(data).ServiceDesired == true, "Quitting must not change the remembered state.");

        // --tray: no window, and the remembered service starts in the background. A forced end stops it too.
        var tray = h.Launch(data, "--tray");
        h.WaitUntil(() => Harness.Models(port, key).Status == HttpStatusCode.OK, "the remembered service to start in the tray", 60);
        h.Check(!h.HasVisibleWindow(tray), "--tray must not show the window.");
        Harness.Kill(tray);
        h.WaitUntil(() => !Listening(), "a forced end to stop the service");
        h.Check(h.ReadSettings(data).ServiceDesired == true, "A forced end must not change the remembered state.");

        // Stop, hide in the tray, then --start-service from a second launch: the running instance starts the
        // service, the second launch exits at once without a dialog, and the remembered stop stays.
        process = h.Launch(data);
        window = h.MainWindow(process);
        h.WaitUntil(() => h.TextOf(window, "ServiceStatus") == "账号已就绪", "the remembered service to start again", 60);
        Harness.Invoke(h.Get(window, "StopButton"));
        h.WaitUntil(() => h.TextOf(window, "ServiceStatus") == "已停止" && !Listening(), "the service to stop", 30);
        window.Close();
        h.WaitUntil(() => !Harness.IsVisible(window), "the window to hide");
        var signal = h.Launch(data, "--start-service");
        h.WaitUntil(() => signal.HasExited, "the --start-service launch to exit", 15);
        h.Check(signal.ExitCode == 0 && !h.HasVisibleWindow(process), "--start-service must exit cleanly without showing anything.");
        h.WaitUntil(() => Harness.Models(port, key).Status == HttpStatusCode.OK, "the running instance to start the service", 60);
        h.Check(h.ReadSettings(data).ServiceDesired == false, "--start-service must not change the remembered state.");
        Harness.Kill(process);
        h.WaitUntil(() => !Listening(), "the port to be released");

        // With the stop remembered, a tray launch stays stopped.
        var quiet = h.Launch(data, "--tray");
        Thread.Sleep(5000);
        h.Check(!quiet.HasExited && !h.HasVisibleWindow(quiet) && !Listening(), "A remembered stop must keep a tray launch stopped.");
        Harness.Kill(quiet);
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }
}
