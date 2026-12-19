using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveProxy;
using EveProxy.Core;
using System.Reflection;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // A legacy data-directory variable left in the developer's shell would stand in for the default folder.
        Environment.SetEnvironmentVariable("DEEPSEEK_DESKTOP_DATA_DIR", null);
        if (args.Length == 1 && args[0] == "--check-updates")
        {
            var release = UpdateChecker.CheckAsync().GetAwaiter().GetResult();
            Console.WriteLine($"PASS: live private-repository update check; latest {release.Version}");
            return;
        }
        // Isolate the entire UI test suite from any running desktop instance or real user settings.
        using var suiteDataScope = new TempDataScope();
        var app = new App();
        app.InitializeComponent();
        // Do not Show or run the dispatcher: Loaded would access real user settings.
        var window = new MainWindow();
        var root = (FrameworkElement)window.Content;
        ((Panel)root).Background = window.Background;
        root.Measure(new Size(1080, 740));
        root.Arrange(new Rect(0, 0, 1080, 740));
        root.UpdateLayout();
        if (args.Length == 1 && args[0] == "--perf")
        {
            // CPU use of a shown window with a running local gateway (§9); opens a real window for about a minute.
            MeasurePerformance(app, window);
            app.Shutdown();
            return;
        }
        if (args.Length >= 2 && args[0] == "--record")
        {
            // Frames of the live stage while the service starts, runs, stops and fails, for review (no checks):
            // --record <directory> [--dark]. Opens a real window off screen for about 15 seconds.
            Record(window, args[1], args.Contains("--dark"));
            app.Shutdown();
            return;
        }
        if (args.Length >= 2 && args[0] == "--states")
        {
            // Screenshots of every service state for review (no checks): --states <directory> [--dark].
            RenderStates(window, root, args[1], args.Contains("--dark"));
            app.Shutdown();
            return;
        }
        int checks = 0;
        void Check(bool condition, string message)
        {
            checks++;
            if (!condition) throw new Exception(message);
        }
        Check(window.Title == "EveProxy", "Window title must reflect the EveProxy brand.");
        var start = (Button)window.FindName("StartButton");
        var caption = Descendants(start).OfType<TextBlock>().First(t => t.Text == "启动服务");
        Check(caption.Foreground.ToString() == "#FFFFFFFF", "Primary button caption must inherit white.");
        var exit = (Button)window.FindName("ExitButton");
        var exitCaption = Descendants(exit).OfType<TextBlock>().First(t => t.Text == "退出程序");
        Check(exitCaption.Foreground is SolidColorBrush, "Sidebar exit button caption must bind to a theme brush.");
        var version = FileVersionInfo.GetVersionInfo(typeof(App).Assembly.Location);
        Check(((TextBlock)window.FindName("VersionLabel")).Text == $"v{version.ProductVersion!.Split('+')[0]}",
            "TitleBar version badge must match the compiled product version.");
        Check(((TextBlock)window.FindName("VersionDetail")).Text == $"EveProxy {version.ProductVersion!.Split('+')[0]} · 协议引擎 ds-free-api v0.5.1",
            "Settings version must match the compiled product version.");
        Check(((Button)window.FindName("CheckUpdatesButton")).IsEnabled && !((Button)window.FindName("DownloadUpdateButton")).IsEnabled,
            "Update checking must be available without starting the service; installation requires a discovered newer release.");
        Check(((Button)window.FindName("SidebarUpdateButton")).Visibility == Visibility.Collapsed,
            "The new-version banner must stay hidden until a newer release is confirmed.");
        Check(window.Icon is BitmapFrame frame && frame.PixelWidth > 0, "Window icon must load from the application resources.");
        using (var resource = Application.GetResourceStream(new Uri("pack://application:,,,/EveProxy;component/Assets/eveproxy.ico"))!.Stream)
        {
            var decoder = new IconBitmapDecoder(resource, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Check(new[] { 16, 24, 32, 48, 256 }.All(size => decoder.Frames.Any(f => f.PixelWidth == size && f.PixelHeight == size)),
                "Application icon must include native tray, taskbar and Explorer sizes.");
        }
        using (var resource = Application.GetResourceStream(new Uri("pack://application:,,,/EveProxy;component/Assets/eveproxy.ico"))!.Stream)
        using (var icon = new System.Drawing.Icon(resource, new System.Drawing.Size(16, 16)))
            Check(icon.Width == 16 && icon.Height == 16, "Native tray icon must decode at small size.");
        var pages = (TabControl)window.FindName("Pages");
        pages.SelectedIndex = 2;
        var logs = (TextBox)window.FindName("LogsBox");
        logs.Text = "[隔离界面测试] 此处为模拟日志，无真实账号。\n[隔离界面测试] 本地端口已启动，但无可用账号。";
        root.Measure(new Size(1080, 740));
        root.Arrange(new Rect(0, 0, 1080, 740));
        root.UpdateLayout();
        Check(logs.VerticalContentAlignment == VerticalAlignment.Top, "Log text must align at the top.");
        Check(logs.ActualHeight > 300, "Log viewer must fill the available area.");
        // Inject contention without reading or replacing the user's clipboard.
        int attempts = 0;
        string? copied = null;
        var fixtureOwner = new IntPtr(1);
        var recovered = ClipboardWriter.CopyAsync("fixture-only", fixtureOwner, (value, owner) =>
        {
            if (++attempts < 3) return false;
            copied = value;
            return owner == fixtureOwner;
        }).GetAwaiter().GetResult();
        Check(recovered && attempts == 3 && copied == "fixture-only", "Temporary clipboard contention must recover.");
        attempts = 0;
        var contention = Stopwatch.StartNew();
        var exhausted = ClipboardWriter.CopyAsync("fixture-only", fixtureOwner, (_, _) => { attempts++; return false; }).GetAwaiter().GetResult();
        Check(!exhausted && attempts == 20 && contention.Elapsed < TimeSpan.FromSeconds(5), "Permanent contention must stop retrying within a bounded wait without claiming success.");
        var tryWrite = typeof(ClipboardWriter).GetMethod("TryWrite", BindingFlags.Static | BindingFlags.NonPublic)!;
        Check(!(bool)tryWrite.Invoke(null, new object[] { "fixture-only", IntPtr.Zero })!, "Without an owner window the clipboard must be left untouched.");
        if (args.Length is 1 or 2)
        {
            var demo = new Settings
            {
                Provider = Providers.DeepAi,
                DarkTheme = args.Length == 2 && args[1] == "--dark",
                Accounts =
                [
                    new Account { Provider = Providers.DeepAi, Name = "主力开发账号", Login = "eve_dev", AccessToken = "fixture-deepai-preview-key-0000", Enabled = true },
                    new Account { Provider = Providers.CodeBuddy, Name = "CodeBuddy 个人号", RefreshToken = "fixture-buddy-preview-token-0000", Enabled = true },
                    new Account { Provider = Providers.Qingyan, Name = "清言一号", RefreshToken = "fixture-qingyan-preview-token-01", Enabled = true },
                    new Account { Provider = Providers.Qingyan, Name = "清言二号", RefreshToken = "fixture-qingyan-preview-token-02", Enabled = true },
                    new Account { Provider = Providers.Grok, Name = "xAI 开发者账号", RefreshToken = "fixture-grok-preview-token-0000", Enabled = true },
                    new Account { Provider = Providers.DeepSeek, Name = "DeepSeek 主号", Login = "13800006223", Password = "fixture-password", DeviceId = "fixture-device", Enabled = true }
                ]
            };
            AccountDisplay.SessionQuotas[demo.Accounts[0].Id] = "240.0 Theos";
            typeof(MainWindow).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, demo);
            typeof(MainWindow).GetMethod("ApplyCurrentTheme", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            foreach (var m in new[] { "LoadSettings", "LoadAccounts", "ResetAccount", "UpdateState" })
                typeof(MainWindow).GetMethod(m, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
            pages.SelectedIndex = 0;
            ((Panel)root).Background = window.Background;
            foreach (var element in Descendants(root).OfType<UIElement>()) element.InvalidateMeasure();
            root.InvalidateMeasure();
            root.Measure(new Size(1080, 740));
            root.Arrange(new Rect(0, 0, 1080, 740));
            root.UpdateLayout();
            foreach (var element in Descendants(root).OfType<UIElement>()) element.InvalidateMeasure();
            root.InvalidateMeasure();
            root.Measure(new Size(1080, 740));
            root.Arrange(new Rect(0, 0, 1080, 740));
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1080, 740, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(args[0]);
            encoder.Save(file);
            AccountDisplay.SessionQuotas.Clear();
            typeof(MainWindow).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, new Settings());
            typeof(MainWindow).GetMethod("ApplyCurrentTheme", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        }
        var fixture = new Settings { Provider = Providers.Qingyan, Accounts = [new Account { Name = "DeepSeek fixture", Login = "fixture@example.test" }, new Account { Provider = Providers.Qingyan, Name = "清言 fixture", RefreshToken = "fixture-only-refresh-token" }] };
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var grokTestSettings = new Settings { Provider = Providers.Grok, GrokModel = "grok-4.7" };
        var requestFactory = typeof(MainWindow).Assembly.GetType("EveProxy.EngineHost")!.GetMethod("TestRequest", BindingFlags.Static | BindingFlags.NonPublic)!;
        var testPayload = System.Text.Json.JsonSerializer.SerializeToElement(requestFactory.Invoke(null, new object[] { grokTestSettings }));
        var convertedTest = EveProxy.Gateway.GrokProtocol.Chat(testPayload, new EveProxy.Gateway.GrokReplayCache());
        Check(convertedTest["model"]?.ToString() == "grok-4.7" && convertedTest["reasoning"]?["effort"]?.ToString() == "low", "The actual desktop test payload must not disable reasoning on Grok 4.7.");
        foreach (string buddyProvider in new[] { Providers.CodeBuddy, Providers.WorkBuddy })
        {
            var buddyTestSettings = new Settings { Provider = buddyProvider, CodeBuddyModel = "hy4-preview", WorkBuddyModel = "hy4-preview" };
            var buddyTestPayload = System.Text.Json.JsonSerializer.SerializeToElement(requestFactory.Invoke(null, new object[] { buddyTestSettings }));
            var buddyTest = EveProxy.Gateway.BuddyProtocol.Chat(buddyTestPayload, new[] { new EveProxy.Gateway.BuddyModel("hy4-preview", "Hy4", ReasoningEfforts: new[] { "high" }) });
            Check(!buddyTestPayload.TryGetProperty("reasoning_effort", out _) && buddyTest["model"]?.ToString() == "hy4-preview", "The desktop Buddy test must use model defaults rather than force unsupported reasoning=none.");
        }
        {
            var deepAiTestSettings = new Settings { Provider = Providers.DeepAi, DeepAiModel = "glm-5.3-flash" };
            var deepAiTestPayload = System.Text.Json.JsonSerializer.SerializeToElement(requestFactory.Invoke(null, new object[] { deepAiTestSettings }));
            var deepAiTest = EveProxy.Gateway.DeepAiProtocol.Chat(deepAiTestPayload, new[] { new EveProxy.Gateway.DeepAiModel("glm-5.3-flash", "GLM 5.3 Flash", 320000, 131072, null, "0", true, true) });
            Check(!deepAiTestPayload.TryGetProperty("reasoning_effort", out _) && deepAiTest["model"]?.ToString() == "glm-5.3-flash", "The desktop DeepAI test must use model defaults and pass DeepAiProtocol validation.");
            var deepAiResponsesSettings = new Settings { Provider = Providers.DeepAi, DeepAiModel = "gpt-6.2-astra" };
            var responsesFactory = typeof(MainWindow).Assembly.GetType("EveProxy.EngineHost")!.GetMethod("TestResponsesRequest", BindingFlags.Static | BindingFlags.NonPublic)!;
            var responsesPayload = System.Text.Json.JsonSerializer.SerializeToElement(responsesFactory.Invoke(null, new object[] { deepAiResponsesSettings }));
            var nativeTest = EveProxy.Gateway.DeepAiProtocol.NativeResponses(responsesPayload, new[] { new EveProxy.Gateway.DeepAiModel("gpt-6.2-astra", "GPT-6.2 Astra", 320000, 128000, "openai-responses", "40", true, true) });
            Check(nativeTest["model"]?.ToString() == "gpt-6.2-astra" && nativeTest["store"]?.GetValue<bool>() == false, "The desktop DeepAI responses-only test payload must pass NativeResponses validation.");
            var extractReply = typeof(MainWindow).Assembly.GetType("EveProxy.EngineHost")!.GetMethod("ExtractResponsesTestReply", BindingFlags.Static | BindingFlags.NonPublic)!;
            using var sampleResp = System.Text.Json.JsonDocument.Parse("""{"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"连接成功"}]}]}""");
            Check((string)extractReply.Invoke(null, new object[] { sampleResp.RootElement })! == "连接成功", "ExtractResponsesTestReply must extract output_text from Responses output.");
        }
        typeof(MainWindow).GetField("settings", flags)!.SetValue(window, fixture);
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        var providerList = (ListBox)window.FindName("ProviderBox");
        Check(providerList.Items.Count == 6 && providerList.SelectedIndex == 1 && ((TextBlock)window.FindName("ModelHint")).Text.Contains("qingyan-default"), "Master-detail channel list and model labels must agree.");
        var keyText = (TextBlock)window.FindName("ApiKeyBox");
        Check(keyText.Text.StartsWith("sk-local-••••", StringComparison.Ordinal) && !keyText.Text.Equals(fixture.ApiKey, StringComparison.Ordinal), "Top command bar must mask the local API key by default.");
        typeof(MainWindow).GetMethod("ToggleKeyMask_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
        Check(keyText.Text == fixture.ApiKey, "Key eye button must reveal the full local API key on demand.");
        typeof(MainWindow).GetMethod("ToggleKeyMask_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
        Check(keyText.Text.StartsWith("sk-local-••••", StringComparison.Ordinal), "Key eye button must re-mask the local API key on second click.");
        {
            // Narrow windows must wrap the endpoint/key segment rather than push the copy and start buttons off-screen.
            var commandBar = (CommandBarPanel)window.FindName("CommandBar");
            var barButtons = new[] { "CopyUrlButton", "ToggleKeyMaskButton", "CopyKeyButton", "StartButton" }.Select(n => (FrameworkElement)window.FindName(n)).ToArray();
            var fullKey = new TextBlock { Text = fixture.ApiKey, FontFamily = keyText.FontFamily, FontSize = keyText.FontSize };
            // The window sets text in Display mode, whose pixel-snapped glyph advances differ from Ideal mode at
            // 96 DPI; the reference must be measured the same way as the on-screen key.
            TextOptions.SetTextFormattingMode(fullKey, TextOptions.GetTextFormattingMode(keyText));
            fullKey.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double RightEdge(FrameworkElement element) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize)).Right;
            void Layout(double width, double height) { root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height)); root.UpdateLayout(); }
            pages.SelectedIndex = 0;
            foreach (var (width, reveal) in new[] { (1080.0, false), (1080.0, true), (920.0, false), (920.0, true), (640.0, true) })
            {
                if ((bool)typeof(MainWindow).GetField("keyRevealed", flags)!.GetValue(window)! != reveal)
                    typeof(MainWindow).GetMethod("ToggleKeyMask_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                Layout(width, 640);
                foreach (var button in barButtons)
                    Check(button.ActualWidth > 0 && RightEdge(button) <= width + 0.5, $"{button.Name} must stay inside a {width}px window (key revealed: {reveal}).");
                if (width == 920 && reveal)
                    Check(commandBar.IsCompact && keyText.ActualWidth >= fullKey.DesiredSize.Width - 1, "At the minimum window width the revealed key must move to its own line and show in full.");
                if (width == 640)
                    Check(commandBar.IsCompact && keyText.ActualWidth < fullKey.DesiredSize.Width && keyText.ToolTip as string == fixture.ApiKey, "Below the minimum width the revealed key must trim and keep the full value in its tooltip.");
                if (width == 920)
                {
                    var rowActions = Descendants((ListBox)window.FindName("AccountList")).OfType<Button>().Where(b => b.Content as string is "编辑" or "删除").ToArray();
                    Check(rowActions.Length == 2 && rowActions.All(b => b.ActualWidth > 0 && RightEdge(b) <= width + 0.5), "Account row actions must stay inside the minimum-width window.");
                }
            }
            typeof(MainWindow).GetMethod("ToggleKeyMask_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
            Check(keyText.Text.StartsWith("sk-local-••••", StringComparison.Ordinal) && keyText.ToolTip == null, "Re-masking must also drop the full-key tooltip.");
            Layout(1080, 740);
        }
        typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
        Check(fixture.DarkTheme && ((SolidColorBrush)Application.Current.Resources["EpSurfaceBg"]!).Color == Color.FromRgb(0x11, 0x1A, 0x36) && ((TextBlock)window.FindName("ThemeLabel")).Text == "晴空浅色", "Theme toggle must switch to the 夜空深色 palette and offer 晴空浅色.");
        typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
        Check(!fixture.DarkTheme && ((SolidColorBrush)Application.Current.Resources["EpSurfaceBg"]!).Color == Color.FromRgb(0xFF, 0xFF, 0xFF) && ((TextBlock)window.FindName("ThemeLabel")).Text == "夜空深色", "Theme toggle must restore the 晴空浅色 palette and offer 夜空深色.");
        {
            // Embedded fonts load from the application resources, not from fonts the test machine happens to have.
            var resources = Application.Current.Resources;
            foreach (var (key, face) in new[] { ("EpFontDisplay", "Chakra Petch"), ("EpFontMono", "JetBrains Mono") })
            {
                var family = (FontFamily)resources[key]!;
                Check(new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal).TryGetGlyphTypeface(out var glyphs)
                    && glyphs.FontUri.ToString().Contains("Assets/Fonts/", StringComparison.OrdinalIgnoreCase)
                    && glyphs.FamilyNames.Values.Contains(face), $"{key} must load the embedded {face} font.");
            }
            Check(ReferenceEquals(((TextBlock)window.FindName("EndpointBox")).FontFamily, resources["EpFontMono"]) && ReferenceEquals(keyText.FontFamily, resources["EpFontMono"]), "Endpoint and key must use the embedded monospace font.");
            Check(Math.Abs(((Duration)resources["Dur.Card"]!).TimeSpan.TotalMilliseconds - 280) < 0.01
                && Math.Abs(((Duration)resources["Dur.Button"]!).TimeSpan.TotalMilliseconds - 160) < 0.01
                && Math.Abs(((Duration)resources["Dur.LongPress"]!).TimeSpan.TotalMilliseconds - 600) < 0.01,
                "Motion durations must match the work order.");
            var enter = (System.Windows.Media.Animation.KeySpline)resources["Ease.Enter"]!;
            var enterFn = (SplineEase)resources["EaseFn.Enter"]!;
            Check(enter.ControlPoint1 == new Point(0.05, 0.7) && enter.ControlPoint2 == new Point(0.1, 1)
                && Math.Abs(enterFn.Ease(0.3) - enter.GetSplineProgress(0.3)) < 1e-9 && enterFn.Ease(0) == 0 && Math.Abs(enterFn.Ease(1) - 1) < 1e-9
                && resources["Ease.Float"] is System.Windows.Media.Animation.SineEase { EasingMode: System.Windows.Media.Animation.EasingMode.EaseInOut },
                "Easing tokens must share one curve between key frames and From/To animations.");

            // Loops run only while someone can see them and Windows allows animation.
            var target = new Border { Opacity = 1 };
            var blink = new System.Windows.Media.Animation.DoubleAnimation(1, 0.35, new Duration(TimeSpan.FromSeconds(1.4)))
            { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever };
            System.Windows.Media.Animation.Storyboard.SetTarget(blink, target);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(blink, new PropertyPath(UIElement.OpacityProperty));
            var board = new System.Windows.Media.Animation.Storyboard { Children = { blink } };
            var host = new MotionHost(new Window());
            void Simulate(bool visible, bool minimized, bool animations) =>
                typeof(MotionHost).GetMethod("Simulate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(host, new object[] { visible, minimized, animations });
            var loop = host.Register(board, target);
            Check(System.Windows.Media.Animation.Timeline.GetDesiredFrameRate(board) == MotionHost.FrameRate && host.Loops.Contains(loop), "Registered loops must run at 30 frames per second.");
            Simulate(false, false, true);
            loop.Play();
            Check(loop.IsWanted && !loop.IsRunning, "A loop must not start while its window is hidden.");
            Simulate(true, false, true);
            Check(loop.IsRunning, "A wanted loop must run once the window is shown.");
            Simulate(true, true, true);
            Check(loop.IsPaused, "Minimizing must pause running loops.");
            Simulate(false, false, true);
            Check(loop.IsPaused, "Hiding to the tray must keep loops paused.");
            Simulate(true, false, true);
            Check(loop.IsRunning, "Restoring the window must resume paused loops.");
            Simulate(true, false, false);
            Check(!loop.IsRunning && !loop.IsPaused && target.Opacity == 1, "With Windows animations off, loops must rest on their still frame.");
            Simulate(true, false, true);
            Check(loop.IsRunning, "Turning animations back on must restart wanted loops.");
            loop.Stop();
            Check(!loop.IsWanted && !loop.IsRunning && target.Opacity == 1, "Stopping a loop must return to the still frame.");
            Check(typeof(MainWindow).GetProperty("Motion", flags)!.GetValue(window) is MotionHost, "The window must own a motion host.");
            // The process-wide event must not hold the host (this window is never shown, so it never closes), yet a
            // change to the animation setting must still reach it.
            var systemChanged = (System.ComponentModel.PropertyChangedEventHandler?)typeof(SystemParameters)
                .GetField(nameof(SystemParameters.StaticPropertyChanged), BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
            Check(systemChanged?.GetInvocationList().All(handler => handler.Target is not MotionHost) != false, "Motion hosts must listen to system settings weakly.");
            Simulate(true, false, !SystemParameters.ClientAreaAnimation);
            systemChanged?.Invoke(null, new System.ComponentModel.PropertyChangedEventArgs(nameof(SystemParameters.ClientAreaAnimation)));
            Check(host.AnimationsEnabled == SystemParameters.ClientAreaAnimation, "A motion host must follow the Windows animation setting.");
        }
        {
            // A custom channel order shows in the list, and choosing a row picks its channel rather than the default one at that index.
            using var orderScope = new TempDataScope();
            var ordered = new Settings { Provider = Providers.Grok, ProviderOrder = [Providers.DeepAi, Providers.Grok, Providers.DeepSeek, Providers.WorkBuddy, Providers.Qingyan, Providers.CodeBuddy] };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, ordered);
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            Check(providerList.Items.Cast<ProviderChannelItem>().Select(i => i.Provider).SequenceEqual(ordered.ProviderOrder) && providerList.SelectedIndex == 1 && ((ProviderChannelItem)providerList.SelectedItem).Provider == Providers.Grok,
                "The channel list must follow the saved order and select the active channel by name.");
            typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, true);
            try { providerList.SelectedIndex = 0; }
            finally { typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, false); }
            var chosen = (Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!;
            Check(chosen.Provider == Providers.DeepAi && chosen.ProviderOrder.SequenceEqual(ordered.ProviderOrder) && providerList.SelectedIndex == 0, "Choosing the first row of a custom order must switch to that row's channel and keep the order.");
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, fixture);
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        }
        {
            // The background silk (§8) drifts from the start, at 5 frames a second, and like every loop waits for a visible window.
            var windowMotion = (MotionHost)typeof(MainWindow).GetProperty("Motion", flags)!.GetValue(window)!;
            // The star twinkle (v3 §5.5) is the third 5 fps loop; the loops are told apart by the element they animate.
            var slow = windowMotion.Loops.Where(l => l.FrameRate == 5).ToArray();
            object ScopeOf(MotionLoop l) => typeof(MotionLoop).GetField("scope", flags)!.GetValue(l)!;
            var silk = slow.Where(l => ScopeOf(l) == window.FindName("SilkA") || ScopeOf(l) == window.FindName("SilkB")).ToArray();
            var twinkle = slow.Where(l => ScopeOf(l) == window.FindName("StarLayer")).ToArray();
            Check(slow.Length == 3 && silk.Length == 2 && twinkle.Length == 1 && slow.All(l => l.IsWanted && !l.IsRunning) && window.UseLayoutRounding,
                "Both silk spots and the star twinkle must be wanted at 5 fps and wait while the window is hidden; layout must round to whole pixels.");
            // Each token is the whole there-and-back period, so one leg of the alternating drift takes half of it.
            var silkLegs = silk.Select(l => ((System.Windows.Media.Animation.Storyboard)typeof(MotionLoop).GetField("storyboard", flags)!.GetValue(l)!).Children[0].Duration.TimeSpan.TotalSeconds).OrderBy(s => s).ToArray();
            Check(silkLegs.SequenceEqual(new[] { 20.0, 28.0 }), "The silk must take 40 s and 56 s for a full drift there and back.");
            {
                // Starfield (v3 §5.5): about forty stars from a fixed seed just above the silk, three constellations of
                // three or four stars, five twinkling 0.25 ↔ 0.9 over 4 s with staggered starts.
                var starLayer = (Canvas)window.FindName("StarLayer");
                var still = (Canvas)window.FindName("StarFieldStill");
                var twinkling = (Canvas)window.FindName("StarFieldTwinkle");
                var sky = Descendants(starLayer).OfType<System.Windows.Shapes.Ellipse>().ToArray();
                var lines = still.Children.OfType<System.Windows.Shapes.Polyline>().ToArray();
                var shell = (Panel)starLayer.Parent;
                Check(!starLayer.IsHitTestVisible && starLayer.ClipToBounds && Grid.GetRowSpan(starLayer) == 4 && shell.Children.IndexOf(starLayer) == shell.Children.IndexOf((UIElement)window.FindName("SilkLayer")) + 1
                    && System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(starLayer) == null
                    && sky.Length is >= 36 and <= 44 && sky.All(s => s.Width is >= 1.6 and <= 2.4 && s.Fill == Application.Current.Resources["EpStar"]) && twinkling.Children.Count == 5
                    && lines.Length == 3 && lines.All(l => l.Points.Count is 3 or 4 && l.StrokeThickness == 0.8 && l.Stroke == Application.Current.Resources["EpConstellation"]) && still.CacheMode is BitmapCache,
                    "The starfield must hold about forty small stars, three constellation lines and five twinkling stars, cached where still and never hit-tested.");
                {
                    // The still stars' bitmap cache follows the monitor's scale, so at 150% / 200% they stay as sharp as the twinkling ones.
                    var cache = (BitmapCache)still.CacheMode;
                    var sync = typeof(MainWindow).GetMethod("SyncStarCache", flags)!;
                    var dpiBefore = VisualTreeHelper.GetDpi(root);
                    bool atStart = cache.RenderAtScale == VisualTreeHelper.GetDpi(still).DpiScaleX;
                    VisualTreeHelper.SetRootDpi(root, new DpiScale(2, 2));
                    sync.Invoke(window, null);
                    double at200 = cache.RenderAtScale;
                    VisualTreeHelper.SetRootDpi(root, dpiBefore);
                    sync.Invoke(window, null);
                    Check(atStart && at200 == 2 && cache.RenderAtScale == dpiBefore.DpiScaleX, "The star cache must rasterise at the monitor's scale and follow a DPI change.");
                }
                var board = (System.Windows.Media.Animation.Storyboard)typeof(MotionLoop).GetField("storyboard", flags)!.GetValue(twinkle[0])!;
                var twinkles = board.Children.Cast<System.Windows.Media.Animation.DoubleAnimation>().ToArray();
                Check(twinkles.Length == 5 && twinkles.All(a => a.From == 0.25 && a.To == 0.9 && a.Duration.TimeSpan.TotalSeconds * 2 == 4 && a.AutoReverse)
                    && twinkles.Select(a => a.BeginTime!.Value.TotalSeconds).Distinct().Count() == 5 && twinkling.Children.Cast<UIElement>().All(s => s.Opacity == 0.25),
                    "Five stars must twinkle between 0.25 and 0.9 over 4 s, each starting at its own time from where it rests.");
                var plot = typeof(MainWindow).GetMethod("PlotSky", BindingFlags.Static | BindingFlags.NonPublic)!;
                var again = plot.Invoke(null, null)!;
                var stars = (System.Collections.IEnumerable)typeof(MainWindow).GetProperty("Stars", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                Check(((System.Collections.IEnumerable)again.GetType().GetField("Item1")!.GetValue(again)!).Cast<object>().SequenceEqual(stars.Cast<object>()),
                    "The sky must come from a fixed seed: every start places the same stars.");
                // Stars keep off the core card and the detail panel, and stay in the window at the minimum size too.
                var detail = (FrameworkElement)((FrameworkElement)((FrameworkElement)window.FindName("DetailCorners")).Parent).Parent;
                var card = (FrameworkElement)window.FindName("CoreCard");
                foreach (var (width, height) in new[] { (1080.0, 740.0), (920.0, 560.0) })
                {
                    root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height)); root.UpdateLayout();
                    Rect Bounds(FrameworkElement e) => e.TransformToVisual(starLayer).TransformBounds(new Rect(e.RenderSize));
                    var centres = sky.Select(s => new Point(Canvas.GetLeft(s) + s.Width / 2, Canvas.GetTop(s) + s.Height / 2)).ToArray();
                    Check(centres.All(c => c.X > 0 && c.X < width && c.Y > 0 && c.Y < height && !Bounds(card).Contains(c) && !Bounds(detail).Contains(c)),
                        $"At {width} × {height} every star must stay in the window and off the core card and the detail panel.");
                }
                root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
                // The day theme dims the whole layer to 0.6; the night theme shows it in full, in its own star colour.
                bool wasDark = ((Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!).DarkTheme;
                double dayOpacity = starLayer.Opacity;
                typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                bool night = starLayer.Opacity == 1 && ((SolidColorBrush)sky[0].Fill).Color == Argb(0xFFDBEAFE) && ((SolidColorBrush)lines[0].Stroke).Color == Argb(0x2493C5FD);
                typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                Check(!wasDark && dayOpacity == 0.6 && night && starLayer.Opacity == 0.6 && ((SolidColorBrush)sky[0].Fill).Color == Argb(0x5960A5FA), "The stars must dim to 0.6 in the day theme and follow the theme's colours.");
            }
            // The stage keeps the factor it measured with: rounded to whole pixels, its fixed-width child is never clipped.
            foreach (double viewport in new[] { 300.0, 376.0, 400.3, 473.6, 501.7, 560.0, 591.4 })
            {
                var cell = new Border { Width = 380, Height = 592 };
                var scaler = new StageScaler { Child = cell, ViewportHeight = viewport, UseLayoutRounding = true };
                scaler.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                scaler.Arrange(new Rect(scaler.DesiredSize));
                Check(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(cell) == null && scaler.Scale >= scaler.MinScale && scaler.Scale <= 1,
                    $"A {viewport} px viewport must scale the stage without clipping it.");
            }
            // The guide expander keeps CardExpander but has its own header: the chevron turns and the body opens with IsExpanded.
            var guide = (Wpf.Ui.Controls.CardExpander)window.FindName("GuideExpander");
            pages.SelectedIndex = 0;
            root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
            var expandSite = (FrameworkElement)guide.Template.FindName("ExpandSite", guide);
            var headerToggle = (System.Windows.Controls.Primitives.ToggleButton)guide.Template.FindName("HeaderToggle", guide);
            Check(expandSite.Visibility == Visibility.Collapsed && System.Windows.Automation.AutomationProperties.GetName(headerToggle) == "凭据获取方式与协议边界" && guide.Template.FindName("Chevron", guide) is System.Windows.Shapes.Path,
                "The guide must start folded, with a named header and a chevron.");
            var chevron = (FrameworkElement)guide.Template.FindName("Chevron", guide);
            Check(guide.ActualWidth - chevron.TranslatePoint(new Point(chevron.ActualWidth, 0), guide).X < 24, "The chevron must sit at the right end of the guide header.");
            headerToggle.IsChecked = true;
            Check(guide.IsExpanded && expandSite.Visibility == Visibility.Visible, "Clicking the guide header must open it.");
            guide.IsExpanded = false;
            Check(headerToggle.IsChecked == false && expandSite.Visibility == Visibility.Collapsed, "Folding the guide must close it and release the header.");
            Check((int)typeof(MainWindow).GetMethod("ShowCopyButtonFeedback", flags)!.GetParameters()[1].DefaultValue! == 1300, "Copy feedback must last 1.3 s (§8).");

            // Counters moved from the top bar into the core card, with bars for each count's share (§3, §5.2).
            var showCounts = typeof(MainWindow).GetMethod("ShowCounts", flags)!;
            double Bar(string name) => ((ScaleTransform)((FrameworkElement)window.FindName(name)).RenderTransform).ScaleX;
            var core = (FrameworkElement)window.FindName("CoreCard");
            Check(core.IsAncestorOf((DependencyObject)window.FindName("TrafficButton")) && core.IsAncestorOf((DependencyObject)window.FindName("TotalCount"))
                && !((FrameworkElement)window.FindName("CommandBar")).IsAncestorOf((DependencyObject)window.FindName("TotalCount")), "The request counters must sit in the core card, not the top bar.");
            showCounts.Invoke(window, new object[] { 1284L, 1261L, 23L });
            Check(((TextBlock)window.FindName("TotalCount")).Text == "1,284" && ((TextBlock)window.FindName("FailedCount")).Text == "23"
                && Bar("TotalBar") == 1 && Math.Abs(Bar("SuccessBar") - 1261.0 / 1284) < 1e-9 && Math.Abs(Bar("FailedBar") - 0.02) < 1e-9, "Counters must group digits and size their bars by share.");
            showCounts.Invoke(window, new object[] { 0L, 0L, 0L });
            Check(Bar("TotalBar") == 0 && Bar("SuccessBar") == 0 && Bar("FailedBar") == 0, "Without requests the bars must be empty.");
            // The idle poll repeats the same counts every 2 seconds; the bars must be left alone rather than animated again.
            ((ScaleTransform)((FrameworkElement)window.FindName("SuccessBar")).RenderTransform).ScaleX = 0.5;
            showCounts.Invoke(window, new object[] { 0L, 0L, 0L });
            Check(Bar("SuccessBar") == 0.5 && ((TextBlock)window.FindName("TotalCount")).Text == "0", "Unchanged counts must not touch the bars.");
            showCounts.Invoke(window, new object[] { 2L, 2L, 0L });
            Check(Bar("SuccessBar") == 1, "Changed counts must update the bars.");
            showCounts.Invoke(window, new object[] { 0L, 0L, 0L });

            // Armillary decoration (v3): every new element is decoration, so it never takes the pointer and screen readers never meet it.
            foreach (string name in new[] { "BezelTicks", "BezelMajor", "BezelSweep", "BezelLabelTop", "BezelLabelBottom", "CoreCorners", "ListCorners", "DetailCorners" })
            {
                var element = (UIElement)window.FindName(name);
                Check(element != null && !element.IsHitTestVisible && System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(element) == null,
                    $"{name} must be decoration: not hit-testable and outside UI Automation.");
            }
            Check(window.FindName("BezelLabelTop") is TextBlock { Text: "00" } && window.FindName("BezelLabelBottom") is TextBlock { Text: "30" }, "The bezel numerals must read 00 above and 30 below.");
            {
                // 00 stands on a baseline 84 px above the orb's centre (90, 100); 30 hangs from a line 84 px below it.
                var top = (TextBlock)window.FindName("BezelLabelTop");
                var bottom = (TextBlock)window.FindName("BezelLabelBottom");
                var face = new Typeface(top.FontFamily, top.FontStyle, top.FontWeight, top.FontStretch);
                double baseline = new FormattedText("00", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, top.FontSize, Brushes.Black, null,
                    TextOptions.GetTextFormattingMode(top), 1).Baseline;
                Check(Math.Abs(Canvas.GetTop(top) + baseline - 16) < 0.25 && Canvas.GetTop(bottom) == 184 && Canvas.GetLeft(top) + top.Width / 2 == 90 && Canvas.GetLeft(bottom) + bottom.Width / 2 == 90
                    && ReferenceEquals(top.FontFamily, Application.Current.Resources["EpFontMono"]) && top.FontSize == 11,
                    $"The bezel numerals must sit 84 px above and below the orb's centre, centred, in the 11 px monospace face (00 baseline at {Canvas.GetTop(top) + baseline:0.00}, 30 top at {Canvas.GetTop(bottom)}).");
            }
            // The tick rings, drawn alone in black at four times the pixel density and read round their circle (radius 78
            // about the orb's centre), clockwise from the top in tenths of a degree: each run of inked samples is one tick.
            double[] TickAngles(System.Windows.Shapes.Shape source)
            {
                const double scale = 4, radius = 78;
                var copy = new System.Windows.Shapes.Ellipse
                {
                    Width = source.Width, Height = source.Height, Stroke = Brushes.Black, StrokeThickness = source.StrokeThickness,
                    StrokeDashArray = source.StrokeDashArray, StrokeDashOffset = source.StrokeDashOffset, StrokeDashCap = source.StrokeDashCap,
                    RenderTransform = source.RenderTransform, RenderTransformOrigin = source.RenderTransformOrigin
                };
                Canvas.SetLeft(copy, Canvas.GetLeft(source));
                Canvas.SetTop(copy, Canvas.GetTop(source));
                var plate = new Canvas { Width = 180, Height = 200, Children = { copy } };
                plate.Measure(new Size(180, 200));
                plate.Arrange(new Rect(0, 0, 180, 200));
                var bitmap = new RenderTargetBitmap((int)(180 * scale), (int)(200 * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bitmap.Render(plate);
                var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
                bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
                bool Inked(int tenth)
                {
                    double angle = tenth / 10.0 * Math.PI / 180;
                    int x = (int)((90 + radius * Math.Sin(angle)) * scale), y = (int)((100 - radius * Math.Cos(angle)) * scale);
                    return pixels[(y * bitmap.PixelWidth + x) * 4 + 3] > 64;
                }
                var inked = Enumerable.Range(0, 3600).Select(Inked).ToArray();
                // Start reading in a gap, so no tick is split across 0°.
                int origin = Array.FindIndex(inked, i => !i);
                if (origin < 0) return [];
                var centres = new List<double>();
                for (int k = 0, runStart = -1; k <= 3600; k++)
                {
                    int i = (origin + k) % 3600;
                    bool on = k < 3600 && inked[i];
                    if (on && runStart < 0) runStart = k;
                    if (!on && runStart >= 0) { centres.Add(((origin + (runStart + k - 1) / 2.0) / 10.0) % 360); runStart = -1; }
                }
                return centres.Select(c => c > 359 ? c - 360 : c).OrderBy(c => c).ToArray();
            }
            bool EvenlyFrom(double[] angles, int count, double step) =>
                angles.Length == count && angles.Select((a, k) => Math.Abs(a - k * step)).All(error => error < 0.6);
            var ticks = TickAngles((System.Windows.Shapes.Shape)window.FindName("BezelTicks"));
            Check(EvenlyFrom(ticks, 60, 6), $"The bezel must carry 60 evenly spaced ticks, the first straight up and none crowding it (read {ticks.Length}: {string.Join(", ", ticks.Take(4).Select(a => a.ToString("0.0")))} … {string.Join(", ", ticks.TakeLast(2).Select(a => a.ToString("0.0")))}).");
            var majors = TickAngles((System.Windows.Shapes.Shape)window.FindName("BezelMajor"));
            Check(EvenlyFrom(majors, 4, 90), $"The major ticks must fall on 0, 15, 30 and 45 (read {string.Join(", ", majors.Select(a => a.ToString("0.0")))}).");
            {
                // The start sweep lights the ticks clockwise from the top.
                var sweepTicks = (DependencyProperty)typeof(MainWindow).GetField("SweepTicksProperty", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                window.SetValue(sweepTicks, 15);
                var lit = TickAngles((System.Windows.Shapes.Shape)window.FindName("BezelSweep"));
                window.SetValue(sweepTicks, 0);
                var none = TickAngles((System.Windows.Shapes.Shape)window.FindName("BezelSweep"));
                window.SetValue(sweepTicks, 60);
                var all = TickAngles((System.Windows.Shapes.Shape)window.FindName("BezelSweep"));
                window.SetValue(sweepTicks, 0);
                Check(EvenlyFrom(lit, 15, 6) && none.Length == 0 && EvenlyFrom(all, 60, 6),
                    $"The sweep must light the first ticks clockwise from the top (15 lit read {string.Join(", ", lit.Select(a => a.ToString("0")))}; 0 lit read {none.Length}; 60 lit read {all.Length}).");
            }
            {
                // Corner marks sit on top of each panel's content; the detail panel's stay outside its scroller.
                var detailCorners = (FrameworkElement)window.FindName("DetailCorners");
                Check(Ancestors(detailCorners).OfType<ScrollViewer>().FirstOrDefault() == null && ((Panel)detailCorners.Parent).Children[^1] == detailCorners
                    && ((Panel)((FrameworkElement)window.FindName("CoreCorners")).Parent).Children[^1] == window.FindName("CoreCorners")
                    && ((Panel)((FrameworkElement)window.FindName("ListCorners")).Parent).Children[^1] == window.FindName("ListCorners"),
                    "Corner marks must be the top layer of each panel, and the detail panel's must not scroll.");
                var corners = new CornerOrnament { Brush = Brushes.Black, Width = 120, Height = 80 };
                corners.Measure(new Size(120, 80));
                corners.Arrange(new Rect(0, 0, 120, 80));
                var bitmap = new RenderTargetBitmap(120, 80, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(corners);
                var pixels = new byte[120 * 80 * 4];
                bitmap.CopyPixels(pixels, 120 * 4, 0);
                byte Alpha(int x, int y) => pixels[(y * 120 + x) * 4 + 3];
                // Inset 8: the top-left L runs along row 8 and column 8 for 12 px; a rivet sits on that corner and the bottom-right one.
                Check(Alpha(19, 8) == 255 && Alpha(20, 8) == 0 && Alpha(8, 19) == 255 && Alpha(8, 20) == 0 && Alpha(111, 19) == 255 && Alpha(100, 71) == 255 && Alpha(99, 71) == 0
                    && Alpha(60, 8) == 0 && Alpha(60, 40) == 0 && Alpha(9, 9) > 200 && Alpha(110, 70) > 200 && Alpha(110, 9) == 0 && Alpha(9, 70) == 0,
                    "Corner marks must draw a crisp 12 px L at each corner, 8 px in, with rivets top-left and bottom-right only (read " + string.Join(" ", new[] { (19, 8), (20, 8), (8, 19), (8, 20), (111, 19), (100, 71), (99, 71), (60, 8), (60, 40), (9, 9), (110, 70), (110, 9), (9, 70) }.Select(p => $"{p}={Alpha(p.Item1, p.Item2)}")) + ").");
            }
            {
                // Theme changes reach the decoration through resources: no stale colour after switching.
                var ornament = (CornerOrnament)window.FindName("CoreCorners");
                var ticksRing = (System.Windows.Shapes.Shape)window.FindName("BezelTicks");
                Color Tone(Brush? brush) => ((SolidColorBrush)brush!).Color;
                var lightOrnament = Tone(ornament.Brush);
                var lightTicks = Tone(ticksRing.Stroke);
                typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                Check(Tone(ornament.Brush) == Argb(0x8093C5FD) && Tone(ticksRing.Stroke) == Argb(0x80BFDBFE),
                    "The night theme must recolour the corner marks and ticks.");
                typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                Check(Tone(ornament.Brush) == lightOrnament && lightOrnament == Argb(0x732563EB) && Tone(ticksRing.Stroke) == lightTicks && lightTicks == Argb(0x663B82F6),
                    "Switching back must restore the day colours of the corner marks and ticks.");
            }
            // Stopped: dim ticks, no sweep.
            Check(((UIElement)window.FindName("BezelTicks")).Opacity == 0.35 && ((UIElement)window.FindName("BezelMajor")).Opacity == 0.35 && ((UIElement)window.FindName("BezelSweep")).Opacity == 0,
                "A stopped service must leave the bezel dim and unlit.");
            {
                // A shown window plays the sweep once per start: full strength while it lights, from no tick; a stop cancels it.
                var applyBezel = typeof(MainWindow).GetMethod("ApplyBezel", flags)!;
                var sweepTicks = (DependencyProperty)typeof(MainWindow).GetField("SweepTicksProperty", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                bool Sweeping() => (bool)typeof(MainWindow).GetField("sweeping", flags)!.GetValue(window)!;
                var sweepRing = (UIElement)window.FindName("BezelSweep");
                applyBezel.Invoke(window, new object[] { ServiceVisual.Starting, true });
                Check(Sweeping() && sweepRing.Opacity == 1 && window.HasAnimatedProperties && (int)window.GetValue(sweepTicks) == 0, "Starting in a shown window must begin the clockwise sweep from an unlit bezel.");
                // Ease.Standard, so the hand can be seen going round: under a fifth lit after 80 ms, most of the ring by 400 ms.
                var sweepCurve = (System.Windows.Media.Animation.Int32Animation)typeof(MainWindow).GetMethod("SweepAnimation", flags)!.Invoke(window, null)!;
                Check(ReferenceEquals(sweepCurve.EasingFunction, Application.Current.Resources["EaseFn.Standard"]) && sweepCurve.Duration.TimeSpan.TotalMilliseconds == 800
                    && sweepCurve.From == 0 && sweepCurve.To == 60 && sweepCurve.EasingFunction.Ease(0.1) < 0.2 && sweepCurve.EasingFunction.Ease(0.5) > 0.8,
                    "The sweep must light the 60 ticks over 800 ms on Ease.Standard, visibly rather than in a flash.");
                applyBezel.Invoke(window, new object[] { ServiceVisual.Running, true });
                Check(Sweeping() && sweepRing.Opacity == 1, "Reaching running mid-sweep must let the sweep finish.");
                applyBezel.Invoke(window, new object[] { ServiceVisual.Stopping, true });
                Check(!Sweeping() && !window.HasAnimatedProperties && sweepRing.HasAnimatedProperties, "Stopping must end the sweep and fade the lit ticks out.");
                applyBezel.Invoke(window, new object[] { ServiceVisual.Stopped, false });
                Check(sweepRing.Opacity == 0 && !sweepRing.HasAnimatedProperties, "A stopped bezel must come to rest unlit.");
            }
            {
                var coreOrb = (Button)window.FindName("CoreOrb");
                // Orbits (v3 §5.2): three tilted ellipses about the orb's centre; the middle one is the v2 dashed ring.
                foreach (string name in new[] { "OrbitOuter", "OrbitMid", "OrbitInner", "SatelliteLayer" })
                {
                    var element = (UIElement)window.FindName(name);
                    Check(element != null && !element.IsHitTestVisible && System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(element) == null,
                        $"{name} must be decoration: not hit-testable and outside UI Automation.");
                }
                RotateTransform TurnOf(string name) => (RotateTransform)((UIElement)window.FindName(name)).RenderTransform;
                var coreRing = (System.Windows.Shapes.Ellipse)window.FindName("CoreRing");
                Check(coreRing.Parent == window.FindName("OrbitMid") && coreRing.Width == 128 && coreRing.Height == 60 && coreRing.StrokeDashArray.SequenceEqual(new[] { 4.0, 3.0 }),
                    "The core ring must become the dashed 128 × 60 middle orbit.");
                foreach (var (name, width, height, tilt, line, thickness) in new[] { ("OrbitOuter", 140.0, 44.0, -24.0, "OrbitOuterLine", 1.0), ("OrbitMid", 128.0, 60.0, 38.0, "CoreRing", 1.0), ("OrbitInner", 116.0, 24.0, 90.0, "OrbitInnerLine", 0.8) })
                {
                    var orbit = (FrameworkElement)window.FindName(name);
                    var path = (System.Windows.Shapes.Shape)window.FindName(line);
                    Check(orbit.Width == width && orbit.Height == height && Canvas.GetLeft(orbit) + width / 2 == 90 && Canvas.GetTop(orbit) + height / 2 == 100 && orbit.RenderTransformOrigin == new Point(0.5, 0.5)
                        && TurnOf(name).Angle == tilt && path.Width == width && path.Height == height && path.StrokeThickness == thickness,
                        $"{name} must be a {width} × {height} ellipse about the orb's centre, resting at {tilt}°.");
                }
                Check(((UIElement)window.FindName("OrbitOuter")).Opacity == 0.35 && ((UIElement)window.FindName("OrbitInner")).Opacity == 0.35 && ((UIElement)window.FindName("SatelliteLayer")).Opacity == 0.45
                    && ((System.Windows.Shapes.Shape)window.FindName("OrbitOuterLine")).Stroke == Application.Current.Resources["EpOrbit"] && ((System.Windows.Shapes.Shape)window.FindName("OrbitInnerLine")).Stroke == Application.Current.Resources["EpOrbitSoft"],
                    "A stopped service must leave the outer and inner orbits faint and the satellites dim.");
                // Loops: outer 140 s, middle 60 s (6 s while booting), inner 24 s the other way.
                (double Seconds, double By, int? Fps, UIElement Target) Spin(string field)
                {
                    var loop = (MotionLoop)typeof(MainWindow).GetField(field, flags)!.GetValue(window)!;
                    var board = (System.Windows.Media.Animation.Storyboard)typeof(MotionLoop).GetField("storyboard", flags)!.GetValue(loop)!;
                    var turn = (System.Windows.Media.Animation.DoubleAnimation)board.Children[0];
                    return (turn.Duration.TimeSpan.TotalSeconds, turn.By!.Value, loop.FrameRate, (UIElement)System.Windows.Media.Animation.Storyboard.GetTarget(turn));
                }
                Check(Spin("orbitOuterLoop") == (140, 360, 15, (UIElement)window.FindName("OrbitOuter")) && Spin("spinLoop") == (60, 360, 15, (UIElement)window.FindName("OrbitMid"))
                    && Spin("spinFastLoop") == (6, 360, 30, (UIElement)window.FindName("OrbitMid")) && Spin("orbitInnerLoop") == (24, -360, 20, (UIElement)window.FindName("OrbitInner")),
                    "The orbits must turn once in 140, 60 (6 while booting) and 24 seconds, the inner one the other way.");
                // A stopping orbit goes back to its tilt the shorter way round.
                var settle = typeof(MainWindow).GetMethod("Settle", flags)!;
                double SettleStart(double from, double rest) => (double)typeof(MainWindow).GetMethod("SettleStart", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { from, rest })!;
                settle.Invoke(window, new object[] { window.FindName("OrbitOuter"), 300.0, true });
                bool settling = TurnOf("OrbitOuter").HasAnimatedProperties;
                settle.Invoke(window, new object[] { window.FindName("OrbitOuter"), 100.0, false });
                Check(settling && TurnOf("OrbitOuter").Angle == -24 && !TurnOf("OrbitOuter").HasAnimatedProperties
                    && SettleStart(300, -24) == -60 && SettleStart(100, -24) == 100 && SettleStart(-24 + 3 * 360 + 10, -24) == -14 && SettleStart(90 - 1000, 90) == 170,
                    "A stopping orbit must settle back to its tilt the shorter way round when shown, and jump there unseen.");
                // Stopping → stopped: the orbits stopped turning one state earlier, so a settle under way must run on rather
                // than restart from a standstill; with nobody watching it ends at once. (The test clock does not tick, so an
                // orbit always reads as resting and a needless Settle would show up as the animation being cleared.)
                {
                    var applyOrbits = typeof(MainWindow).GetMethod("ApplyOrbits", flags)!;
                    var applyCore = typeof(MainWindow).GetMethod("ApplyCoreVisual", flags)!;
                    System.Windows.Media.Animation.DoubleAnimation UnderWay() => new(-60, -24, TimeSpan.FromSeconds(10));
                    TurnOf("OrbitOuter").BeginAnimation(RotateTransform.AngleProperty, UnderWay());
                    TurnOf("OrbitMid").BeginAnimation(RotateTransform.AngleProperty, UnderWay());
                    applyOrbits.Invoke(window, new object[] { ServiceVisual.Stopped, true });
                    applyCore.Invoke(window, new object[] { ServiceVisual.Stopped, true });
                    bool runOn = TurnOf("OrbitOuter").HasAnimatedProperties && TurnOf("OrbitMid").HasAnimatedProperties;
                    applyCore.Invoke(window, new object[] { ServiceVisual.Stopped, false });
                    Check(runOn && !TurnOf("OrbitOuter").HasAnimatedProperties && !TurnOf("OrbitMid").HasAnimatedProperties && TurnOf("OrbitOuter").Angle == -24 && TurnOf("OrbitMid").Angle == 38,
                        "A settle under way must run on when the stop completes, and end at the tilt at once when nobody watches.");
                }

                // Satellites (v3 §5.3): six, one per channel, seated by the default order; the active one larger.
                var layer = (Canvas)window.FindName("SatelliteLayer");
                var satellites = Descendants(layer).OfType<Grid>().Where(g => g.Tag is string).ToDictionary(g => (string)g.Tag);
                System.Windows.Shapes.Ellipse Body(string provider) => (System.Windows.Shapes.Ellipse)satellites[provider].Children[1];
                System.Windows.Shapes.Ellipse Halo(string provider) => (System.Windows.Shapes.Ellipse)satellites[provider].Children[0];
                Check(satellites.Count == 6 && satellites.Keys.OrderBy(k => k).SequenceEqual(Providers.DefaultOrder.OrderBy(k => k)), "The satellite layer must hold exactly one satellite per channel.");
                Check(satellites[Providers.DeepSeek].Parent == window.FindName("SatelliteOuter") && satellites[Providers.CodeBuddy].Parent == window.FindName("SatelliteOuter")
                    && satellites[Providers.Grok].Parent == window.FindName("SatelliteMid") && satellites[Providers.WorkBuddy].Parent == window.FindName("SatelliteMid")
                    && satellites[Providers.Qingyan].Parent == window.FindName("SatelliteInner") && satellites[Providers.DeepAi].Parent == window.FindName("SatelliteInner")
                    && new[] { "Outer", "Mid", "Inner" }.All(o => ReferenceEquals(((UIElement)window.FindName("Satellite" + o)).RenderTransform, ((UIElement)window.FindName("Orbit" + o)).RenderTransform)),
                    "Satellites must ride their orbits: DeepSeek and CodeBuddy the outer, Grok and WorkBuddy the middle, 清言 and DeepAI Code the inner.");
                Point Centre(string provider) => satellites[provider].TranslatePoint(new Point(9, 9), (UIElement)coreOrb.Parent);
                double Reach(string provider) { var p = Centre(provider); return Math.Sqrt((p.X - 90) * (p.X - 90) + (p.Y - 100) * (p.Y - 100)); }
                Check(Math.Abs(Reach(Providers.DeepSeek) - 70) < 0.05 && Math.Abs(Reach(Providers.Grok) - 30) < 0.05 && Math.Abs(Reach(Providers.Qingyan) - 58) < 0.05,
                    $"Satellites must sit at the ends of the outer and inner long axes and of the middle short axis (read {Reach(Providers.DeepSeek):0.00}, {Reach(Providers.Grok):0.00}, {Reach(Providers.Qingyan):0.00}; DeepSeek at {Centre(Providers.DeepSeek)}).");
                var active = ((Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!).Provider;
                Check(Body(active).Width == 9 && Body(active).Fill == Chip(active) && satellites.Keys.Where(p => p != active).All(p => Body(p).Width == 6)
                    && Body(Providers.DeepSeek).Fill == Chip(Providers.DeepSeek)
                    && Body(Providers.Grok).Fill == Brushes.Transparent && Body(Providers.Grok).Stroke == Chip(Providers.Grok) && Body(Providers.Grok).StrokeThickness == 1.2
                    && satellites.Keys.All(p => Halo(p).Opacity == 0),
                    "Satellites must take their channel's colour, be hollow without accounts, enlarge the active channel and show no halo while stopped.");
                // Switching the channel moves the enlargement at once.
                var settingsField = typeof(MainWindow).GetField("settings", flags)!;
                var before = (Settings)settingsField.GetValue(window)!;
                var switched = before.Clone();
                switched.Provider = Providers.DeepSeek;
                settingsField.SetValue(window, switched);
                foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
                Check(Body(Providers.DeepSeek).Width == 9 && Body(Providers.DeepSeek).Fill == Chip(Providers.DeepSeek) && Body(active).Width == 6,
                    "Switching the channel must enlarge the new channel's satellite in its colour.");
                settingsField.SetValue(window, before);
                foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
                // The middle satellites lie over the orb: shown in front of it (lower half), hidden behind it (upper half).
                var mid = TurnOf("OrbitMid");
                Check(satellites[Providers.Grok].Opacity == 1 && satellites[Providers.WorkBuddy].Opacity == 0 && satellites[Providers.DeepSeek].Opacity == 1,
                    "At rest the lower middle satellite must show and the upper one hide behind the orb.");
                mid.Angle = 218;
                bool swapped = satellites[Providers.Grok].Opacity == 0 && satellites[Providers.WorkBuddy].Opacity == 1;
                mid.Angle = -90;
                bool onEquator = Math.Abs(satellites[Providers.Grok].Opacity - 0.5) < 1e-9;
                mid.Angle = 38;
                Check(swapped && onEquator && satellites[Providers.Grok].Opacity == 1, "Middle satellites must hide while behind the orb and fade across its equator.");
                // The orb keeps its click and long press, also where a satellite crosses it.
                var plate = (Canvas)coreOrb.Parent;
                root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
                // The window is never shown here, so InputHitTest has nothing to go on: probe the visual tree as input does,
                // passing over whatever does not take the pointer.
                DependencyObject? HitAt(Point point)
                {
                    DependencyObject? hit = null;
                    VisualTreeHelper.HitTest(plate, d => d is UIElement { IsHitTestVisible: false } ? HitTestFilterBehavior.ContinueSkipSelfAndChildren : HitTestFilterBehavior.Continue,
                        r => { hit = r.VisualHit; return HitTestResultBehavior.Stop; }, new PointHitTestParameters(point));
                    return hit;
                }
                var atCentre = HitAt(new Point(90, 100));
                var atSatellite = HitAt(Centre(Providers.Grok));
                // The probe does lie on the satellite: with the orb's button out of the way, it finds the satellite only
                // once the layer takes the pointer.
                coreOrb.IsHitTestVisible = false;
                bool layerPassesThrough = HitAt(Centre(Providers.Grok)) is not DependencyObject passed || !satellites[Providers.Grok].IsAncestorOf(passed);
                layer.IsHitTestVisible = true;
                bool probeFindsSatellite = layerPassesThrough && HitAt(Centre(Providers.Grok)) is DependencyObject probed && satellites[Providers.Grok].IsAncestorOf(probed);
                layer.IsHitTestVisible = false;
                coreOrb.IsHitTestVisible = true;                Check(probeFindsSatellite && Reach(Providers.Grok) < 50 && atCentre != null && coreOrb.IsAncestorOf(atCentre) && atSatellite != null && coreOrb.IsAncestorOf(atSatellite),
                    "Clicks and long presses on the orb must reach CoreOrb, also where a satellite passes over it.");
            }

            // TrackedText lays out whole characters and lays them out again when the monitor's scale changes.
            var tracked = new TrackedText { Text = "\U0001F600A", FontSize = 12 };
            var layout = typeof(TrackedText).GetMethod("Layout", flags)!;
            Check(((System.Collections.IEnumerable)layout.Invoke(tracked, new object[] { Brushes.Black })!).Cast<object>().Count() == 2, "Letter spacing must never split a surrogate pair.");
            tracked.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            typeof(TrackedText).GetMethod("OnDpiChanged", flags)!.Invoke(tracked, new object[] { new DpiScale(1, 1), new DpiScale(1.5, 1.5) });
            Check(!tracked.IsMeasureValid, "A DPI change must measure tracked text again.");

            // A failed automatic start turns the orb rose; the status bar carries the reason in the error colour.
            typeof(MainWindow).GetField("startFailure", flags)!.SetValue(window, "fixture failure");
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
            Check(((TrackedText)window.FindName("CoreStateLabel")).Text == "CORE · FAULT" && ((UIElement)window.FindName("OrbFault")).Opacity == 1 && ((UIElement)window.FindName("OrbOff")).Opacity == 0
                && ((SolidColorBrush)((TextBlock)window.FindName("ServiceDetail")).Foreground).Color == ((SolidColorBrush)Application.Current.Resources["EpErrText"]!).Color
                && System.Windows.Automation.AutomationProperties.GetName((Button)window.FindName("CoreOrb")).Contains("启动") && ((TextBlock)window.FindName("StartCaption")).Text == "重新启动"
                && providerList.Items.Cast<ProviderChannelItem>().Single(i => i.IsActive) is { IsFault: true, Subtitle: "启动未成功 · 原因见状态栏" }, "A failed start must show the fault orb, mark the active row and offer a restart.");
            Check(((System.Windows.Shapes.Shape)window.FindName("BezelTicks")).Stroke == Application.Current.Resources["EpErrDot"] && ((System.Windows.Shapes.Shape)window.FindName("BezelMajor")).Stroke == Application.Current.Resources["EpErrDot"]
                && ((UIElement)window.FindName("BezelTicks")).Opacity == 0.5 && ((UIElement)window.FindName("BezelSweep")).Opacity == 0,
                "A failed start must turn the bezel ticks rose at half strength.");
            {
                var errorActive = ((ProviderChannelItem)providerList.Items.Cast<ProviderChannelItem>().Single(i => i.IsActive)).Provider;
                var errorHalo = (System.Windows.Shapes.Ellipse)Descendants((DependencyObject)window.FindName("SatelliteLayer")).OfType<Grid>().Single(g => (string?)g.Tag == errorActive).Children[0];
                Check(((System.Windows.Shapes.Shape)window.FindName("OrbitOuterLine")).Stroke == Application.Current.Resources["EpErrDot"] && ((System.Windows.Shapes.Shape)window.FindName("OrbitInnerLine")).Stroke == Application.Current.Resources["EpErrDot"]
                    && ((UIElement)window.FindName("OrbitOuter")).Opacity == 0.5 && ((RotateTransform)((UIElement)window.FindName("OrbitOuter")).RenderTransform).Angle == -24
                    && errorHalo.Stroke == Application.Current.Resources["EpErrDot"] && errorHalo.Opacity == 0.6,
                    "A failed start must hold the orbits still in rose and ring the active channel's satellite in rose.");
            }
            typeof(MainWindow).GetField("startFailure", flags)!.SetValue(window, null);
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
            Check(((TrackedText)window.FindName("CoreStateLabel")).Text == "CORE · OFFLINE" && ((UIElement)window.FindName("OrbFault")).Opacity == 0 && ((UIElement)window.FindName("OrbOff")).Opacity == 1, "Clearing the failure must return the orb to its stopped look.");
            Check(((TextBlock)window.FindName("StatusEndpoint")).Text == $"127.0.0.1:{fixture.Port}", "The status bar must show the local address with its port.");
        }
        {
            // Channel rows (§5.3): numbered by position, chip colour by channel, dashed without accounts, state on the active row.
            pages.SelectedIndex = 0;
            void Layout() { root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout(); }
            Layout();
            var settingsField = typeof(MainWindow).GetField("settings", flags)!;
            var rows = providerList.Items.Cast<ProviderChannelItem>().ToArray();
            Check(rows.Select(r => r.Number).SequenceEqual(new[] { "01", "02", "03", "04", "05", "06" }) && rows[1].IsActive && rows[1].Subtitle == "已选中 · 启动后使用此通道"
                && rows[0].HasAccounts && rows[0].Subtitle == "邮箱 / 手机号 + 密码" && !rows[2].HasAccounts && rows[2].Subtitle == "xAI 官方页 PKCE 登录 · 尚无账号",
                "Rows must number by position, mark channels without accounts and describe the active one.");
            Check(((TrackedText)window.FindName("ChannelTag")).Text == "CHANNEL 02 /06" && ((TextBlock)window.FindName("ChannelListHint")).Text == "单击选择 · 拖动排序"
                && ((TextBlock)window.FindName("ChannelBadgeText")).Text == "当前服务通道", "The detail tag must give the active row's place and the list must offer selecting and sorting.");
            var qingyanChip = rows[1].ChipBrush;

            // Dragging by the handle: the row follows the pointer, the rows it passes make room, and the drop saves the order.
            using var orderScope = new TempDataScope();
            typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, true);
            try
            {
                var containers = Enumerable.Range(0, 6).Select(i => (FrameworkElement)providerList.ItemContainerGenerator.ContainerFromIndex(i)).ToArray();
                double pitch = containers[0].ActualHeight + containers[0].Margin.Bottom;
                Check(pitch == 54, "Channel rows must be 48 high and 6 apart.");
                typeof(MainWindow).GetMethod("StartChannelDrag", flags)!.Invoke(window, new object[] { rows[1] });
                typeof(MainWindow).GetMethod("DragChannelBy", flags)!.Invoke(window, new object[] { pitch * 3 });
                double ShiftOf(int i) => ((TranslateTransform)containers[i].RenderTransform).Y;
                Check(ShiftOf(1) == pitch * 3 && containers[1].Opacity == 0.45 && ShiftOf(2) == -pitch && ShiftOf(4) == -pitch && ShiftOf(5) == 0 && ShiftOf(0) == 0,
                    "Dragging must carry the row with the pointer and slide only the rows it passes.");
                typeof(MainWindow).GetMethod("EndChannelDrag", flags)!.Invoke(window, new object[] { true });
                var storage = typeof(MainWindow).Assembly.GetType("EveProxy.PrivateStorage")!;
                string[] dropped = [Providers.DeepSeek, Providers.Grok, Providers.CodeBuddy, Providers.WorkBuddy, Providers.Qingyan, Providers.DeepAi];
                var after = (Settings)settingsField.GetValue(window)!;
                var moved = providerList.Items.Cast<ProviderChannelItem>().ToArray();
                Check(after.ProviderOrder.SequenceEqual(dropped) && ((Settings)storage.GetMethod("Load")!.Invoke(null, null)!).ProviderOrder.SequenceEqual(dropped)
                    && after.Provider == Providers.Qingyan && moved.Select(r => r.Provider).SequenceEqual(dropped) && moved[4].Number == "05" && ReferenceEquals(moved[4].ChipBrush, qingyanChip)
                    && providerList.SelectedIndex == 4 && ((TrackedText)window.FindName("ChannelTag")).Text == "CHANNEL 05 /06",
                    "Dropping must save the order, renumber the rows, keep each chip's colour with its channel and keep the active channel.");
                Check(containers.All(c => !(c.RenderTransform is TranslateTransform { Y: not 0 })), "Dropping must clear the drag offsets.");
                {
                    // Satellites keep their seats whatever the list order: the colour and the place follow the channel.
                    var seated = Descendants((DependencyObject)window.FindName("SatelliteLayer")).OfType<Grid>().Where(g => g.Tag is string).ToDictionary(g => (string)g.Tag, g => ((FrameworkElement)g.Parent).Name);
                    Check(seated[Providers.Qingyan] == "SatelliteInner" && seated[Providers.Grok] == "SatelliteMid" && seated[Providers.DeepSeek] == "SatelliteOuter" && seated[Providers.DeepAi] == "SatelliteInner"
                        && ((System.Windows.Shapes.Ellipse)Descendants((DependencyObject)window.FindName("SatelliteLayer")).OfType<Grid>().Single(g => (string?)g.Tag == Providers.Qingyan).Children[1]).Width == 9,
                        "Reordering the list must not move any satellite.");
                }
                // Esc cancels a drag wherever the focus is: the rows go back and nothing is saved.
                var beforeEsc = ((Settings)settingsField.GetValue(window)!).ProviderOrder.ToArray();
                Layout();
                var rebuilt = Enumerable.Range(0, 6).Select(i => (FrameworkElement)providerList.ItemContainerGenerator.ContainerFromIndex(i)).ToArray();
                typeof(MainWindow).GetMethod("StartChannelDrag", flags)!.Invoke(window, new object[] { providerList.Items.Cast<ProviderChannelItem>().First() });
                typeof(MainWindow).GetMethod("DragChannelBy", flags)!.Invoke(window, new object[] { pitch * 2 });
                bool dragHeld = typeof(MainWindow).GetField("dragItem", flags)!.GetValue(window) != null;
                using (var keySource = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("UiChecks keys")))
                    window.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, keySource, 0, System.Windows.Input.Key.Escape) { RoutedEvent = UIElement.PreviewKeyDownEvent });
                Check(dragHeld && typeof(MainWindow).GetField("dragItem", flags)!.GetValue(window) == null && ((Settings)settingsField.GetValue(window)!).ProviderOrder.SequenceEqual(beforeEsc)
                    && rebuilt.All(c => c != null && !(c.RenderTransform is TranslateTransform { Y: not 0 }) && c.Opacity == 1), "Esc must cancel a drag without saving.");
                // Alt+↑ moves the focused row one place up.
                typeof(MainWindow).GetMethod("MoveChannelBy", flags)!.Invoke(window, new object[] { moved[4], -1 });
                Check(((Settings)settingsField.GetValue(window)!).ProviderOrder.SequenceEqual(new[] { Providers.DeepSeek, Providers.Grok, Providers.CodeBuddy, Providers.Qingyan, Providers.WorkBuddy, Providers.DeepAi }),
                    "Alt+↑ must move the row one place up and save.");
                typeof(MainWindow).GetMethod("MoveChannelBy", flags)!.Invoke(window, new object[] { providerList.Items.Cast<ProviderChannelItem>().First(), -1 });
                Check(((Settings)settingsField.GetValue(window)!).ProviderOrder[0] == Providers.DeepSeek, "The first row must not move further up.");
            }
            finally { typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, false); }
            settingsField.SetValue(window, fixture);
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            Layout();

            // Account cards (§3): masked identity over credential and state; the account name only on hover; no secret anywhere.
            var accountList = (ListBox)window.FindName("AccountList");
            var cardTexts = Descendants(accountList).OfType<TextBlock>().Where(Shown).Select(t => t.Text).ToArray();
            Check(cardTexts.Any(t => t.StartsWith("token ••••", StringComparison.Ordinal) && t.Length == "token ••••".Length + 4) && cardTexts.Contains("refresh_token 已加密保存 · 已启用")
                && !cardTexts.Contains("清言 fixture") && !cardTexts.Any(t => t.Contains("fixture-only", StringComparison.Ordinal))
                && Descendants(accountList).OfType<DockPanel>().Any(d => d.ToolTip as string == "清言 fixture" && d.Background == Brushes.Transparent),
                "Account cards must show a masked identity and keep the name for the tooltip, over the whole card.");
            Check(AccountDisplay.MaskedIdentity(new Account { Login = "e2e.user@example.test" }) == "e2•••@example.test"
                && AccountDisplay.CardSubtitle(new Account { Login = "e2e.user@example.test", Enabled = false }) == "独立 device_id · 已停用", "DeepSeek cards must mask the login and name the device_id credential.");
            // CodeBuddy / WorkBuddy pool rows: 可用 / 冷却到 HH:MM（模型） / 受限需申诉.
            var restrictedBuddy = new Account { Provider = Providers.WorkBuddy, RefreshToken = "fixture-buddy-restricted-0000", Enabled = false, BuddyRestricted = true };
            var pooledBuddy = new Account { Provider = Providers.WorkBuddy, RefreshToken = "fixture-buddy-pooled-00000000", Enabled = true };
            var coolUntil = DateTimeOffset.Now.AddMinutes(20);
            var cooling = new EveProxy.Gateway.BuddyAccountStatus(pooledBuddy.Id, EveProxy.Gateway.BuddyAccountState.Cooling, [new EveProxy.Gateway.BuddyCooldown("glm-5.3", coolUntil), new EveProxy.Gateway.BuddyCooldown("hy4-preview", coolUntil.AddMinutes(5))]);
            Check(AccountDisplay.CardSubtitle(restrictedBuddy).EndsWith(" · 受限需申诉", StringComparison.Ordinal) && AccountDisplay.CardSubtitle(pooledBuddy).EndsWith(" · 已启用", StringComparison.Ordinal),
                "A restricted Buddy account must read 受限需申诉, and a stopped pool account its usual state.");
            Check(AccountDisplay.PoolStateText(cooling, null) == $"冷却到 {EveProxy.Gateway.BuddyGateway.FormatLocal(coolUntil)}（glm-5.3 等 2 个模型）"
                && AccountDisplay.PoolStateText(cooling with { State = EveProxy.Gateway.BuddyAccountState.Available, Cooldowns = [] }, null) == "可用"
                && AccountDisplay.PoolStateText(cooling with { State = EveProxy.Gateway.BuddyAccountState.Available, Cooldowns = [] }, coolUntil).StartsWith("号池暂停到 ", StringComparison.Ordinal),
                "Pool row states must show 可用, the soonest cooldown with its model, or the pool pause.");
            AccountDisplay.PoolStates[pooledBuddy.Id] = AccountDisplay.PoolStateText(cooling, null);
            Check(AccountDisplay.CardSubtitle(pooledBuddy).Contains("冷却到 ", StringComparison.Ordinal), "A running pool account must show its live state on the card.");
            AccountDisplay.PoolStates.Clear();
            var secretAccounts = new[]
            {
                new Account { Provider = Providers.DeepSeek, Login = "13800006223", Password = "fixture-secret-password", DeviceId = "fixture-secret-device" },
                new Account { Provider = Providers.Qingyan, RefreshToken = "fixture-secret-qingyan-token" },
                new Account { Provider = Providers.Grok, AccessToken = "fixture-secret-grok-access", RefreshToken = "fixture-secret-grok-refresh" },
                new Account { Provider = Providers.CodeBuddy, AccessToken = "fixture-secret-buddy-access", RefreshToken = "fixture-secret-buddy-refresh", BuddyUserId = "fixture-user-123456" },
                new Account { Provider = Providers.DeepAi, AccessToken = "fixture-secret-deepai-key-0000" }
            };
            Check(secretAccounts.All(a => !(AccountDisplay.MaskedIdentity(a) + AccountDisplay.CardSubtitle(a)).Contains("secret", StringComparison.Ordinal))
                && AccountDisplay.MaskedIdentity(secretAccounts[1]) != AccountDisplay.MaskedIdentity(new Account { Provider = Providers.Qingyan, RefreshToken = "fixture-secret-qingyan-other" }),
                "Card identities must never contain a secret, yet tell token-only accounts apart.");

            // A channel without accounts shows the dashed empty card that names its sign-in method.
            fixture.Provider = Providers.WorkBuddy;
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount", "UpdateEmptyAccountsVisibility" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            Check(((FrameworkElement)window.FindName("EmptyAccountsPanel")).Visibility == Visibility.Visible && ((TextBlock)window.FindName("EmptyAccountsText")).Text.Contains("Google 账号"),
                "An empty channel must say how its accounts sign in.");
            fixture.Provider = Providers.Qingyan;
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount", "UpdateEmptyAccountsVisibility" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        }
        Check(((CheckBox)window.FindName("QingyanThinkingBox")).IsChecked == false && ((CheckBox)window.FindName("QingyanReuseBox")).IsChecked == false, "Qingyan thinking and conversation reuse must default to off.");
        fixture.QingyanReuseConversation = true;
        typeof(MainWindow).GetMethod("LoadSettings", flags)!.Invoke(window, null);
        Check(((CheckBox)window.FindName("QingyanReuseBox")).IsChecked == true && ((CheckBox)window.FindName("QingyanThinkingBox")).IsChecked == false, "Saved Qingyan options must load into their own switches.");
        fixture.QingyanReuseConversation = false;
        Check(((FrameworkElement)window.FindName("DeepSeekCredentials")).Visibility == Visibility.Collapsed && ((FrameworkElement)window.FindName("QingyanCredentials")).Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("QingyanOptionsPanel")).Visibility == Visibility.Visible, "Qingyan must show token input and channel toggles instead of DeepSeek passwords.");
        var accounts = (ListBox)window.FindName("AccountList");
        Check(accounts.Items.Count == 1 && ReferenceEquals(accounts.Items[0], fixture.Accounts[1]), "Account management must filter by platform without exposing the token.");
        accounts.SelectedIndex = 0;
        Check((int)typeof(MainWindow).GetField("editing", flags)!.GetValue(window)! == 1 && ((PasswordBox)window.FindName("AccountToken")).Password.Length == 0 && ((FrameworkElement)window.FindName("AccountEditorCard")).Visibility == Visibility.Visible, "Editing a filtered account must open the inline editor and keep the saved token hidden.");
        typeof(MainWindow).GetMethod("CloseEditor_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
        Check(((FrameworkElement)window.FindName("AccountEditorCard")).Visibility == Visibility.Collapsed, "Closing the inline account editor must collapse the form.");
        fixture.Provider = Providers.DeepSeek;
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        Check(accounts.Items.Count == 1 && ReferenceEquals(accounts.Items[0], fixture.Accounts[0]) && fixture.Accounts[1].RefreshToken == "fixture-only-refresh-token", "Switching back must preserve both platforms' accounts.");
        fixture.Provider = Providers.Grok;
        fixture.Accounts.Add(new Account { Provider = Providers.Grok, Name = "Grok fixture", AccessToken = "fixture-access-only", RefreshToken = "fixture-refresh-only" });
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        Check(providerList.SelectedIndex == 2 && ((FrameworkElement)window.FindName("GrokCredentials")).Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("QingyanCredentials")).Visibility == Visibility.Collapsed && ((FrameworkElement)window.FindName("DeepSeekCredentials")).Visibility == Visibility.Collapsed, "Grok must show browser login controls without password or token inputs.");
        Check(((ComboBox)window.FindName("GrokModelBox")).Items.Count > 1 && ((ComboBox)window.FindName("GrokModelBox")).SelectedItem as string == "grok-build", "Grok model presets must be selectable with the saved default selected.");
        Check(accounts.Items.Count == 1 && !accounts.Items[0].ToString()!.Contains("fixture-refresh") && !AccountDisplay.SafeMetadata((Account)accounts.Items[0]!).Contains("fixture-refresh"), "The Grok account list must filter correctly and not reveal credentials.");
        using (var signingIn = new CancellationTokenSource())
        {
            typeof(MainWindow).GetField("grokLoginCancellation", flags)!.SetValue(window, signingIn);
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
            Check(!((Button)window.FindName("StartButton")).IsEnabled && !providerList.IsEnabled && ((Button)window.FindName("CancelGrokLoginButton")).IsEnabled && !((Button)window.FindName("SaveAccountButton")).IsEnabled, "Login must be cancellable while service start, provider changes and competing saves are disabled.");
            Check(((FrameworkElement)window.FindName("GrokCodePanel")).Visibility == Visibility.Visible && !((PasswordBox)window.FindName("GrokAuthorizationCode")).IsEnabled && !((Button)window.FindName("SubmitGrokCodeButton")).IsEnabled, "Manual code controls must wait for a live OAuth attempt before accepting a code.");
            typeof(MainWindow).GetField("grokLoginCancellation", flags)!.SetValue(window, null);
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
            Check(((FrameworkElement)window.FindName("GrokCodePanel")).Visibility == Visibility.Collapsed && !((Button)window.FindName("SubmitGrokCodeButton")).IsEnabled, "Manual code entry must be hidden and disabled outside a login attempt.");
        }
        foreach (var region in new[] { (Provider: Providers.CodeBuddy, Index: 3), (Provider: Providers.WorkBuddy, Index: 4) })
        {
            fixture.Provider = region.Provider;
            fixture.Accounts.Add(new Account { Provider = region.Provider, Name = region.Provider + " fixture", AccessToken = "fixture-buddy-access-only", RefreshToken = "fixture-buddy-refresh-only", BuddyUserId = "fixture-buddy-user" });
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            Check(providerList.SelectedIndex == region.Index && ((FrameworkElement)window.FindName("BuddyCredentials")).Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("BuddyModelPanel")).Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("GrokCredentials")).Visibility == Visibility.Collapsed && ((FrameworkElement)window.FindName("DeepSeekCredentials")).Visibility == Visibility.Collapsed, "Both Buddy regions must show browser authorization and dynamic model controls without password inputs.");
            Check(((ComboBox)window.FindName("BuddyModelBox")).IsEditable && ((ComboBox)window.FindName("BuddyModelBox")).Text == "deepseek-v4.1-flash" && accounts.Items.Count == 1 && !accounts.Items[0].ToString()!.Contains("fixture-buddy") && !AccountDisplay.SafeMetadata((Account)accounts.Items[0]!).Contains("fixture-buddy"), "Buddy account filtering must hide authorization values and retain an editable default model.");
            Check(((TextBlock)window.FindName("BuddyLoginHelp")).Text.Contains(region.Provider == Providers.CodeBuddy ? "手机号" : "Google"), "Each Buddy region must explain its actual login method.");
        }
        using (var buddyOperation = new CancellationTokenSource())
        {
            typeof(MainWindow).GetField("buddyOperationCancellation", flags)!.SetValue(window, buddyOperation);
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
            Check(!((Button)window.FindName("StartButton")).IsEnabled && !providerList.IsEnabled && !((Button)window.FindName("SaveAccountButton")).IsEnabled && !((Button)window.FindName("RefreshBuddyModelsButton")).IsEnabled && ((Button)window.FindName("CancelBuddyLoginButton")).IsEnabled, "Buddy login and queries must block competing mutations while keeping cancellation available.");
            Check(((FrameworkElement)window.FindName("GrokCodePanel")).Visibility == Visibility.Collapsed && ((Button)window.FindName("CancelBuddyOperationButton")).Visibility == Visibility.Visible, "Buddy operations must not expose unrelated Grok code entry and must offer cancellation in the model panel.");
            typeof(MainWindow).GetMethod("CancelBuddyLogin_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
            Check(buddyOperation.IsCancellationRequested, "The Buddy cancel action must cancel the active operation.");
            typeof(MainWindow).GetField("buddyOperationCancellation", flags)!.SetValue(window, null);
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
        }
        fixture.Provider = Providers.DeepAi;
        var deepAiAccount = new Account { Provider = Providers.DeepAi, Name = "DeepAI fixture", AccessToken = "fixture-deepai-apikey-0123456789" };
        fixture.Accounts.Add(deepAiAccount);
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        Check(providerList.SelectedIndex == 5 && ((FrameworkElement)window.FindName("DeepAiCredentials")).Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("BuddyModelPanel")).Visibility == Visibility.Visible && ((FrameworkElement)window.FindName("BuddyCredentials")).Visibility == Visibility.Collapsed && ((FrameworkElement)window.FindName("DeepSeekCredentials")).Visibility == Visibility.Collapsed, "DeepAI Code must show its browser login / Api-Key controls and dynamic model panel.");
        Check(((TextBlock)window.FindName("BuddyModelsStatus")).Text.Contains("DeepAI Code"), "Cold-loading DeepAI Code must initialize BuddyModelsStatus with DeepAI wording rather than Buddy wording.");
        Check(((ComboBox)window.FindName("BuddyModelBox")).IsEditable && ((ComboBox)window.FindName("BuddyModelBox")).Text == "glm-5.3-flash" && accounts.Items.Count == 1 && !accounts.Items[0].ToString()!.Contains("fixture-deepai-apikey") && !AccountDisplay.SafeMetadata((Account)accounts.Items[0]!).Contains("fixture-deepai-apikey"), "DeepAI Code account filtering must hide Api-Key values and retain an editable default model.");
        accounts.SelectedIndex = 0;
        Check(((PasswordBox)window.FindName("DeepAiApiKeyBox")).Password.Length == 0 && ((TextBlock)window.FindName("DeepAiLoginStatus")).Text.Contains("已保存"), "Selecting a saved DeepAI Code account must keep its Api-Key hidden.");
        var modelCache = (Dictionary<string, ModelEntry[]>)typeof(MainWindow).GetField("buddyModels", flags)!.GetValue(window)!;
        modelCache[Providers.DeepAi + ":" + deepAiAccount.Id] = [new("glm-5.3-flash", ModelCost.Free), new("gpt-6.2-astra", ModelCost.Paid), new("plain", ModelCost.Unknown)];
        typeof(MainWindow).GetMethod("LoadSettings", flags)!.Invoke(window, null);
        var catalogBox = (ComboBox)window.FindName("BuddyModelBox"); var hidePaid = (CheckBox)window.FindName("HidePaidModelsBox");
        Check(hidePaid.IsChecked != true && catalogBox.Items.Cast<string>().SequenceEqual(new[] { "glm-5.3-flash", "gpt-6.2-astra", "plain" }) && catalogBox.Text == "glm-5.3-flash",
            "With the paid filter off, the cached catalog must list every model and keep the saved model.");
        Check(System.Windows.Automation.AutomationProperties.GetName(hidePaid) == "隐藏付费模型", "The paid filter switch must keep its accessible name.");
        var autoStart = (CheckBox)window.FindName("AutoStartBox");
        Check(System.Windows.Automation.AutomationProperties.GetName(autoStart) == "开机自动启动" && !autoStart.IsEnabled && autoStart.IsChecked != true
            && ((TextBlock)window.FindName("AutoStartStatus")).Text.Contains("EveProxy.exe", StringComparison.Ordinal),
            "A process other than the installed EveProxy.exe must not offer logon start, so checks never touch the real startup list.");
        // Drive the switch against a throwaway HKCU key the way a screen reader or automation tool does:
        // UI Automation's Toggle changes IsChecked without raising Click, and must still write the entry.
        string startupScratch = @"Software\EveProxy-uichecks-" + Guid.NewGuid().ToString("N");
        try
        {
            var registrationType = typeof(MainWindow).Assembly.GetType("EveProxy.StartupRegistration", true)!;
            var registration = Activator.CreateInstance(registrationType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                new object[] { Microsoft.Win32.Registry.CurrentUser, startupScratch + @"\Run", startupScratch + @"\Approved", StartupEntry.ValueName }, null)!;
            string fakeExe = Path.Combine(Path.GetTempPath(), "EveProxy-uichecks", "EveProxy.exe");
            typeof(MainWindow).GetField("startupRegistration", flags)!.SetValue(window, registration);
            typeof(MainWindow).GetField("startupExecutable", flags)!.SetValue(window, new Func<string?>(() => fakeExe));
            typeof(MainWindow).GetMethod("RefreshStartupState", flags)!.Invoke(window, null);
            var startupStatus = (TextBlock)window.FindName("AutoStartStatus");
            Check(autoStart.IsEnabled && autoStart.IsChecked == false && Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch) == null,
                "With no entry, the switch must be available and off, and reading it must create nothing.");
            var toggle = (System.Windows.Automation.Provider.IToggleProvider)new System.Windows.Automation.Peers.CheckBoxAutomationPeer(autoStart)
                .GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle)!;
            toggle.Toggle();
            using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch + @"\Run"))
                Check(run?.GetValue(StartupEntry.ValueName) as string == StartupEntry.Command(fakeExe) && autoStart.IsChecked == true && startupStatus.Text.StartsWith("已开启", StringComparison.Ordinal),
                    "Turning the switch on through UI Automation must write the entry and describe it as on.");
            toggle.Toggle();
            using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch + @"\Run"))
                Check(run?.GetValue(StartupEntry.ValueName) == null && autoStart.IsChecked == false, "Turning the switch off through UI Automation must remove the entry.");
            using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(startupScratch + @"\Run")) run.SetValue(StartupEntry.ValueName, StartupEntry.Command(fakeExe));
            using (var approved = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(startupScratch + @"\Approved")) approved.SetValue(StartupEntry.ValueName, new byte[] { 3, 0, 0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
            typeof(MainWindow).GetMethod("RefreshStartupState", flags)!.Invoke(window, null);
            using (var approved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch + @"\Approved"))
                Check(autoStart.IsChecked == false && startupStatus.Text.Contains("禁用", StringComparison.Ordinal) && approved?.GetValue(StartupEntry.ValueName) is byte[],
                    "An entry disabled outside the program must show as off with the reason, and showing it must not re-enable it.");
            autoStart.IsChecked = true;
            using (var approved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupScratch + @"\Approved"))
                Check(approved?.GetValue(StartupEntry.ValueName) == null && autoStart.IsChecked == true, "Turning the switch on again must clear the disable and read as on.");
        }
        finally
        {
            typeof(MainWindow).GetField("startupExecutable", flags)!.SetValue(window, new Func<string?>(() => null));
            typeof(MainWindow).GetMethod("RefreshStartupState", flags)!.Invoke(window, null);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(startupScratch, false);
        }
        hidePaid.IsChecked = true;
        Check(catalogBox.Items.Cast<string>().SequenceEqual(new[] { "glm-5.3-flash", "plain" }) && catalogBox.Text == "glm-5.3-flash",
            "Hiding paid models must drop only models marked paid, keep unstated ones listed and keep the typed model.");
        catalogBox.Text = "gpt-6.2-astra"; hidePaid.IsChecked = false; hidePaid.IsChecked = true;
        Check(catalogBox.Text == "gpt-6.2-astra", "Toggling the filter must not overwrite a model name typed in by hand, even one the filter hides.");
        hidePaid.IsChecked = false;
        Check(catalogBox.Items.Count == 3, "Turning the filter off must bring the paid models back.");
        modelCache[Providers.DeepAi + ":" + deepAiAccount.Id] = [new("stale-cached-model", ModelCost.Unknown)];
        using (var isolatedSaveDir = new TempDataScope())
        {
            ((PasswordBox)window.FindName("DeepAiApiKeyBox")).Password = "fixture-deepai-new-apikey-9876543210";
            typeof(MainWindow).GetMethod("SaveAccount_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
            Check(!modelCache.ContainsKey(Providers.DeepAi + ":" + deepAiAccount.Id), "Replacing a DeepAI account's Api-Key must clear its cached model catalog.");
        }
        typeof(MainWindow).GetField("settings", flags)!.SetValue(window, fixture);
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        using (var deepAiOp = new CancellationTokenSource())
        {
            typeof(MainWindow).GetField("deepAiOperationCancellation", flags)!.SetValue(window, deepAiOp);
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
            Check(!((Button)window.FindName("StartButton")).IsEnabled && !providerList.IsEnabled && !((Button)window.FindName("SaveAccountButton")).IsEnabled && !((Button)window.FindName("RefreshBuddyModelsButton")).IsEnabled && ((Button)window.FindName("CancelDeepAiLoginButton")).IsEnabled && ((Button)window.FindName("CancelBuddyOperationButton")).Visibility == Visibility.Visible, "DeepAI login and queries must block competing mutations while keeping cancellation available.");
            typeof(MainWindow).GetMethod("CancelDeepAiLogin_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
            Check(deepAiOp.IsCancellationRequested, "The DeepAI cancel action must cancel the active operation.");
            typeof(MainWindow).GetField("deepAiOperationCancellation", flags)!.SetValue(window, null);
            typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
        }
        Check(((FrameworkElement)window.FindName("ModelHintRow")).Visibility == Visibility.Visible && ((TextBlock)window.FindName("ModelHint")).Text.Contains("/v1/responses"), "DeepAI Code must display its ModelHint guidance for /v1/models IDs and Responses-only routing.");
        pages.SelectedIndex = 0;
        root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
        Check(Descendants(accounts).OfType<TextBlock>().Any(t => t.Text == "Theos 按需查询" && Shown(t)), "DeepAI rows must initially show on-demand Theos badge.");
        AccountDisplay.SessionQuotas[deepAiAccount.Id] = "128.5 Theos";
        typeof(MainWindow).GetMethod("RefreshAccountBadges", flags)!.Invoke(window, null);
        root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
        Check(Descendants(accounts).OfType<TextBlock>().Any(t => t.Text == "128.5 Theos" && Shown(t)), "Refreshing account badges after a balance query must immediately update the row badge.");
        AccountDisplay.SessionQuotas.Clear();
        {
            var quotaSettings = new Settings { Provider = Providers.Qingyan, HourlyQuota = 50, Accounts = [new Account { Provider = Providers.Qingyan, Name = "清言配额测试", RefreshToken = "fixture-qingyan-quota-token-0000" }] };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, quotaSettings);
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
            Check(!Descendants(accounts).OfType<TextBlock>().Any(t => t.Text.StartsWith("上限", StringComparison.Ordinal) && Shown(t)) && AccountDisplay.QuotaLabel(quotaSettings.Accounts[0], AccountDisplay.CurrentHourlyQuota) == "上限 50 次/时",
                "Only DeepAI Code cards carry a quota tag (§3); the label behind it still follows the configured HourlyQuota rather than a hardcoded 10.");
        }
        using (var isolatedRotationScope = new TempDataScope())
        {
            // v1.5.2 regression: turning BuddyPool off disables extra enabled accounts across BOTH Buddy platforms and clears BuddyRoundRobin;
            // MarkBuddyRestricted disables & marks the account, and manually re-enabling clears BuddyRestricted.
            var wb1 = new Account { Provider = Providers.WorkBuddy, Name = "WB 1", RefreshToken = "fixture-wb-pool-token-0001", BuddyUserId = "wb-u1", BuddyDomain = "www.workbuddy.ai", Enabled = true };
            var wb2 = new Account { Provider = Providers.WorkBuddy, Name = "WB 2", RefreshToken = "fixture-wb-pool-token-0002", BuddyUserId = "wb-u2", BuddyDomain = "www.workbuddy.ai", Enabled = true };
            var cb1 = new Account { Provider = Providers.CodeBuddy, Name = "CB 1", RefreshToken = "fixture-cb-pool-token-0001", BuddyUserId = "cb-u1", BuddyDomain = "copilot.tencent.com", Enabled = true };
            var cb2 = new Account { Provider = Providers.CodeBuddy, Name = "CB 2", RefreshToken = "fixture-cb-pool-token-0002", BuddyUserId = "cb-u2", BuddyDomain = "copilot.tencent.com", Enabled = true };
            var poolSettings = new Settings { Provider = Providers.WorkBuddy, BuddyPool = true, BuddyRoundRobin = true, Accounts = [wb1, wb2, cb1, cb2] };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, poolSettings);
            typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, true);
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount", "UpdateState" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            var poolBox = (CheckBox)window.FindName("BuddyPoolBox");
            var rrBox = (CheckBox)window.FindName("BuddyRoundRobinBox");
            poolBox.IsChecked = false;
            typeof(MainWindow).GetMethod("BuddyPoolOption_Changed", flags)!.Invoke(window, new object[] { poolBox, new RoutedEventArgs() });
            var afterPoolOff = (Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!;
            Check(!afterPoolOff.BuddyPool && !afterPoolOff.BuddyRoundRobin
                && afterPoolOff.Accounts.Single(a => a.Id == wb1.Id).Enabled && !afterPoolOff.Accounts.Single(a => a.Id == wb2.Id).Enabled
                && afterPoolOff.Accounts.Single(a => a.Id == cb1.Id).Enabled && !afterPoolOff.Accounts.Single(a => a.Id == cb2.Id).Enabled,
                "Turning BuddyPool off must also turn off BuddyRoundRobin and disable extra enabled accounts across both CodeBuddy and WorkBuddy.");
            typeof(MainWindow).GetMethod("MarkBuddyRestricted", flags)!.Invoke(window, new object[] { wb1.Id });
            var afterRestrict = (Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!;
            var restrictedAcc = afterRestrict.Accounts.Single(a => a.Id == wb1.Id);
            Check(!restrictedAcc.Enabled && restrictedAcc.BuddyRestricted, "MarkBuddyRestricted must disable the account and persist BuddyRestricted.");
            var rowToggle = new CheckBox { Tag = restrictedAcc, IsChecked = true };
            typeof(MainWindow).GetMethod("RowToggleAccount_Click", flags)!.Invoke(window, new object[] { rowToggle, new RoutedEventArgs() });
            var afterReenable = (Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!;
            var reenabledAcc = afterReenable.Accounts.Single(a => a.Id == wb1.Id);
            Check(reenabledAcc.Enabled && !reenabledAcc.BuddyRestricted, "Manually re-enabling a restricted Buddy account must clear BuddyRestricted.");
            typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, false);

            var staleA = new Account { Provider = Providers.Grok, Name = "Grok A", AccessToken = "fixture-grok-access-a", RefreshToken = "fixture-grok-refresh-a", Enabled = true };
            var staleB = new Account { Provider = Providers.Grok, Name = "Grok B", AccessToken = "fixture-grok-access-b", RefreshToken = "fixture-grok-refresh-b", Enabled = false };
            var rotSettings = new Settings { Provider = Providers.Grok, Accounts = [staleA, staleB] };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, rotSettings);
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            // Simulate token rotation replacing settings with a deep clone.
            var rotatedClone = rotSettings.Clone();
            rotatedClone.Accounts[0].RefreshToken = "fixture-grok-refresh-a-rotated";
            typeof(MainWindow).GetMethod("ApplyRotatedSettings", flags)!.Invoke(window, new object[] { rotatedClone });
            // Even a row action carrying the pre-rotation Account reference must resolve by Id rather than fail IndexOf.
            typeof(MainWindow).GetMethod("RowEditAccount_Click", flags)!.Invoke(window, new object[] { new Button { Tag = staleA }, new RoutedEventArgs() });
            Check((int)typeof(MainWindow).GetField("editing", flags)!.GetValue(window)! == 0 && ((CheckBox)window.FindName("AccountEnabled")).IsChecked == true, "Row edit after token rotation must resolve the account by Id.");
            ((TextBox)window.FindName("AccountName")).Text = "Grok A Renamed";
            // Toggling sibling account B on a single-account provider disables A and must sync the open editor's Enabled state without wiping unsaved edits.
            typeof(MainWindow).GetMethod("RowToggleAccount_Click", flags)!.Invoke(window, new object[] { new CheckBox { Tag = staleB }, new RoutedEventArgs() });
            Check(((CheckBox)window.FindName("AccountEnabled")).IsChecked == false && ((TextBox)window.FindName("AccountName")).Text == "Grok A Renamed", "Row toggling must sync an open editor's Enabled checkbox while keeping unsaved text.");
            typeof(MainWindow).GetMethod("SaveAccount_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
            var savedAccounts = ((Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!).Accounts;
            Check(savedAccounts.Count == 2 && savedAccounts[0].Name == "Grok A Renamed" && !savedAccounts[0].Enabled && savedAccounts[1].Enabled, "Saving an open editor after a row toggle must not duplicate the account or undo the toggle.");
        }
        {
            pages.SelectedIndex = 2;
            ((TextBox)window.FindName("LogFilterBox")).Text = "";
            logs.Text = "[12:00:00] first line\n[12:00:01] second line\n";
            root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
            logs.Select(11, 10);
            typeof(MainWindow).GetMethod("AppendOrRenderLogs", flags)!.Invoke(window, new object[] { new[] { "[12:00:02] third line" }, false });
            Check(logs.Text.EndsWith("[12:00:02] third line\n", StringComparison.Ordinal) && logs.SelectionStart == 11 && logs.SelectionLength == 10 && logs.SelectedText == "first line", "Incremental log appending must preserve an active user text selection.");
            var prevSync = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            try
            {
                var copyKeyBtn = (Button)window.FindName("CopyKeyButton");
                typeof(MainWindow).GetMethod("ShowCopyButtonFeedback", flags)!.Invoke(window, new object[] { copyKeyBtn, 25 });
                typeof(MainWindow).GetMethod("ShowCopyButtonFeedback", flags)!.Invoke(window, new object[] { copyKeyBtn, 25 });
                var flush = new System.Windows.Threading.DispatcherFrame();
                var waitTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                waitTimer.Tick += (_, _) => { waitTimer.Stop(); flush.Continue = false; };
                waitTimer.Start();
                System.Windows.Threading.Dispatcher.PushFrame(flush);
                Check((string)copyKeyBtn.Content == "复制 Key", "Double-clicking a copy button during feedback must still restore its original label.");
            }
            finally { SynchronizationContext.SetSynchronizationContext(prevSync); }
        }
        // ModelHint must preserve live DynamicResource Foreground across theme toggles without LoadSettings().
        {
            var hintSettings = new Settings { Provider = Providers.DeepSeek };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, hintSettings);
            typeof(MainWindow).GetMethod("ApplyCurrentTheme", flags)!.Invoke(window, null);
            typeof(MainWindow).GetMethod("LoadSettings", flags)!.Invoke(window, null);
            var modelHint = (TextBlock)window.FindName("ModelHint");
            Check(((SolidColorBrush)modelHint.Foreground).Color == Color.FromRgb(0x17, 0x25, 0x54), "DeepSeek ModelHint must use EpText in light theme.");
            typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
            Check(((SolidColorBrush)modelHint.Foreground).Color == Color.FromRgb(0xEE, 0xF6, 0xFF), "Toggling to dark theme must dynamically update DeepSeek ModelHint foreground without LoadSettings().");
            typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
            Check(((SolidColorBrush)modelHint.Foreground).Color == Color.FromRgb(0x17, 0x25, 0x54), "Toggling back to light theme must restore DeepSeek ModelHint foreground.");
        }
        // Row quota queries must target the clicked row explicitly and leave an open editor on another account untouched.
        using (var isolatedRowQueryScope = new TempDataScope())
        {
            var buddyA = new Account { Provider = Providers.CodeBuddy, Name = "Buddy A", RefreshToken = "fixture-buddy-refresh-a-0000", AccessToken = "fixture-buddy-access-a", TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), Enabled = true };
            var buddyB = new Account { Provider = Providers.CodeBuddy, Name = "Buddy B", RefreshToken = "fixture-buddy-refresh-b-0000", AccessToken = "fixture-buddy-access-b", TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), Enabled = false };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, new Settings { Provider = Providers.CodeBuddy, Accounts = [buddyA, buddyB] });
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            accounts.SelectedIndex = 0;
            var resolvedBuddy = (Account)typeof(MainWindow).GetMethod("BuddyQueryAccount", flags)!.Invoke(window, new object?[] { true, buddyB.Id })!;
            Check(resolvedBuddy.Id == buddyB.Id && (int)typeof(MainWindow).GetField("editing", flags)!.GetValue(window)! == 0, "Explicit row Buddy query resolution must target the clicked row while keeping editing on account A.");

            var deepA = new Account { Provider = Providers.DeepAi, Name = "DeepAI A", AccessToken = "fixture-deepai-key-a-00000000", Enabled = true };
            var deepB = new Account { Provider = Providers.DeepAi, Name = "DeepAI B", AccessToken = "fixture-deepai-key-b-00000000", Enabled = false };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, new Settings { Provider = Providers.DeepAi, Accounts = [deepA, deepB] });
            foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
            pages.SelectedIndex = 0;
            accounts.SelectedIndex = 0;
            ((TextBox)window.FindName("AccountName")).Text = "DeepAI A Edited";
            string? queriedApiKey = null;
            var factoryProp = typeof(MainWindow).GetProperty("ProviderHttpFactory", flags)!;
            var prevSync = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            factoryProp.SetValue(window, (Func<System.Net.Http.HttpClient>)(() => new System.Net.Http.HttpClient(new StubJsonHandler(req =>
            {
                queriedApiKey = req.Headers.TryGetValues("Api-Key", out var vals) ? string.Join("", vals) : null;
                return """{"balance":"88.5","granted":"50","refresh_at":"2026-12-06T00:00:00Z"}""";
            }))));
            try
            {
                typeof(MainWindow).GetMethod("RowQueryQuota_Click", flags)!.Invoke(window, new object[] { new Button { Tag = deepB }, new RoutedEventArgs() });
                var pumpFrame = new System.Windows.Threading.DispatcherFrame();
                var pollTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
                int ticks = 0;
                pollTimer.Tick += (_, _) => { if (AccountDisplay.SessionQuotas.ContainsKey(deepB.Id) || ++ticks > 100) { pollTimer.Stop(); pumpFrame.Continue = false; } };
                pollTimer.Start();
                System.Windows.Threading.Dispatcher.PushFrame(pumpFrame);
                Check(AccountDisplay.SessionQuotas.ContainsKey(deepB.Id), "Row quota query against stubbed HTTP must succeed.");
                root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
                Check(queriedApiKey == deepB.AccessToken && Descendants(accounts).OfType<TextBlock>().Any(t => t.Text == "88.5 Theos" && Shown(t)), "Clicking 查额度 on row B must query B's credentials and update B's badge.");
                Check((int)typeof(MainWindow).GetField("editing", flags)!.GetValue(window)! == 0 && accounts.SelectedIndex == 0 && ((TextBox)window.FindName("AccountName")).Text == "DeepAI A Edited" && !((TextBlock)window.FindName("DeepAiBalanceStatus")).Text.Contains("88.5"), "Querying row B must leave an open editor for account A untouched.");
                typeof(MainWindow).GetMethod("SaveAccount_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                var afterSave = ((Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!).Accounts;
                Check(afterSave.Count == 2 && afterSave[0].Id == deepA.Id && afterSave[0].Name == "DeepAI A Edited" && afterSave[0].Enabled && afterSave[1].Id == deepB.Id && afterSave[1].Name == "DeepAI B" && !afterSave[1].Enabled, "Saving the open editor after querying another row must update account A rather than overwrite account B.");
            }
            finally
            {
                factoryProp.SetValue(window, null);
                AccountDisplay.SessionQuotas.Clear();
                SynchronizationContext.SetSynchronizationContext(prevSync);
            }
        }
        typeof(MainWindow).GetField("settings", flags)!.SetValue(window, fixture);
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        int closeAttempts = 0;
        typeof(MainWindow).GetField("availableRelease", flags)!.SetValue(window, new DesktopRelease(new Version(0, 4, 1), UpdateFeed.ReleasesUrl));
        typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
        Check(((Button)window.FindName("DownloadUpdateButton")).IsEnabled && ((Button)window.FindName("DownloadUpdateButton")).Content.ToString() == "下载并重启更新", "A newer release must enable installation inside the application.");
        typeof(MainWindow).GetField("updating", flags)!.SetValue(window, true);
        typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
        Check(!((Button)window.FindName("DownloadUpdateButton")).IsEnabled && !((Button)window.FindName("StartButton")).IsEnabled && ((Button)window.FindName("CancelUpdateButton")).Visibility == Visibility.Visible, "An update must prevent duplicate installation and service start while exposing cancellation.");
        var updateBar = (ProgressBar)window.FindName("UpdateProgressBar");
        Check(updateBar.Visibility == Visibility.Visible, "An update in progress must show its progress bar.");
        typeof(MainWindow).GetMethod("ShowUpdateProgress", flags)!.Invoke(window, new object[] { DownloadWatch.Report(50, 200) });
        Check(!updateBar.IsIndeterminate && Math.Abs(updateBar.Value - 25) < 0.01 && ((TextBlock)window.FindName("UpdateStatus")).Text.Contains("25%"), "Known download progress must fill the bar and update the status text.");
        typeof(MainWindow).GetMethod("ShowUpdateProgress", flags)!.Invoke(window, new object[] { new UpdateProgress("下载完成，正在校验 SHA-256 并解压…") });
        Check(updateBar.IsIndeterminate, "Steps without a measurable fraction must show an indeterminate bar.");
        typeof(MainWindow).GetField("updating", flags)!.SetValue(window, false);
        typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
        Check(updateBar.Visibility == Visibility.Collapsed, "The update progress bar must hide when no update is running.");
        var applyProxy = typeof(UpdateChecker).GetMethod("ApplyProxy", BindingFlags.NonPublic | BindingFlags.Static)!;
        var proxied = new System.Diagnostics.ProcessStartInfo("gh.exe"); proxied.Environment["ALL_PROXY"] = "socks5://fixture-inherited:1";
        applyProxy.Invoke(null, new object[] { proxied, "http://127.0.0.1:7897" });
        Check(proxied.Environment["HTTPS_PROXY"] == "http://127.0.0.1:7897" && proxied.Environment["HTTP_PROXY"] == "http://127.0.0.1:7897" && !proxied.Environment.ContainsKey("ALL_PROXY"), "A configured proxy must route update downloads and replace inherited proxy variables.");
        var direct = new System.Diagnostics.ProcessStartInfo("gh.exe"); direct.Environment["HTTPS_PROXY"] = "http://fixture-inherited:2";
        applyProxy.Invoke(null, new object[] { direct, "" });
        Check(direct.Environment["HTTPS_PROXY"] == "http://fixture-inherited:2", "An empty proxy setting must leave the inherited environment untouched.");
        // v1.0.3: PageHost must expose the active page as a UIA Pane with reachable children, and sidebar navigation
        // must switch pages via IsChecked (SelectionItemPattern) without requiring a mouse Click.
        {
            var pagePeer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(pages);
            Check(pagePeer != null && pagePeer.GetAutomationControlType() == System.Windows.Automation.Peers.AutomationControlType.Pane && pagePeer.GetChildren().Count > 0,
                "PageHost must expose the active page content to UI Automation as a Pane with children.");
            var navLogs = (RadioButton)window.FindName("NavLogs");
            var navWorkspace = (RadioButton)window.FindName("NavWorkspace");
            navLogs.IsChecked = true;
            Check(pages.SelectedIndex == 2, "Selecting a sidebar navigation item via IsChecked must switch the active page without Click.");
            navWorkspace.IsChecked = true;
            Check(pages.SelectedIndex == 0, "Selecting workspace via IsChecked must return to page 0.");
        }
        // v1.3.1: when both direct GitHub lookup and gh fallback fail, UpdateChecker.CheckAsync must name both reasons.
        {
            var closedProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            closedProbe.Start();
            int closedPort = ((System.Net.IPEndPoint)closedProbe.LocalEndpoint).Port;
            closedProbe.Stop();
            string? oldOrigin = Environment.GetEnvironmentVariable(UpdateLookup.OriginVariable);
            string? oldPath = Environment.GetEnvironmentVariable("PATH");
            string emptyBin = Path.Combine(Path.GetTempPath(), "eveproxy-empty-bin-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(emptyBin);
            try
            {
                Environment.SetEnvironmentVariable(UpdateLookup.OriginVariable, $"http://127.0.0.1:{closedPort}/");
                Environment.SetEnvironmentVariable("PATH", emptyBin);
                string combinedError = "";
                try { _ = UpdateChecker.CheckAsync().GetAwaiter().GetResult(); }
                catch (InvalidOperationException ex) { combinedError = ex.Message; }
                Check(combinedError.Contains("直接访问 GitHub 失败（无法连接 GitHub）", StringComparison.Ordinal)
                    && combinedError.Contains("GitHub CLI 备用方式也失败（本机未安装 GitHub CLI）", StringComparison.Ordinal),
                    "When both direct update lookup and gh fallback fail, CheckAsync must report both concrete reasons: " + combinedError);
            }
            finally
            {
                Environment.SetEnvironmentVariable(UpdateLookup.OriginVariable, oldOrigin);
                Environment.SetEnvironmentVariable("PATH", oldPath);
                if (Directory.Exists(emptyBin)) Directory.Delete(emptyBin, true);
            }
        }
        window.Closing += (_, e) => { if (e.Cancel) closeAttempts++; };
        window.Close();
        window.Close();
        Check(closeAttempts == 2 && !window.IsVisible, "Repeated closes must keep the window available in the tray.");
        // Service state writes go to a temporary data directory, never the user's settings.
        string serviceData = Path.Combine(Path.GetTempPath(), "deepseek-desktop-ui-checks-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", serviceData);
        try
        {
            var storage = typeof(MainWindow).Assembly.GetType("EveProxy.PrivateStorage")!;
            bool? SavedDesired() => ((Settings)storage.GetMethod("Load")!.Invoke(null, null)!).ServiceDesired;
            string ScopeFor(string? directory)
            {
                Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", directory);
                try { return (string)typeof(App).GetMethod("InstanceScope", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!; }
                finally { Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", serviceData); }
            }
            Check(ScopeFor(serviceData) == ScopeFor(serviceData + Path.DirectorySeparatorChar) && ScopeFor(serviceData) == ScopeFor(serviceData.ToUpperInvariant()), "Spellings of one data directory must share a single instance.");
            string defaultRoot = (string)storage.GetProperty("DefaultRoot")!.GetValue(null)!;
            Check(ScopeFor(defaultRoot) == ScopeFor(null) && ScopeFor(defaultRoot + Path.DirectorySeparatorChar) == ScopeFor(null) && ScopeFor(serviceData) != ScopeFor(null), "The default data directory must have one identity whether implicit or explicit; other directories stay separate.");
            string legacyRoot = (string)storage.GetProperty("LegacyRoot")!.GetValue(null)!;
            Check(ScopeFor(legacyRoot) == ScopeFor(null) && ScopeFor(defaultRoot) == ScopeFor(null) && !legacyRoot.Equals(defaultRoot, StringComparison.OrdinalIgnoreCase),
                "The legacy and the new default data folder must share one instance, before and after the move and with an older build.");
            var shellRoot = (FrameworkElement)window.FindName("ShellRoot");
            ServiceVisual ServiceStateOf() => (ServiceVisual)typeof(MainWindow).GetProperty("ServiceState", flags)!.GetValue(window)!;
            string VisualStateName() => VisualStateManager.GetVisualStateGroups(shellRoot).Cast<VisualStateGroup>().Single(g => g.Name == "ServiceStates").CurrentState?.Name ?? "";            var boundAccount = new Account { Name = "bound fixture", Enabled = false };
            var boundSettings = new Settings { Accounts = [boundAccount] };
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, boundSettings);
            typeof(MainWindow).GetMethod("SaveServiceDesired", flags)!.Invoke(window, new object[] { true });
            Check(SavedDesired() == true && ReferenceEquals(typeof(MainWindow).GetField("settings", flags)!.GetValue(window), boundSettings) && boundSettings.ServiceDesired == true && boundSettings.Accounts[0] == boundAccount, "Saving the service state must keep the Account objects bound to the account list.");
            foreach (string provider in new[] { Providers.DeepSeek, Providers.Qingyan, Providers.Grok, Providers.CodeBuddy, Providers.WorkBuddy, Providers.DeepAi })
            {
                // No enabled account: validation fails before any network or process work. A dialog here would hang the check.
                typeof(MainWindow).GetField("settings", flags)!.SetValue(window, new Settings { Provider = provider, ServiceDesired = true });
                var failed = (Task)typeof(MainWindow).GetMethod("StartServiceAsync", flags)!.Invoke(window, new object[] { false, 0 })!;
                Check(failed.IsCompletedSuccessfully, "A failed automatic start must finish without waiting on a dialog.");
                var current = (Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!;
                Check(current.ServiceDesired == true && ((TextBlock)window.FindName("ServiceStatus")).Text == "自动启动失败" && ((TextBlock)window.FindName("ServiceDetail")).Text.Contains(current.ProviderName), $"{provider}: a failed automatic start must show the error and keep the remembered state.");
                Check(((Button)window.FindName("StartButton")).IsEnabled, $"{provider}: a failed automatic start must leave manual start available.");
                Check(ServiceStateOf() == ServiceVisual.Error && VisualStateName() == "ServiceError", $"{provider}: a failed automatic start must switch the window to its error state.");
                Check(typeof(MainWindow).GetField("startRetry", flags)!.GetValue(window) == null, $"{provider}: a settings error must not be retried, it would fail the same way again.");
            }
            // As in the running app, awaits resume on the UI thread.
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            void Pump(Task task)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                var limit = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                limit.Tick += (_, _) => frame.Continue = false; limit.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                limit.Stop();
                Check(task.IsCompletedSuccessfully, $"The service operation must finish: {task.Status} {task.Exception?.GetBaseException()}");
            }
            Task Run(string method, params object[] parameters) => (Task)typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, parameters)!;
            // For work the window starts on its own (orb clicks and presses), wait for the state it leads to.
            void PumpUntil(Func<bool> done, string what)
            {
                var frame = new System.Windows.Threading.DispatcherFrame();
                var deadline = DateTime.UtcNow.AddSeconds(30);
                var poll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                poll.Tick += (_, _) => { if (done() || DateTime.UtcNow > deadline) { poll.Stop(); frame.Continue = false; } };
                poll.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Check(done(), $"Timed out waiting for {what}.");
            }
            {
                // A retry waiting after a failed automatic start (a network failure): the window says so, "重新启动"
                // stays available, and the stop button reads "取消重试", cancels it and remembers the stop.
                var stopButton = (Button)window.FindName("StopButton");
                int stopsBefore = (int)typeof(MainWindow).GetField("stopRequests", flags)!.GetValue(window)!;
                typeof(MainWindow).GetField("settings", flags)!.SetValue(window, new Settings { Provider = Providers.DeepAi, ServiceDesired = true });
                typeof(MainWindow).GetField("startFailure", flags)!.SetValue(window, "fixture network failure");
                var waiting = Run("RetryStartAsync", TimeSpan.FromSeconds(30), 1, stopsBefore);
                typeof(MainWindow).GetField("retryNote", flags)!.SetValue(window, "30 秒后自动重试（第 1/5 次）。");
                typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
                Check(((TextBlock)window.FindName("ServiceStatus")).Text == "等待自动重试" && ((TextBlock)window.FindName("ServiceDetail")).Text.Contains("30 秒后自动重试") && ((TextBlock)window.FindName("ServiceDetail")).Text.Contains("立即重试"),
                    "A pending retry must be shown with its delay and how to retry at once.");
                Check(stopButton.Visibility == Visibility.Visible && stopButton.IsEnabled && ((TextBlock)window.FindName("StopCaption")).Text == "取消重试" && ((Button)window.FindName("StartButton")).IsEnabled,
                    "A pending retry must be cancellable with the stop button while a manual start stays available.");
                Pump(Run("StopServiceAsync"));
                Pump(waiting);
                Check(typeof(MainWindow).GetField("startRetry", flags)!.GetValue(window) == null && ((TextBlock)window.FindName("ServiceStatus")).Text == "已停止" && stopButton.Visibility == Visibility.Collapsed && SavedDesired() == false,
                    "Cancelling a pending retry must stop for good: nothing starts later and the stop is remembered.");
            }
            // v1.1.0: switching channels must clear a previous channel's automatic-start failure and preserve all accounts.
            {
                var multiAccount = new Settings
                {
                    Provider = Providers.DeepAi,
                    Accounts =
                    [
                        new Account { Provider = Providers.DeepSeek, Name = "DS Keep", Login = "ds@example.test", Password = "p", DeviceId = "d" },
                        new Account { Provider = Providers.Grok, Name = "Grok Keep", RefreshToken = "fixture-keep-grok-refresh-0123456789" }
                    ]
                };
                typeof(MainWindow).GetField("settings", flags)!.SetValue(window, multiAccount);
                foreach (var m in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) typeof(MainWindow).GetMethod(m, flags)!.Invoke(window, null);
                typeof(MainWindow).GetField("startFailure", flags)!.SetValue(window, "fixture previous channel failure");
                typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
                Check(ServiceStateOf() == ServiceVisual.Error && ((TextBlock)window.FindName("ServiceStatus")).Text == "自动启动失败",
                    "A failed automatic start must show as Error before switching channels.");
                typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, true);
                try { providerList.SelectedIndex = 0; }
                finally { typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, false); }
                var afterSwitch = (Settings)typeof(MainWindow).GetField("settings", flags)!.GetValue(window)!;
                Check(typeof(MainWindow).GetField("startFailure", flags)!.GetValue(window) == null
                    && ServiceStateOf() == ServiceVisual.Stopped && ((TextBlock)window.FindName("ServiceStatus")).Text == "已停止"
                    && afterSwitch.Accounts.Count == 2 && afterSwitch.Accounts.Any(a => a.Provider == Providers.Grok && a.RefreshToken == "fixture-keep-grok-refresh-0123456789"),
                    "Switching channels must clear the previous channel's startFailure, return to Stopped, and keep all accounts.");
            }
            // An unexpired fixture Grok token starts the local gateway without contacting upstream.
            int freePort; { var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); probe.Start(); freePort = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
            typeof(MainWindow).GetField("settings", flags)!.SetValue(window, new Settings { Provider = Providers.Grok, Port = freePort, Accounts = [new Account { Provider = Providers.Grok, Name = "Grok fixture", AccessToken = "fixture-access-only", RefreshToken = "fixture-refresh-only", TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() }] });
            Pump(Run("StartServiceAsync", true, 0));
            Check(SavedDesired() == true && !((Button)window.FindName("StartButton")).IsEnabled, "A successful manual start must be remembered even though settings are locked while running.");
            Check(ServiceStateOf() == ServiceVisual.Running && VisualStateName() == "ServiceRunning", "A ready service must switch the window to its running state.");
            // v1.1.0: running the WPF test harness (where EntryAssembly != EveProxy) must never trigger App.OnStartup to spawn a second MainWindow or claim the single-instance mutex.
            var mainWindows = app.Windows.OfType<MainWindow>().ToArray();
            Check(mainWindows.Length == 1 && ReferenceEquals(mainWindows[0], window) && typeof(App).GetField("instance", flags)!.GetValue(app) == null,
                "Running UiChecks must never let App.OnStartup spawn an extra MainWindow or claim the app mutex.");
            // v0.1.1 & v1.2.2: TestButton and ServiceStatus must distinguish unconfirmed status (null), invalid accounts (disabled), and exit-blocked accounts (enabled).
            {
                var poolField = typeof(MainWindow).GetField("poolStatus", flags)!;
                var prevPool = poolField.GetValue(window);
                var testButton = (Button)window.FindName("TestButton");
                var statusText = (TextBlock)window.FindName("ServiceStatus");
                poolField.SetValue(window, null);
                typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
                Check(statusText.Text == "账号状态待确认" && !testButton.IsEnabled, "When status has not been confirmed yet, TestButton must be disabled and status must read 待确认.");
                poolField.SetValue(window, new PoolStatus(0, 0, 0, 1, 0));
                typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
                Check(statusText.Text == "无可用账号" && !testButton.IsEnabled, "When all accounts are invalid, TestButton must be disabled.");
                poolField.SetValue(window, new PoolStatus(0, 0, 0, 0, Blocked: 1));
                typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
                Check(statusText.Text == "出口网络被拒" && testButton.IsEnabled, "When only exit network is refused (not_available), TestButton must stay enabled for retesting.");
                poolField.SetValue(window, prevPool);
                typeof(MainWindow).GetMethod("UpdateState", flags)!.Invoke(window, null);
            }
            var orb = (Button)window.FindName("CoreOrb");
            {
                // The core card while running: lit, with its breathing and ring loops wanted; a click only explains the long press.
                var motion = (MotionHost)typeof(MainWindow).GetProperty("Motion", flags)!.GetValue(window)!;
                pages.SelectedIndex = 0;
                root.Measure(new Size(1080, 740)); root.Arrange(new Rect(0, 0, 1080, 740)); root.UpdateLayout();
                Check(((TrackedText)window.FindName("CoreStateLabel")).Text == "CORE · ONLINE" && ((UIElement)window.FindName("OrbOff")).Opacity == 0
                    && ((UIElement)window.FindName("CoreHalo")).Opacity == 1 && motion.Loops.Count(l => l.IsWanted) == 9,
                    "A running service must light the orb and want its breathing, three orbits, scope and status-light loops besides the background silk and stars.");
                // Hidden windows skip the sweep and show its end: every tick lit, resting at half strength over ticks at 0.6.
                var sweepTicks = (DependencyProperty)typeof(MainWindow).GetField("SweepTicksProperty", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                Check(((UIElement)window.FindName("BezelTicks")).Opacity == 0.6 && ((UIElement)window.FindName("BezelSweep")).Opacity == 0.5 && (int)window.GetValue(sweepTicks) == 60
                    && ((System.Windows.Shapes.Shape)window.FindName("BezelTicks")).Stroke == Application.Current.Resources["EpTick"],
                    "A running service must keep the bezel lit.");
                var runningActive = providerList.Items.Cast<ProviderChannelItem>().Single(i => i.IsActive).Provider;
                var runningHalo = (System.Windows.Shapes.Ellipse)Descendants((DependencyObject)window.FindName("SatelliteLayer")).OfType<Grid>().Single(g => (string?)g.Tag == runningActive).Children[0];
                Check(((UIElement)window.FindName("OrbitOuter")).Opacity == 1 && ((UIElement)window.FindName("OrbitInner")).Opacity == 1 && ((UIElement)window.FindName("SatelliteLayer")).Opacity == 1
                    && runningHalo.Opacity == 0.6 && runningHalo.Stroke == Chip(runningActive) && ((System.Windows.Shapes.Shape)window.FindName("OrbitOuterLine")).Stroke == Application.Current.Resources["EpOrbit"],
                    "A running service must show the orbits in full and ring the active channel's satellite in its colour.");
                // The list while running (§5.3): the active row is live, the others dim, and the badge and hint say why.
                var live = providerList.Items.Cast<ProviderChannelItem>().Single(i => i.IsActive);
                var liveRow = (FrameworkElement)providerList.ItemContainerGenerator.ContainerFromItem(live);
                var otherRow = (FrameworkElement)providerList.ItemContainerGenerator.ContainerFromItem(providerList.Items.Cast<ProviderChannelItem>().First(i => !i.IsActive));
                Check(live.IsLive && live.Subtitle == "当前服务通道 · 运行中" && liveRow.Opacity == 1 && otherRow.Opacity == 0.45
                    && ((TextBlock)window.FindName("ChannelListHint")).Text == "停止服务后可切换" && ((TextBlock)window.FindName("ChannelBadgeText")).Text == "● 当前服务通道 · 运行中",
                    "While running, the active row must be live, the other rows dimmed, and the badge and hint must say so.");
                // The line runs from the active row's centre to the orb (§5.4).
                var stage = (UIElement)((Decorator)window.FindName("Stage")).Child;
                double rowY = Math.Round(liveRow.TranslatePoint(new Point(0, liveRow.ActualHeight / 2), stage).Y, 1);
                var lineCore = (System.Windows.Shapes.Path)window.FindName("LineCore");
                Check(((FrameworkElement)window.FindName("ChannelLine")).Visibility == Visibility.Visible && lineCore.StrokeDashArray == null
                    && Math.Abs(lineCore.Data.Bounds.Bottom - rowY) < 0.01 && Math.Abs(Canvas.GetTop((UIElement)window.FindName("LineNode")) + 3.5 - rowY) < 0.01,
                    "A running service must draw a solid line from the active row to the orb.");
                // Request dots climb it only when someone can see them; failures are rose.
                var simulate = typeof(MotionHost).GetMethod("Simulate", flags)!;
                var dots = ((Canvas)window.FindName("PulseLayer")).Children.OfType<Grid>().ToArray();
                typeof(MainWindow).GetMethod("RequestPulse", flags)!.Invoke(window, new object[] { 3, 0 });
                Check(dots.All(d => !d.HasAnimatedProperties), "Request dots must not run while the window is hidden.");
                simulate.Invoke(motion, new object[] { true, false, true });
                typeof(MainWindow).GetMethod("RequestPulse", flags)!.Invoke(window, new object[] { 9, 1 });
                Color DotColor(int i) => ((SolidColorBrush)((System.Windows.Shapes.Shape)dots[i].Children[1]).Fill).Color;
                var failColor = ((SolidColorBrush)Application.Current.Resources["EpPulseFail"]!).Color;
                var pulseColor = ((SolidColorBrush)Application.Current.Resources["EpPulse"]!).Color;
                Check(dots.Count(d => d.HasAnimatedProperties) == 6 && dots.Take(6).All(d => d.HasAnimatedProperties) && DotColor(5) == failColor && DotColor(0) == pulseColor,
                    "A poll with requests must send at most six dots, the failed one last in rose.");
                // Each dot trails a comet tail (v3 §5.6): 14 × 2, rounded, hanging below the dot and fading from its colour at 60%.
                System.Windows.Media.LinearGradientBrush TailOf(int i) => (System.Windows.Media.LinearGradientBrush)((System.Windows.Shapes.Shape)dots[i].Children[2]).Fill;
                Color Faded(Color c, double share) => Color.FromArgb((byte)Math.Round(c.A * share), c.R, c.G, c.B);
                var cometTail = (System.Windows.Shapes.Rectangle)dots[0].Children[2];
                Check(dots.All(d => d.Children.Count == 3 && !d.ClipToBounds) && cometTail is { Width: 2, Height: 14, RadiusX: 1, VerticalAlignment: VerticalAlignment.Top } && ((TranslateTransform)cometTail.RenderTransform).Y == 9
                    && TailOf(0).GradientStops[0].Color == Faded(pulseColor, 0.6) && TailOf(0).GradientStops[1].Color.A == 0 && TailOf(0).EndPoint.Y > TailOf(0).StartPoint.Y && TailOf(0).IsFrozen
                    && TailOf(5).GradientStops[0].Color == Faded(failColor, 0.6),
                    "Request dots must trail a 14 px comet tail fading downwards from their colour, rose for a failure.");
                // A theme switch while dots climb recolours their tails with them: no old colour left behind.
                typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                var otherPulse = ((SolidColorBrush)Application.Current.Resources["EpPulse"]!).Color;
                var otherFail = ((SolidColorBrush)Application.Current.Resources["EpPulseFail"]!).Color;
                bool tailsFollow = otherPulse != pulseColor && TailOf(0).GradientStops[0].Color == Faded(otherPulse, 0.6) && TailOf(5).GradientStops[0].Color == Faded(otherFail, 0.6)
                    && ((SolidColorBrush)((System.Windows.Shapes.Shape)dots[0].Children[1]).Fill).Color == otherPulse;
                typeof(MainWindow).GetMethod("ToggleTheme_Click", flags)!.Invoke(window, new object[] { window, new RoutedEventArgs() });
                Check(tailsFollow && TailOf(0).GradientStops[0].Color == Faded(pulseColor, 0.6), "Comet tails must change colour with the theme, together with their dots.");
                // The next poll comes while the last dots still climb: it takes fresh dots and leaves those alone.
                typeof(MainWindow).GetMethod("RequestPulse", flags)!.Invoke(window, new object[] { 2, 1 });
                Check(dots.Length == 12 && dots.Count(d => d.HasAnimatedProperties) == 8 && DotColor(5) == failColor && DotColor(6) == pulseColor && DotColor(7) == failColor,
                    "A following poll must not cut short the dots still climbing.");
                // A failure that ends a poll after its request still sends its rose dot.
                typeof(MainWindow).GetMethod("RequestPulse", flags)!.Invoke(window, new object[] { 0, 1 });
                Check(dots[8].HasAnimatedProperties && DotColor(8) == failColor, "A late failure must still send a rose dot.");
                foreach (var dot in dots) { dot.BeginAnimation(UIElement.OpacityProperty, null); ((TranslateTransform)dot.RenderTransform).BeginAnimation(TranslateTransform.YProperty, null); }
                // On another page the core card and the list are not shown: their loops and the dots rest until the page returns.
                pages.SelectedIndex = 1;
                typeof(MainWindow).GetMethod("RequestPulse", flags)!.Invoke(window, new object[] { 3, 0 });
                // The silk (5 frames a second) belongs to the whole window and keeps drifting.
                Check(motion.Loops.Where(l => l.IsWanted && l.FrameRate != 5).All(l => l.IsHeld && !l.IsRunning) && dots.All(d => !d.HasAnimatedProperties)
                    && motion.Loops.Where(l => l.FrameRate == 5).All(l => !l.IsHeld && l.IsRunning),
                    "Loops and request dots on the first page must rest while another page is shown, the window's silk must not.");
                Check(new[] { "orbitOuterLoop", "orbitInnerLoop", "spinLoop" }.Select(n => (MotionLoop)typeof(MainWindow).GetField(n, flags)!.GetValue(window)!).All(l => l.IsWanted && l.IsHeld && !l.IsRunning),
                    "The three orbits must rest while another page is shown.");
                Check(((MotionLoop)typeof(MainWindow).GetField("twinkleLoop", flags)!.GetValue(window)!) is { IsHeld: false, IsRunning: true }, "The stars belong to the whole window and must keep twinkling on other pages.");
                pages.SelectedIndex = 0;
                Check(motion.Loops.Where(l => l.IsWanted).All(l => !l.IsHeld && l.IsRunning), "Returning to the first page must resume its loops.");
                simulate.Invoke(motion, new object[] { false, false, SystemParameters.ClientAreaAnimation });
                foreach (var dot in dots) { dot.BeginAnimation(UIElement.OpacityProperty, null); ((TranslateTransform)dot.RenderTransform).BeginAnimation(TranslateTransform.YProperty, null); }
                Check(System.Windows.Automation.AutomationProperties.GetName(orb).Contains("长按"), "The running orb must announce the long press.");
                typeof(MainWindow).GetMethod("CoreOrb_Click", flags)!.Invoke(window, new object[] { orb, new RoutedEventArgs() });
                Check(((TextBlock)window.FindName("Notice")).Text == "长按光球 0.6 秒可停止服务" && ServiceStateOf() == ServiceVisual.Running, "Clicking the running orb must only explain the long press.");
                // A press let go before 0.6 s stops nothing; one still held when the timer fires stops the service.
                var ring = (FrameworkElement)window.FindName("CorePressRing");
                var setPressed = typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("SetIsPressed", flags)!;
                var press = typeof(MainWindow).GetMethod("CoreOrb_PreviewMouseLeftButtonDown", flags)!;
                var elapsed = typeof(MainWindow).GetMethod("OrbPressElapsed", flags)!;
                System.Windows.Input.MouseButtonEventArgs Down() =>
                    new(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
                press.Invoke(window, new object[] { orb, Down() });
                Check(ring.Visibility == Visibility.Visible, "Pressing the running orb must show the stop progress ring.");
                elapsed.Invoke(window, new object?[] { null, EventArgs.Empty });
                Check(ring.Visibility == Visibility.Collapsed && ServiceStateOf() == ServiceVisual.Running, "Letting go before the long press completes must keep the service running.");
                // Space held on the focused orb, or a touch, presses without a mouse button: the same long press applies.
                setPressed.Invoke(orb, new object[] { true });
                Check(ring.Visibility == Visibility.Visible, "Holding Space or a touch on the running orb must start the long press too.");
                setPressed.Invoke(orb, new object[] { false });
                Check(ring.Visibility == Visibility.Collapsed && ServiceStateOf() == ServiceVisual.Running, "Releasing Space early must cancel the long press.");
                press.Invoke(window, new object[] { orb, Down() });
                setPressed.Invoke(orb, new object[] { true });
                elapsed.Invoke(window, new object?[] { null, EventArgs.Empty });
                Check(ring.Visibility == Visibility.Collapsed, "The progress ring must go once the long press fires.");
                PumpUntil(() => ServiceStateOf() == ServiceVisual.Stopped, "the long press to stop the service");
                // The release that ends the long press raises Click; held past the stop, it must not start the service again.
                setPressed.Invoke(orb, new object[] { false });
                typeof(MainWindow).GetMethod("CoreOrb_Click", flags)!.Invoke(window, new object[] { orb, new RoutedEventArgs() });
                Check(ServiceStateOf() == ServiceVisual.Stopped, "Releasing a completed long press must not restart the service.");
                Check(((TrackedText)window.FindName("CoreStateLabel")).Text == "CORE · OFFLINE" && ((UIElement)window.FindName("OrbOff")).Opacity == 1 && motion.Loops.Count(l => l.IsWanted) == 3 && motion.Loops.Where(l => l.IsWanted).All(l => l.FrameRate == 5),
                    "A stopped service must grey the orb and stop every loop but the slow background silk and star twinkle.");
                Check(new[] { ("OrbitOuter", -24.0), ("OrbitMid", 38.0), ("OrbitInner", 90.0) }.All(o => ((RotateTransform)((UIElement)window.FindName(o.Item1)).RenderTransform).Angle == o.Item2)
                    && Descendants((DependencyObject)window.FindName("SatelliteLayer")).OfType<Grid>().Where(g => g.Tag is string).All(g => g.Children[0].Opacity == 0),
                    "A stopped service must bring the orbits back to their tilts and take the halo off.");
            }
            Check(SavedDesired() == false && ((TextBlock)window.FindName("ServiceStatus")).Text == "已停止", "Stopping the service must be remembered.");
            Check(ServiceStateOf() == ServiceVisual.Stopped && VisualStateName() == "ServiceStopped", "A stopped service must switch the window back to its stopped state.");
            // A click (or Space) on the stopped orb is the same manual start as the 启动服务 button.
            typeof(MainWindow).GetMethod("CoreOrb_Click", flags)!.Invoke(window, new object[] { orb, new RoutedEventArgs() });
            PumpUntil(() => ServiceStateOf() == ServiceVisual.Running, "a click on the stopped orb to start the service");
            Check(SavedDesired() == true, "Starting from the orb must be remembered like any manual start.");
            Pump(Run("StopServiceAsync"));
            Pump(Run("StartServiceAsync", false, 0));
            Check(SavedDesired() == false && !((Button)window.FindName("StartButton")).IsEnabled, "An automatic or --start-service start must not change the remembered state.");
            Pump(Run("StopServiceAsync"));
            Pump(Run("StartServiceAsync", true, 0));
            typeof(MainWindow).GetField("initialized", flags)!.SetValue(window, true);
            Pump(Run("QuitAsync"));
            Check(SavedDesired() == true, "Quitting the program must not count as stopping the service.");
            using (var released = new System.Net.Sockets.TcpClient()) { bool connected = false; try { released.Connect(System.Net.IPAddress.Loopback, freePort); connected = true; } catch (System.Net.Sockets.SocketException) { } Check(!connected, "Quitting must still stop the service."); }
        }
        finally { Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", null); Directory.Delete(serviceData, true); }
        Console.WriteLine($"PASS: {checks} WPF layout and inherited color checks (no real settings or login)");
        app.Shutdown();
    }

    // Idle CPU of the shown window, stopped and with a running fixture Grok gateway (no upstream), then minimized and
    // hidden to the tray, where every loop must pause (§9: visible and running ≤ 3%).
    private static void MeasurePerformance(App app, MainWindow window)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        void PumpFor(TimeSpan span)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var stop = new System.Windows.Threading.DispatcherTimer { Interval = span };
            stop.Tick += (_, _) => { stop.Stop(); frame.Continue = false; };
            stop.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        void Pump(Task task)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }
        void Measure(string label)
        {
            var process = Process.GetCurrentProcess();
            process.Refresh();
            var before = process.TotalProcessorTime;
            var clock = Stopwatch.StartNew();
            PumpFor(TimeSpan.FromSeconds(15));
            process.Refresh();
            double core = (process.TotalProcessorTime - before).TotalMilliseconds / clock.Elapsed.TotalMilliseconds * 100;
            Console.WriteLine($"PERF {label}: {core / Environment.ProcessorCount:0.00}% of the machine ({core:0.0}% of one core, {Environment.ProcessorCount} logical cores)");
        }
        // The window's own startup (tray icon, settings from disk) is skipped; it polls the engine like the real program.
        typeof(MainWindow).GetField("initializeStarted", flags)!.SetValue(window, true);
        int port; { var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); probe.Start(); port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        typeof(MainWindow).GetField("settings", flags)!.SetValue(window, new Settings
        {
            Provider = Providers.Grok, Port = port,
            Accounts = [new Account { Provider = Providers.Grok, Name = "Grok fixture", AccessToken = "fixture-access-only", RefreshToken = "fixture-refresh-only", TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() }]
        });
        foreach (var method in new[] { "ApplyCurrentTheme", "LoadSettings", "LoadAccounts", "ResetAccount", "UpdateState" }) typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, null);
        ((System.Windows.Threading.DispatcherTimer)typeof(MainWindow).GetField("timer", flags)!.GetValue(window)!).Start();
        window.Width = 1080; window.Height = 740;
        window.Show();
        PumpFor(TimeSpan.FromSeconds(6));
        typeof(MainWindow).GetMethod("SelectPage", flags)!.Invoke(window, new object[] { 0 });
        Measure("shown, service stopped");
        Pump((Task)typeof(MainWindow).GetMethod("StartServiceAsync", flags)!.Invoke(window, new object[] { false, 0 })!);
        PumpFor(TimeSpan.FromSeconds(3));
        Measure("shown, service running and idle");
        // The same with Windows animations off: the difference is what the motion itself costs.
        var motion = (MotionHost)typeof(MainWindow).GetProperty("Motion", flags)!.GetValue(window)!;
        var simulate = typeof(MotionHost).GetMethod("Simulate", flags)!;
        simulate.Invoke(motion, new object[] { true, false, false });
        PumpFor(TimeSpan.FromSeconds(2));
        Measure("shown, service running, animations off");
        simulate.Invoke(motion, new object[] { true, false, SystemParameters.ClientAreaAnimation });
        window.WindowState = WindowState.Minimized;
        PumpFor(TimeSpan.FromSeconds(2));
        Measure("minimized, service running");
        window.WindowState = WindowState.Normal;
        window.Hide();
        PumpFor(TimeSpan.FromSeconds(2));
        Measure("hidden to the tray, service running");
        Pump((Task)typeof(MainWindow).GetMethod("StopServiceAsync", flags)!.Invoke(window, null)!);
    }
    // Records the stage (core card and channel list) of a shown window at about 12 frames a second while a fixture Grok
    // gateway starts, serves a few fixture request pulses, stops, and a start then fails. The window sits off screen; the
    // frames come from its own visual tree, so the animations run on their real clocks. Writes frame-NNNN.png.
    private static void Record(MainWindow window, string directory, bool dark)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Call(string method, params object[] parameters) => typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, parameters);
        Directory.CreateDirectory(directory);
        foreach (var old in Directory.EnumerateFiles(directory, "frame-*.png")) File.Delete(old);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        int frames = 0;
        var root = (FrameworkElement)window.Content;
        var stage = (FrameworkElement)window.FindName("Stage");
        var capture = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(60) };
        capture.Tick += (_, _) =>
        {
            // Only the stage, over the window's own background (a Mica window leaves its root transparent).
            var bounds = stage.TransformToAncestor(root).TransformBounds(new Rect(stage.RenderSize));
            var plate = new DrawingVisual();
            using (var context = plate.RenderOpen())
            {
                context.DrawRectangle((Brush)Application.Current.Resources["EpWindowBg"], null, new Rect(-bounds.X, -bounds.Y, root.ActualWidth, root.ActualHeight));
                context.DrawRectangle(new VisualBrush(stage) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(stage.RenderSize), Stretch = Stretch.Fill }, null, new Rect(bounds.Size));
            }
            var crop = new RenderTargetBitmap((int)bounds.Width, (int)bounds.Height, 96, 96, PixelFormats.Pbgra32);
            crop.Render(plate);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(crop));
            using var file = File.Create(Path.Combine(directory, $"frame-{frames++:0000}.png"));
            encoder.Save(file);
        };
        void Wait(double seconds)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            var stop = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            stop.Tick += (_, _) => { stop.Stop(); frame.Continue = false; };
            stop.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        void Pump(Task task)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }
        typeof(MainWindow).GetField("initializeStarted", flags)!.SetValue(window, true);
        int port; { var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); probe.Start(); port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        typeof(MainWindow).GetField("settings", flags)!.SetValue(window, new Settings
        {
            Provider = Providers.Grok, Port = port, DarkTheme = dark,
            Accounts =
            [
                new Account { Provider = Providers.Grok, Name = "Grok fixture", AccessToken = "fixture-access-only", RefreshToken = "fixture-refresh-only", TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds() },
                new Account { Provider = Providers.DeepSeek, Name = "DeepSeek fixture", Login = "fixture@example.test", Password = "fixture-password" },
                new Account { Provider = Providers.Qingyan, Name = "清言 fixture", RefreshToken = "fixture-only-refresh-token" }
            ]
        });
        foreach (var method in new[] { "ApplyCurrentTheme", "LoadSettings", "LoadAccounts", "ResetAccount", "UpdateState" }) Call(method);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -4000; window.Top = 0; window.Width = 1080; window.Height = 740;
        window.ShowActivated = false;
        window.Show();
        Call("SelectPage", 0);
        Wait(1.5);
        capture.Start();
        Wait(1.2);
        Pump((Task)typeof(MainWindow).GetMethod("StartServiceAsync", flags)!.Invoke(window, new object[] { false, 0 })!);
        Call("ShowCounts", 1284L, 1261L, 23L);
        Wait(1.5);
        Call("RequestPulse", 4, 0);
        Wait(2.5);
        Call("RequestPulse", 3, 1);
        Wait(3);
        Pump((Task)typeof(MainWindow).GetMethod("StopServiceAsync", flags)!.Invoke(window, null)!);
        Call("ShowCounts", 0L, 0L, 0L);
        Wait(2);
        typeof(MainWindow).GetField("startFailure", flags)!.SetValue(window, "fixture failure");
        Call("UpdateState");
        Wait(2);
        capture.Stop();
        Console.WriteLine($"RECORD: {frames} frames in {directory}");
        window.Hide();
    }

    // Renders the window in each service state with fictitious accounts. Starting, stopping and failure are set
    // through the window's own fields; running is real: a local Grok gateway with an unexpired fixture token,
    // which never contacts upstream. The counters shown while running are fixture numbers.
    private static void RenderStates(MainWindow window, FrameworkElement root, string directory, bool dark)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void Call(string method, params object[] parameters) => typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, parameters);
        void Set(string field, object? value) => typeof(MainWindow).GetField(field, flags)!.SetValue(window, value);
        void Render(string name, double width = 1080, double height = 740, double dpi = 96)
        {
            ((Panel)root).Background = window.Background;
            // At 150% and 200% the tree itself must see that DPI, so layout rounding and text use the real pixel grid
            // rather than 96-DPI pixels scaled up afterwards.
            VisualTreeHelper.SetRootDpi(root, new DpiScale(dpi / 96, dpi / 96));
            try
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (var element in Descendants(root).OfType<UIElement>()) element.InvalidateMeasure();
                    root.InvalidateMeasure();
                    root.Measure(new Size(width, height));
                    root.Arrange(new Rect(0, 0, width, height));
                    root.UpdateLayout();
                }
                var bitmap = new RenderTargetBitmap((int)(width * dpi / 96), (int)(height * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
                bitmap.Render(root);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(directory, name));
                encoder.Save(file);
            }
            finally { if (dpi != 96) VisualTreeHelper.SetRootDpi(root, new DpiScale(1, 1)); }
        }
        void Pump(Task task)
        {
            var frame = new System.Windows.Threading.DispatcherFrame();
            task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }
        Directory.CreateDirectory(directory);
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        int port; { var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); probe.Start(); port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop(); }
        var demo = new Settings
        {
            Provider = Providers.DeepAi,
            DarkTheme = dark,
            Port = port,
            Accounts =
            [
                new Account { Provider = Providers.DeepAi, Name = "主力开发账号", Login = "eve_dev", AccessToken = "fixture-deepai-preview-key-0000", Enabled = true },
                new Account { Provider = Providers.CodeBuddy, Name = "CodeBuddy 个人号", RefreshToken = "fixture-buddy-preview-token-0000", Enabled = true },
                new Account { Provider = Providers.Qingyan, Name = "清言一号", RefreshToken = "fixture-qingyan-preview-token-01", Enabled = true },
                new Account { Provider = Providers.Qingyan, Name = "清言二号", RefreshToken = "fixture-qingyan-preview-token-02", Enabled = true },
                new Account { Provider = Providers.Grok, Name = "xAI 开发者账号", AccessToken = "fixture-grok-preview-access", RefreshToken = "fixture-grok-preview-token-0000", TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds(), Enabled = true },
                new Account { Provider = Providers.DeepSeek, Name = "DeepSeek 主号", Login = "13800006223", Password = "fixture-password", DeviceId = "fixture-device", Enabled = true }
            ]
        };
        AccountDisplay.SessionQuotas[demo.Accounts[0].Id] = "240.0 Theos";
        Set("settings", demo);
        Call("ApplyCurrentTheme");
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount", "UpdateState" }) Call(method);
        Render("1-stopped.png");
        // Windows display scaling 150% and 200%: the same layout rasterised at 144 and 192 DPI.
        Render("8-stopped-150pct.png", dpi: 144);
        Render("9-stopped-200pct.png", dpi: 192);
        Set("busy", true); Call("UpdateState");
        Render("2-starting.png");
        Set("busy", false);
        Set("startFailure", "DeepAI Code 没有启用的账号，无法启动。"); Call("UpdateState");
        Render("6-error.png");
        Set("startFailure", null);

        demo.Provider = Providers.Grok;
        foreach (var method in new[] { "LoadSettings", "LoadAccounts", "ResetAccount" }) Call(method);
        Pump((Task)typeof(MainWindow).GetMethod("StartServiceAsync", flags)!.Invoke(window, new object[] { false, 0 })!);
        Call("ShowCounts", 1284L, 1261L, 23L);
        Render("3-running.png");
        // Request dots only exist in motion; place three along the line, the last one failed, to show what they look like.
        var dots = ((Canvas)window.FindName("PulseLayer")).Children.OfType<Grid>().Take(3).ToArray();
        var node = (FrameworkElement)window.FindName("LineNode");
        double bottom = Canvas.GetTop(node) + node.Height / 2;
        for (int k = 0; k < dots.Length; k++)
        {
            typeof(MainWindow).GetMethod("PaintPulse", flags)!.Invoke(window, new object[] { dots[k], k == 2 });
            ((TranslateTransform)dots[k].RenderTransform).Y = bottom - 7 - (bottom - 178) * (0.25 + 0.3 * k);
            dots[k].Opacity = 1;
        }
        Render("3b-running-request-dots.png");
        foreach (var dot in dots) dot.Opacity = 0;
        var ring = (System.Windows.Shapes.Shape)window.FindName("CorePressRing");
        ring.Visibility = Visibility.Visible;
        ring.StrokeDashOffset = ring.StrokeDashArray[0] * 0.4;
        Render("4-long-press.png");
        ring.Visibility = Visibility.Collapsed;
        Set("stopInProgress", true); Call("UpdateState");
        Render("5-stopping.png");
        Set("stopInProgress", false);
        Pump((Task)typeof(MainWindow).GetMethod("StopServiceAsync", flags)!.Invoke(window, null)!);
        Call("HideNotice");
        Render("7-minimum-920x560.png", 920, 560);
        AccountDisplay.SessionQuotas.Clear();
    }

    // Visible as far as the element tree goes (the checks never show the window, so IsVisible stays false).
    private static bool Shown(DependencyObject node)
    {
        for (DependencyObject? element = node; element != null; element = VisualTreeHelper.GetParent(element))
            if (element is UIElement { Visibility: not Visibility.Visible }) return false;
        return true;
    }

    private static IEnumerable<DependencyObject> Ancestors(DependencyObject node)
    {
        for (var parent = VisualTreeHelper.GetParent(node); parent != null; parent = VisualTreeHelper.GetParent(parent))
            yield return parent;
    }

    private static Brush Chip(string provider) => new ProviderChannelItem(provider, provider, 0, false).ChipBrush;

    private static Color Argb(uint value) => Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}

file sealed class StubJsonHandler(Func<System.Net.Http.HttpRequestMessage, string> responder) : System.Net.Http.HttpMessageHandler
{
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(responder(request), System.Text.Encoding.UTF8, "application/json")
        });
}

file sealed class TempDataScope : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "deepseek-desktop-ui-save-" + Guid.NewGuid().ToString("N"));
    private readonly string? previous = Environment.GetEnvironmentVariable("EVEPROXY_DATA_DIR");
    public TempDataScope() => Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", path);
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", previous);
        if (Directory.Exists(path)) Directory.Delete(path, true);
    }
}
