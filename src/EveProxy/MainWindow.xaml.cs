using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using EveProxy.Core;
using EveProxy.Gateway;

namespace EveProxy;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private Settings settings = new();
    private readonly EngineHost engine = new();
    private readonly ConcurrentQueue<string> logs = new();
    private readonly List<string> logHistory = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private TrayHost? tray;
    private bool busy, polling, quitting, initialized;
    private bool stopInProgress;
    private bool initializeStarted;
    private int stopRequests;
    private string? startFailure;
    private int editing = -1;
    private bool keyRevealed;
    private CancellationTokenSource? testCancellation;
    private PoolStatus? poolStatus;
    private readonly CancellationTokenSource updateCancellation = new();
    private bool checkingUpdates, startupUpdateChecked;
    private bool updating;
    private CancellationTokenSource? installUpdateCancellation;
    private DesktopRelease? availableRelease;
    private string updatePageUrl = UpdateFeed.ReleasesUrl;
    private bool loadingProvider;
    private CancellationTokenSource? grokLoginCancellation;
    private GrokLoginInput? grokLoginInput;
    private CancellationTokenSource? buddyOperationCancellation;
    private CancellationTokenSource? deepAiOperationCancellation;
    private DeepAiLoginInput? deepAiLoginInput;
    // Catalog cache per channel and account: every model with its cost, before the paid filter.
    private readonly Dictionary<string, ModelEntry[]> buddyModels = new();
    private ModelEntry[]? shownCatalog;
    private readonly Dictionary<Button, (object OriginalContent, int Sequence)> pendingCopyRestores = new();
    private bool copying;

    public MainWindow()
    {
        InitializeComponent();
        Motion = new MotionHost(this);
        InitializeCore();
        InitializeChannels();
        InitializeStarfield();
        FitToWorkArea();
        ApplyCurrentTheme();
        LoadSettings();
        LoadAccounts();
        ResetAccount();

        engine.Log += line => { if (logs.Count < 2000) logs.Enqueue(line); };
        engine.RefreshTokenChanged += (old, next) => Dispatcher.Invoke(() =>
        {
            var candidate = Clone();
            var account = candidate.Accounts.Single(a => a.Enabled && a.Provider == Providers.Qingyan && a.RefreshToken == old);
            account.RefreshToken = next;
            PrivateStorage.Save(candidate);
            ApplyRotatedSettings(candidate);
        });
        engine.GrokTokensChanged += (id, tokens) => Dispatcher.Invoke(() =>
        {
            var candidate = Clone();
            var account = candidate.Accounts.Single(a => a.Provider == Providers.Grok && a.Id == id);
            account.AccessToken = tokens.AccessToken;
            account.RefreshToken = tokens.RefreshToken;
            account.TokenExpiresAt = tokens.ExpiresAt;
            PrivateStorage.Save(candidate);
            ApplyRotatedSettings(candidate);
        });
        engine.BuddyTokensChanged += (id, tokens) => Dispatcher.Invoke(() => SaveBuddyTokens(settings.Provider, id, tokens));
        // Synchronous, as for rotated tokens: a failed save reaches the gateway, which logs it.
        engine.BuddyAccountRestricted += id => Dispatcher.Invoke(() => MarkBuddyRestricted(id));
        Loaded += (_, _) => { NameCaptionButtons(); Initialize(); };
        // The startup list can change outside the program (Task Manager, Settings, another copy), so it is re-read on return.
        RefreshStartupState();
        Activated += (_, _) => RefreshStartupState();
        timer.Tick += async (_, _) => await RefreshAsync();
    }

    internal void StartInTray()
    {
        new WindowInteropHelper(this).EnsureHandle();
        Initialize();
    }

    private void Initialize()
    {
        if (initializeStarted) return;
        initializeStarted = true;
        try
        {
            settings = PrivateStorage.Load();
            PrivateStorage.Save(settings);
            var runtime = Path.Combine(PrivateStorage.Root, "runtime");
            if (Directory.Exists(runtime))
                foreach (var dir in Directory.EnumerateDirectories(runtime))
                {
                    if (Guid.TryParseExact(Path.GetFileName(dir), "N", out _))
                        try { PrivateStorage.CleanRuntime(dir); } catch (IOException) { logs.Enqueue("历史运行目录未能清除，请停止其他后端实例后重试。"); }
                }
            initialized = true;
            ApplyCurrentTheme();
            LoadSettings(); LoadAccounts(); ResetAccount();
            AccountEditorCard.Visibility = Visibility.Collapsed;
            UpdateEmptyAccountsVisibility();
            tray = new TrayHost(() => Dispatcher.Invoke(ShowWindow), StopServiceAsync, QuitAsync);
            UpdateState(); timer.Start();
            var args = Environment.GetCommandLineArgs()[1..];
            bool resume = UpdateService.ConfirmRestart(args);
            try { UpdateService.CleanCompleted(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (ServiceLaunch.AfterUpdateResume(settings.ServiceDesired, resume) is bool desired) SaveServiceDesired(desired);
            if (ServiceLaunch.ShouldStart(settings.ServiceDesired, ServiceLaunch.Has(args, ServiceLaunch.StartServiceArgument), resume)) _ = StartServiceAsync(false);
            (Application.Current as App)?.ListenForStartRequests(() => Dispatcher.BeginInvoke(StartRequested));
            if (!startupUpdateChecked) { startupUpdateChecked = true; _ = CheckForUpdatesAsync(); }
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法读取或保护本机设置。为避免覆盖现有账号数据，程序将退出。\n\n" + ex.Message, "EveProxy", MessageBoxButton.OK, MessageBoxImage.Error);
            quitting = true; Application.Current.Shutdown();
        }
    }

    private void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); }

    // WPF-UI's caption buttons have no accessible names, so screen readers announced three unnamed buttons.
    private void NameCaptionButtons()
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(WindowTitleBar);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (node is FrameworkElement element && System.Windows.Automation.AutomationProperties.GetAutomationId(element) switch
            {
                "TitleBarMinimizeButton" => "最小化", "TitleBarMaximizeButton" => "最大化", "TitleBarCloseButton" => "关闭", "TitleBarHelpButton" => "帮助", _ => null
            } is string label)
                System.Windows.Automation.AutomationProperties.SetName(element, label);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) pending.Push(VisualTreeHelper.GetChild(node, i));
        }
    }

    // Small or highly scaled screens (e.g. 1366×768 at 125%) have less room than the default and minimum size;
    // keep the whole window, title bar buttons included, inside the work area.
    private void FitToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (area.Width <= 0 || area.Height <= 0) return;
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
    }

    private Settings Clone() => settings.Clone();
    private bool IsSigningIn => grokLoginCancellation != null || buddyOperationCancellation != null || deepAiOperationCancellation != null;
    private bool CanMutateConfig => !quitting && !engine.IsRunning && !busy && !stopInProgress && !updating && !IsSigningIn;

    private void ApplyCurrentTheme()
    {
        ThemePalette.Apply(settings.DarkTheme);
        WindowTitleBar.ApplicationTheme = settings.DarkTheme ? Wpf.Ui.Appearance.ApplicationTheme.Dark : Wpf.Ui.Appearance.ApplicationTheme.Light;
        WindowTitleBar.ButtonsForeground = ResourceBrush("EpSecondary");
        ThemeIcon.Symbol = settings.DarkTheme ? Wpf.Ui.Controls.SymbolRegular.WeatherSunny24 : Wpf.Ui.Controls.SymbolRegular.WeatherMoon24;
        // The button names the theme it switches to.
        ThemeLabel.Text = ThemePalette.Name(!settings.DarkTheme);
        // The stars are already faint in the day theme (400 at 35%); the layer dims them further (v3 §5.5).
        StarLayer.Opacity = settings.DarkTheme ? 1 : 0.6;
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        bool next = !settings.DarkTheme;
        settings.DarkTheme = next;
        ApplyCurrentTheme();
        UpdateState();
        if (initialized)
        {
            try
            {
                var candidate = Clone();
                candidate.DarkTheme = next;
                PrivateStorage.Save(candidate);
            }
            catch (Exception ex) { logs.Enqueue("未能保存主题偏好：" + ex.GetType().Name); }
        }
    }

    private string FormatDisplayedApiKey() =>
        keyRevealed || settings.ApiKey.Length <= 12
            ? settings.ApiKey
            : $"sk-local-••••{settings.ApiKey[^4..]}";

    private void ToggleKeyMask_Click(object sender, RoutedEventArgs e)
    {
        keyRevealed = !keyRevealed;
        ShowApiKey();
        KeyEyeIcon.Symbol = keyRevealed ? Wpf.Ui.Controls.SymbolRegular.EyeOff24 : Wpf.Ui.Controls.SymbolRegular.Eye24;
    }

    private void ShowApiKey()
    {
        ApiKeyBox.Text = FormatDisplayedApiKey();
        // On very narrow windows the revealed key is trimmed; hovering still shows it whole.
        ApiKeyBox.ToolTip = keyRevealed ? settings.ApiKey : null;
    }

    private void RefreshProviderChannelItems()
    {
        bool prev = loadingProvider;
        loadingProvider = true;
        try
        {
            var items = BuildChannelItems();
            ProviderBox.ItemsSource = items;
            var active = items.FirstOrDefault(i => i.IsActive) ?? items[0];
            ProviderBox.SelectedItem = active;
            ChannelTag.Text = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"CHANNEL {active.Position:00} /{items.Length:00}");
            UpdateSatellites(items);
            liveLoopsPending = true;
        }
        finally { loadingProvider = prev; }
    }

    private void LoadSettings()
    {
        loadingProvider = true;
        try
        {
            RefreshProviderChannelItems();
            GrokModelBox.ItemsSource = GrokProtocol.Models;
            GrokModelBox.SelectedItem = settings.GrokModel;
            ShowCatalogModels(buddyModels.TryGetValue(BuddyModelCacheKey(), out var models) ? models : null);
            BuddyModelBox.Text = settings.Model;
            QingyanThinkingBox.IsChecked = settings.QingyanThinking;
            QingyanReuseBox.IsChecked = settings.QingyanReuseConversation;
            BuddyPoolBox.IsChecked = settings.BuddyPool;
            BuddyRoundRobinBox.IsChecked = settings.BuddyRoundRobin;
        }
        finally { loadingProvider = false; }

        bool qingyan = settings.Provider == Providers.Qingyan;
        bool grok = settings.Provider == Providers.Grok;
        bool buddy = Providers.IsBuddy(settings.Provider);
        bool deepAi = settings.Provider == Providers.DeepAi;
        bool hasModelSelector = grok || buddy || deepAi;

        GrokModelPanel.Visibility = GrokCredentials.Visibility = grok ? Visibility.Visible : Visibility.Collapsed;
        BuddyModelPanel.Visibility = buddy || deepAi ? Visibility.Visible : Visibility.Collapsed;
        BuddyPoolPanel.Visibility = buddy ? Visibility.Visible : Visibility.Collapsed;
        BuddyRoundRobinRow.Visibility = buddy && settings.BuddyPool ? Visibility.Visible : Visibility.Collapsed;
        ModelHintRow.SetResourceReference(FrameworkElement.StyleProperty, hasModelSelector ? "EpRow" : "EpFirstRow");
        ModelHint.FontSize = hasModelSelector ? 12 : 13;
        ModelHint.SetResourceReference(TextBlock.ForegroundProperty, hasModelSelector ? "EpSecondary" : "EpText");
        QingyanOptionsPanel.Visibility = QingyanCredentials.Visibility = qingyan ? Visibility.Visible : Visibility.Collapsed;
        BuddyCredentials.Visibility = buddy ? Visibility.Visible : Visibility.Collapsed;
        DeepAiCredentials.Visibility = deepAi ? Visibility.Visible : Visibility.Collapsed;
        DeepSeekCredentials.Visibility = qingyan || grok || buddy || deepAi ? Visibility.Collapsed : Visibility.Visible;

        ChannelTitle.Text = settings.ProviderName;
        ChannelProtocolMeta.Text = ProviderTexts.ProtocolSummary(settings.Provider);
        ActiveProviderLabel.Text = settings.ProviderName;
        ActiveModelLabel.Text = settings.Model;

        BuddyLoginButton.Content = "登录 / 重新登录 " + settings.ProviderName;
        BuddyLoginHelp.Text = ProviderTexts.BuddyLoginHelp(settings.Provider);
        CredentialHelpButton.Content = ProviderTexts.CredentialHelpButtonLabel(settings.Provider);
        ModelHint.Text = ProviderTexts.ModelHint(settings);
        StartupHint.Text = ProviderTexts.StartupHint(settings.Provider);
        GuideStepsText.Text = ProviderTexts.GuideSteps(settings.Provider);
        EmptyAccountsText.Text = $"这个通道还没有账号。点击下方「+ 添加首个账号」，用{ProviderTexts.LoginShort(settings.Provider)}完成授权后即可启动。";
        if ((buddy || deepAi) && !buddyModels.ContainsKey(BuddyModelCacheKey()))
            BuddyModelsStatus.Text = ProviderTexts.InitialModelCatalogStatus(settings.Provider);

        PortBox.Text = settings.Port.ToString();
        StatusEndpoint.Text = $"127.0.0.1:{settings.Port}";
        QuotaBox.Text = settings.HourlyQuota.ToString();
        AccountDisplay.CurrentHourlyQuota = settings.HourlyQuota;
        if (AccountList.Items.Count > 0) RefreshAccountBadges();
        ProxyBox.Text = settings.ProxyUrl;
        SearchEnabled.IsChecked = settings.SearchEnabled;
        EndpointBox.Text = settings.BaseUrl;
        ShowApiKey();
        HintRootUrlText.Text = $"自动追加 /v1 的客户端请填 http://127.0.0.1:{settings.Port}";
        SnippetBox.Text =
            "$headers = @{ Authorization = 'Bearer <从顶栏复制的 Key>' }\n" +
            $"$body = @{{ model = '{settings.Model}'; messages = @(@{{ role = 'user'; content = '你好' }}); stream = $false }} | ConvertTo-Json -Depth 5\n" +
            $"Invoke-RestMethod '{settings.BaseUrl}/chat/completions' -Method Post -Headers $headers -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($body))";
    }

    private void Provider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The list follows the user's order, so the selected row names its channel rather than its index.
        if (!initialized || loadingProvider || ProviderBox.SelectedItem is not ProviderChannelItem selected) return;
        try
        {
            var candidate = Clone();
            candidate.Provider = selected.Provider;
            Save(candidate);
            ResetAccount();
            AccountEditorCard.Visibility = Visibility.Collapsed;
            UpdateEmptyAccountsVisibility();
            // A failed start belonged to the previous channel; the new one starts out stopped (§6).
            poolStatus = null; startFailure = null; CancelStartRetry();
            TestReply.Text = "尚未测试";
            UpdateState();
            BuddyModelsStatus.Text = ProviderTexts.InitialModelCatalogStatus(settings.Provider);
            Tell($"已切换到{settings.ProviderName}。原平台账号已保留；客户端模型请改为 {settings.Model}。");
        }
        catch (Exception ex) { LoadSettings(); Error(ex); }
    }

    private void GrokModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || loadingProvider || GrokModelBox.SelectedItem is not string model) return;
        try { var candidate = Clone(); candidate.GrokModel = model; Save(candidate); Tell("Grok 默认测试模型已保存；客户端请求可自行指定模型。"); }
        catch (Exception ex) { LoadSettings(); Error(ex); }
    }

    private void QingyanOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized || loadingProvider) return;
        try
        {
            var candidate = Clone();
            candidate.QingyanThinking = QingyanThinkingBox.IsChecked == true;
            candidate.QingyanReuseConversation = QingyanReuseBox.IsChecked == true;
            Save(candidate);
            Tell("清言通道参数已加密保存。");
        }
        catch (Exception ex) { LoadSettings(); Error(ex); }
    }

    private void BuddyPoolOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!initialized || loadingProvider) return;
        try
        {
            var candidate = Clone();
            candidate.BuddyPool = BuddyPoolBox.IsChecked == true;
            // Round robin belongs to the pool; turning the pool off also turns it off.
            candidate.BuddyRoundRobin = candidate.BuddyPool && BuddyRoundRobinBox.IsChecked == true;
            // The pool covers both Buddy platforms: turning it off keeps the first enabled account of each.
            var disabled = new List<string>();
            if (!candidate.BuddyPool)
                foreach (string provider in new[] { Providers.CodeBuddy, Providers.WorkBuddy })
                    foreach (var extra in candidate.Accounts.Where(a => a.Provider == provider && a.Enabled).Skip(1))
                    {
                        extra.Enabled = false;
                        disabled.Add($"{Providers.DisplayName(provider)}「{extra.Name}」");
                    }
            Save(candidate);
            Tell(!candidate.BuddyPool ? "号池已关闭：每个平台只启用一个账号。" + (disabled.Count > 0 ? $"已停用 {string.Join("、", disabled)}。" : "")
                : candidate.BuddyRoundRobin ? "号池已开启，轮询：每个请求换下一个账号。"
                : "号池已开启：一直用同一个账号，进入冷却后才换下一个。");
        }
        catch (Exception ex) { LoadSettings(); Error(ex); }
    }

    // 11140 during a request: the gateway has set the account aside; disable it here and keep the mark across restarts.
    // Runs on the gateway's request through Dispatcher.Invoke. It shows no dialog (the window may sit in the tray);
    // a failed save is thrown back to the gateway, which logs that the account still has to be disabled by hand.
    private void MarkBuddyRestricted(string id)
    {
        if (quitting) return;
        var candidate = Clone();
        var account = candidate.Accounts.FirstOrDefault(a => a.Id == id && Providers.IsBuddy(a.Provider));
        if (account == null) return;
        account.Enabled = false; account.BuddyRestricted = true;
        PrivateStorage.Save(candidate);
        ApplyRotatedSettings(candidate);
        Tell($"账号「{account.Name}」被上游限制（11140），已停用并标记为“受限需申诉”；号池暂停 30 分钟。");
    }

    private void Save(Settings candidate)
    {
        if (engine.IsRunning || busy || stopInProgress || IsSigningIn || updating)
            throw new InvalidOperationException("请先停止服务或完成当前登录、查询、更新，再修改配置。");
        PrivateStorage.Save(candidate);
        settings = candidate;
        LoadSettings();
        LoadAccounts();
    }

    private void Error(Exception ex)
    {
        var safe = LogRedactor.Redact(ex.Message, settings, "");
        Tell(safe);
        logs.Enqueue(safe);
        MessageBox.Show(this, safe, "EveProxy", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private Brush ResourceBrush(string key) => (Brush)Application.Current.Resources[key]!;

    private void UpdateState()
    {
        bool running = engine.IsRunning, ready = running && engine.IsReady;
        bool signingIn = IsSigningIn;
        bool editable = !running && !busy && !stopInProgress && !signingIn && !updating;

        StartButton.IsEnabled = editable;
        StartButton.Visibility = running || busy ? Visibility.Collapsed : Visibility.Visible;
        // A retry waiting after a failed automatic start can be cancelled with the stop button.
        bool retrying = startRetry != null && !running && !busy;
        StopButton.IsEnabled = (running || busy || retrying) && !stopInProgress;
        StopButton.Visibility = running || busy || retrying ? Visibility.Visible : Visibility.Collapsed;
        RunningLockBar.Visibility = running || busy ? Visibility.Visible : Visibility.Collapsed;

        ProviderBox.IsEnabled = GrokModelBox.IsEnabled = editable;
        BuddyModelBox.IsEnabled = SaveBuddyModelButton.IsEnabled = RefreshBuddyModelsButton.IsEnabled = editable;
        QingyanThinkingBox.IsEnabled = QingyanReuseBox.IsEnabled = editable;
        BuddyPoolBox.IsEnabled = BuddyRoundRobinBox.IsEnabled = editable;
        CancelBuddyOperationButton.Visibility = buddyOperationCancellation != null || deepAiOperationCancellation != null ? Visibility.Visible : Visibility.Collapsed;
        ProbeButton.IsEnabled = ready && !busy && !stopInProgress;
        TestButton.IsEnabled = ready && poolStatus?.HasUsableAccount == true && !busy && !stopInProgress && testCancellation == null;

        AccountEditor.IsEnabled = !running && !busy && !stopInProgress && !updating;
        SettingsEditor.IsEnabled = NewAccountButton.IsEnabled = DeleteAccountButton.IsEnabled = EmptyAccountsPanel.IsEnabled = editable;
        AccountList.IsEnabled = !running && !busy && !stopInProgress && !signingIn && !updating;
        SaveAccountButton.IsEnabled = AccountName.IsEnabled = AccountEnabled.IsEnabled = !signingIn;

        GrokLoginButton.IsEnabled = !signingIn;
        CancelGrokLoginButton.IsEnabled = grokLoginCancellation != null;
        BuddyLoginButton.IsEnabled = QueryBuddyBalanceButton.IsEnabled = !signingIn;
        CancelBuddyLoginButton.IsEnabled = buddyOperationCancellation != null;
        DeepAiLoginButton.IsEnabled = QueryDeepAiBalanceButton.IsEnabled = DeepAiApiKeyBox.IsEnabled = !signingIn;
        CancelDeepAiLoginButton.IsEnabled = deepAiOperationCancellation != null;

        DeepAiCodePanel.Visibility = deepAiOperationCancellation != null && deepAiLoginInput != null ? Visibility.Visible : Visibility.Collapsed;
        DeepAiAuthorizationCode.IsEnabled = SubmitDeepAiCodeButton.IsEnabled = deepAiOperationCancellation != null && deepAiLoginInput?.CanSubmit == true;
        GrokCodePanel.Visibility = grokLoginCancellation != null ? Visibility.Visible : Visibility.Collapsed;
        GrokAuthorizationCode.IsEnabled = SubmitGrokCodeButton.IsEnabled = grokLoginCancellation != null && grokLoginInput?.CanSubmit == true;

        DownloadUpdateButton.IsEnabled = availableRelease != null && !updating && !checkingUpdates && !signingIn && !busy && !stopInProgress;
        CheckUpdatesButton.IsEnabled = !checkingUpdates && !updating;
        CancelUpdateButton.Visibility = UpdateProgressBar.Visibility = updating ? Visibility.Visible : Visibility.Collapsed;

        ServiceStatus.Text = stopInProgress ? "停止中" : busy ? "正在启动" : ready ? poolStatus?.Title ?? "账号状态待确认" : running ? "初始化中" : startFailure != null ? (retrying ? "等待自动重试" : "自动启动失败") : "已停止";

        // The pill takes its tone from the same state as the core card, so "停止中" and "初始化中" are amber too.
        var visual = ServiceVisuals.Of(stopInProgress, busy, running, ready, startFailure != null);
        SetStatusTone(ServiceVisuals.Tone(visual, poolStatus is { HasUsableAccount: true, HasFailures: false }));

        ServiceDetail.Text = ready
            ? poolStatus?.Detail ?? "本地端口已启动，账号状态尚未确认；请等待状态读取或查看日志。"
            : busy ? "正在连接上游并初始化账号，最长等待 3 分钟；可随时停止。"
            : startFailure != null && retrying ? startFailure + " " + retryNote + "可点击“重新启动”立即重试，或点击“取消重试”保持停止。"
            : startFailure != null ? startFailure + " 修正后可点击“启动服务”重试。"
            : "服务已停止，账号和连接设置可修改。";
        ServiceDetail.ToolTip = ServiceDetail.Text;
        StartCaption.Text = startFailure != null && !running && !busy ? "重新启动" : "启动服务";
        StopCaption.Text = stopInProgress ? "停止中…" : retrying ? "取消重试" : "停止服务";
        tray?.SetStatus(ServiceStatus.Text);

        // The window's ServiceStates group switches every part that shows the visual state.
        if (visual != appliedVisual)
        {
            appliedVisual = visual;
            VisualStateManager.GoToElementState(ShellRoot, "Service" + visual, IsVisible);
            ApplyCoreVisual(visual, Motion.IsActive);
            // Also a handle that is pressed but not yet moved far enough to start dragging: it holds the pointer.
            if (dragItem != null) EndChannelDrag(commit: false);
            RefreshProviderChannelItems();
        }
        ApplyChannelVisual();
    }

    // Null until the first UpdateState, so the starting state is applied too.
    private ServiceVisual? appliedVisual;
    internal ServiceVisual ServiceState => appliedVisual ?? ServiceVisual.Stopped;

    // Continuous animations register here so they pause in the tray, when minimized or with animations turned off.
    internal MotionHost Motion { get; }

    private void SetStatusTone(string tone)
    {
        StatusPill.SetResourceReference(Border.BackgroundProperty, tone + "Bg");
        StatusPill.SetResourceReference(Border.BorderBrushProperty, tone + "Border");
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, tone + "Dot");
        ServiceStatus.SetResourceReference(TextBlock.ForegroundProperty, tone + "Text");
        ServiceDetail.SetResourceReference(TextBlock.ForegroundProperty, tone + "Text");
    }

    internal void SelectPage(int index)
    {
        Pages.SelectedIndex = index;
        NavWorkspace.IsChecked = index == 0;
        NavConnect.IsChecked = index == 1;
        NavLogs.IsChecked = index == 2;
        NavSettings.IsChecked = index == 3;
    }

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out int index))
            SelectPage(index);
    }

    // Screen readers and other UI Automation clients select a navigation item without a click.
    private void Navigate_Checked(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) Navigate_Click(sender, e);
    }

    private void JumpActiveProvider_Click(object sender, RoutedEventArgs e) => SelectPage(0);
    private void JumpLogs_Click(object sender, RoutedEventArgs e) => SelectPage(2);

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(PortBox.Text, out var port) || !int.TryParse(QuotaBox.Text, out var quota))
                throw new ArgumentException("端口和请求上限应填写整数。");
            var candidate = Clone();
            candidate.Port = port;
            candidate.HourlyQuota = quota;
            candidate.ProxyUrl = ProxyBox.Text.Trim();
            candidate.SearchEnabled = SearchEnabled.IsChecked == true;
            candidate.QingyanThinking = QingyanThinkingBox.IsChecked == true;
            candidate.QingyanReuseConversation = QingyanReuseBox.IsChecked == true;
            Save(candidate);
            Tell("连接设置已保存。");
        }
        catch (Exception ex) { Error(ex); }
    }

    private void RegenerateKey_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "重新生成后，所有客户端都需要更新 API Key。继续？", "重新生成 API Key", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { var candidate = Clone(); candidate.ApiKey = Settings.NewKey(); Save(candidate); Tell("新的本地 API Key 已加密保存，可直接从顶部栏复制。"); }
        catch (Exception ex) { Error(ex); }
    }

    private async Task CopyAsync(string value, string notice, Button? button = null)
    {
        if (copying) { Tell("正在等待剪贴板，请稍候。"); return; }
        copying = true;
        try
        {
            bool ok = await ClipboardWriter.CopyAsync(value, new WindowInteropHelper(this).EnsureHandle());
            Tell(ok ? notice : "剪贴板正被其他程序占用，未能完成复制。请稍后重试，或暂时关闭剪贴板管理工具。");
            if (ok && button != null)
                ShowCopyButtonFeedback(button);
        }
        catch (Exception) { Tell("复制未完成，请稍后重试。"); }
        finally { copying = false; }
    }

    // The label reads 「✓ 已复制」 for about 1.3 s (§8, Dur.CopyFeedback).
    internal void ShowCopyButtonFeedback(Button button, int delayMs = 1300)
    {
        bool hadPending = pendingCopyRestores.TryGetValue(button, out var existing);
        object original = hadPending ? existing.OriginalContent : button.Content;
        int seq = existing.Sequence + 1;
        pendingCopyRestores[button] = (original, seq);
        button.Content = "✓ 已复制";
        _ = RestoreButtonLabelAsync(button, original, seq, delayMs);
    }

    private async Task RestoreButtonLabelAsync(Button button, object original, int seq, int delayMs)
    {
        await Task.Delay(delayMs);
        if (pendingCopyRestores.TryGetValue(button, out var current) && current.Sequence == seq)
        {
            pendingCopyRestores.Remove(button);
            button.Content = original;
        }
    }

    private async void CopyUrl_Click(object sender, RoutedEventArgs e) => await CopyAsync(settings.BaseUrl, "API 地址已复制。", CopyUrlButton);
    private async void CopyKey_Click(object sender, RoutedEventArgs e) => await CopyAsync(settings.ApiKey, "API Key 已复制，请粘贴到客户端的 Key 设置中。", CopyKeyButton);
    private async void CopySnippet_Click(object sender, RoutedEventArgs e) => await CopyAsync(SnippetBox.Text, "终端自检命令已复制。", CopySnippetButton);
    // Shown and copied under this build's executable name.
    public static string SilentStartCommand => UpdatePackage.Executable + " --start-service --tray";
    private async void CopyCli_Click(object sender, RoutedEventArgs e) => await CopyAsync(SilentStartCommand, "静默启动参数已复制。", CopyCliButton);
    private async void CopyLogs_Click(object sender, RoutedEventArgs e) => await CopyAsync(LogsBox.Text, "日志已复制；对外分享前请检查是否含个人信息。", CopyLogsButton);

    private void LogFilter_TextChanged(object sender, TextChangedEventArgs e) => RenderLogHistory(scrollToEnd: true);

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        logs.Clear();
        logHistory.Clear();
        LogsBox.Clear();
        Tell("日志显示已清空。");
    }

    private bool ShouldAutoScrollLogs()
    {
        if (LogsBox.SelectionLength > 0) return false;
        if (LogsBox.ViewportHeight <= 0 || LogsBox.ExtentHeight <= LogsBox.ViewportHeight) return true;
        return LogsBox.VerticalOffset + LogsBox.ViewportHeight >= LogsBox.ExtentHeight - 4.0;
    }

    internal void AppendOrRenderLogs(IReadOnlyList<string> newLines, bool trimmed)
    {
        bool autoScroll = ShouldAutoScrollLogs();
        if (trimmed)
        {
            RenderLogHistory(autoScroll);
            return;
        }
        string keyword = LogFilterBox.Text.Trim();
        var matching = keyword.Length == 0
            ? newLines
            : newLines.Where(l => l.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matching.Count == 0) return;

        int selStart = LogsBox.SelectionStart, selLen = LogsBox.SelectionLength;
        string prefix = LogsBox.Text.Length > 0 && !LogsBox.Text.EndsWith('\n') ? "\n" : "";
        LogsBox.AppendText(prefix + string.Join('\n', matching) + "\n");
        if (selLen > 0 && (LogsBox.SelectionStart != selStart || LogsBox.SelectionLength != selLen))
            LogsBox.Select(selStart, selLen);
        if (autoScroll)
            LogsBox.ScrollToEnd();
    }

    internal void RenderLogHistory(bool scrollToEnd = true)
    {
        string keyword = LogFilterBox.Text.Trim();
        var filtered = keyword.Length == 0
            ? logHistory
            : logHistory.Where(l => l.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        LogsBox.Text = string.Join('\n', filtered) + (logHistory.Count > 0 ? "\n" : "");
        if (scrollToEnd)
            LogsBox.ScrollToEnd();
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) { try { Process.Start(new ProcessStartInfo(PrivateStorage.Root) { UseShellExecute = true }); } catch (Exception ex) { Error(ex); } }
    private void OpenReadme_Click(object sender, RoutedEventArgs e) { try { Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "README.md")) { UseShellExecute = true }); } catch (Exception ex) { Error(ex); } }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (quitting) return;
        e.Cancel = true;
        Hide();
    }

    private async void Exit_Click(object sender, RoutedEventArgs e) => await QuitAsync();

    private async Task QuitAsync()
    {
        if (quitting) return;
        quitting = true;
        CancelStartRetry();
        timer.Stop();
        testCancellation?.Cancel();
        updateCancellation.Cancel();
        grokLoginCancellation?.Cancel();
        buddyOperationCancellation?.Cancel();
        deepAiOperationCancellation?.Cancel();
        try { if (initialized) await engine.StopAsync(); }
        catch (Exception) { MessageBox.Show(this, "退出时未能完成运行文件清理，下次启动将再次尝试清理。", "EveProxy", MessageBoxButton.OK, MessageBoxImage.Information); }
        finally { tray?.Dispose(); engine.Dispose(); Application.Current.Shutdown(); }
    }
}
