using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using EveProxy.Core;
using EveProxy.Gateway;

namespace EveProxy;

public partial class MainWindow
{
    private bool suppressAccountSelection;

    private int FindAccountIndex(Account target) => settings.Accounts.FindIndex(a => a.Id == target.Id);

    internal void RefreshAccountBadges()
    {
        string? selectedId = (AccountList.SelectedItem as Account)?.Id;
        int prevEditing = editing;
        suppressAccountSelection = true;
        try
        {
            AccountList.Items.Refresh();
            if (selectedId != null)
                AccountList.SelectedItem = AccountList.Items.OfType<Account>().FirstOrDefault(a => a.Id == selectedId);
            editing = prevEditing;
        }
        finally { suppressAccountSelection = false; }
    }

    internal void ApplyRotatedSettings(Settings candidate)
    {
        string? editedId = editing >= 0 && editing < settings.Accounts.Count ? settings.Accounts[editing].Id : null;
        string? selectedId = (AccountList.SelectedItem as Account)?.Id;
        settings = candidate;
        suppressAccountSelection = true;
        try
        {
            LoadAccounts();
            if (selectedId != null)
                AccountList.SelectedItem = AccountList.Items.OfType<Account>().FirstOrDefault(a => a.Id == selectedId);
            editing = editedId != null ? settings.Accounts.FindIndex(a => a.Id == editedId) : -1;
        }
        finally { suppressAccountSelection = false; }
    }

    private void UpdateEmptyAccountsVisibility()
    {
        bool hasAccounts = AccountList.Items.Count > 0;
        EmptyAccountsPanel.Visibility = !hasAccounts && AccountEditorCard.Visibility != Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void LoadAccounts()
    {
        var accounts = settings.Accounts.Where(a => a.Provider == settings.Provider).ToList();
        AccountList.ItemsSource = null;
        AccountList.ItemsSource = accounts;
        AccountSummary.Text = $"{settings.ProviderName} · {accounts.Count} 个账号 · {accounts.Count(a => a.Enabled)} 个启用";
        RefreshProviderChannelItems();
        UpdateEmptyAccountsVisibility();
    }

    private void ResetAccount()
    {
        editing = -1;
        AccountList.SelectedIndex = -1;
        AccountEditorTitle.Text = "添加账号";
        DeleteAccountButton.Visibility = Visibility.Collapsed;
        AccountName.Text = "我的 " + settings.ProviderName;
        AccountLogin.Text = "";
        AccountPassword.Clear();
        AccountDevice.Clear();
        AccountToken.Clear();
        DeepAiApiKeyBox.Clear();
        DeepAiAuthorizationCode.Clear();
        AccountEnabled.IsChecked = true;
        GrokLoginStatus.Text = "尚未登录 Grok，请先填写名称后点击登录。";
        BuddyLoginStatus.Text = "请先填写账号名称，再点击登录，在官方网页完成授权。";
        BuddyBalanceStatus.Text = "积分余额尚未查询；查询不会领取奖励或发送对话。";
        DeepAiLoginStatus.Text = "请先填写账号名称，点击浏览器登录，或在下方手动填写 Api-Key 后点击保存账号。";
        DeepAiBalanceStatus.Text = "Theos 额度尚未查询；查询不会自动签到或发送对话。";
    }

    private void PopulateEditorForAccount(Account a)
    {
        int idx = FindAccountIndex(a);
        editing = idx;
        if (idx >= 0) a = settings.Accounts[idx];
        AccountEditorTitle.Text = "编辑账号";
        DeleteAccountButton.Visibility = Visibility.Visible;
        AccountName.Text = a.Name;
        AccountLogin.Text = a.Login;
        AccountPassword.Clear();
        AccountDevice.Clear();
        AccountToken.Clear();
        DeepAiApiKeyBox.Clear();
        DeepAiAuthorizationCode.Clear();
        AccountEnabled.IsChecked = a.Enabled;
        GrokLoginStatus.Text = a.Provider == Providers.Grok && a.RefreshToken.Length > 0 ? "已保存 Grok 授权。启动时按需刷新；实际模型权限和额度请单独测试。" : "尚未登录 Grok。";
        BuddyLoginStatus.Text = Providers.IsBuddy(a.Provider) && a.RefreshToken.Length > 0 ? $"已保存{Providers.DisplayName(a.Provider)}授权；启动时按需刷新，实际模型权限请发送测试消息确认。" : "尚未完成浏览器授权。";
        BuddyBalanceStatus.Text = AccountDisplay.SessionQuotas.TryGetValue(a.Id, out var q1) ? $"最近查询：{q1}" : "所选账号的积分余额尚未查询。";
        DeepAiLoginStatus.Text = a.Provider == Providers.DeepAi && a.AccessToken.Length > 0 ? "已保存 DeepAI Code Api-Key；可获取模型目录、查询 Theos 额度或启动本地服务。" : "尚未完成 DeepAI Code 登录或填写 Api-Key。";
        DeepAiBalanceStatus.Text = AccountDisplay.SessionQuotas.TryGetValue(a.Id, out var q2) ? $"最近查询：{q2}" : "所选账号的 Theos 额度尚未查询；查询不会自动签到或发送对话。";
        AccountEditorCard.Visibility = Visibility.Visible;
        UpdateEmptyAccountsVisibility();
    }

    private void AccountList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressAccountSelection || AccountList.SelectedItem is not Account a) return;
        PopulateEditorForAccount(a);
    }

    private void NewAccount_Click(object sender, RoutedEventArgs e)
    {
        ResetAccount();
        AccountEditorCard.Visibility = Visibility.Visible;
        UpdateEmptyAccountsVisibility();
        AccountName.Focus();
    }

    private void CloseEditor_Click(object sender, RoutedEventArgs e)
    {
        ResetAccount();
        AccountEditorCard.Visibility = Visibility.Collapsed;
        UpdateEmptyAccountsVisibility();
    }

    private void RowEditAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Account a })
        {
            int idx = FindAccountIndex(a);
            if (idx < 0) return;
            var current = settings.Accounts[idx];
            suppressAccountSelection = true;
            try { AccountList.SelectedItem = AccountList.Items.OfType<Account>().FirstOrDefault(x => x.Id == current.Id); }
            finally { suppressAccountSelection = false; }
            PopulateEditorForAccount(current);
        }
    }

    private void RowToggleAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: Account target } box) return;
        int idx = FindAccountIndex(target);
        if (!CanMutateConfig)
        {
            box.IsChecked = idx >= 0 ? settings.Accounts[idx].Enabled : target.Enabled;
            Tell("请先停止服务或完成当前登录、更新操作，再启用或停用账号。");
            return;
        }
        try
        {
            if (idx < 0) return;
            string? editedId = AccountEditorCard.Visibility == Visibility.Visible && editing >= 0 && editing < settings.Accounts.Count
                ? settings.Accounts[editing].Id
                : null;
            var candidate = Clone();
            bool next = !candidate.Accounts[idx].Enabled;
            if (next && !AllowsSeveralEnabled(settings))
            {
                foreach (var other in candidate.Accounts.Where(a => a.Provider == settings.Provider))
                    other.Enabled = false;
            }
            candidate.Accounts[idx].Enabled = next;
            // Enabling a restricted account by hand means the user dealt with the restriction (for example an appeal).
            if (next) candidate.Accounts[idx].BuddyRestricted = false;
            string displayName = candidate.Accounts[idx].Name;
            Save(candidate);
            if (editedId != null)
            {
                editing = settings.Accounts.FindIndex(a => a.Id == editedId);
                if (editing >= 0)
                {
                    AccountEnabled.IsChecked = settings.Accounts[editing].Enabled;
                    suppressAccountSelection = true;
                    try { AccountList.SelectedItem = AccountList.Items.OfType<Account>().FirstOrDefault(a => a.Id == editedId); }
                    finally { suppressAccountSelection = false; }
                }
            }
            Tell(next ? $"已启用账号「{displayName}」。" : $"已停用账号「{displayName}」。");
        }
        catch (Exception ex) { LoadAccounts(); Error(ex); }
    }

    private void RowDeleteAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Account target }) return;
        int idx = FindAccountIndex(target);
        if (idx < 0) return;
        string displayName = settings.Accounts[idx].Name;
        if (MessageBox.Show(this, $"从本机删除账号「{displayName}」的加密保存信息？", "删除账号", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            string? editedId = AccountEditorCard.Visibility == Visibility.Visible && editing >= 0 && editing < settings.Accounts.Count
                ? settings.Accounts[editing].Id
                : null;
            var candidate = Clone();
            candidate.Accounts.RemoveAt(idx);
            Save(candidate);
            if (editedId != null && editedId != target.Id)
            {
                editing = settings.Accounts.FindIndex(a => a.Id == editedId);
                suppressAccountSelection = true;
                try { AccountList.SelectedItem = AccountList.Items.OfType<Account>().FirstOrDefault(a => a.Id == editedId); }
                finally { suppressAccountSelection = false; }
            }
            else
            {
                ResetAccount();
                AccountEditorCard.Visibility = Visibility.Collapsed;
                UpdateEmptyAccountsVisibility();
            }
            Tell("账号已从本机删除。");
        }
        catch (Exception ex) { Error(ex); }
    }

    private async void RowQueryQuota_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Account target }) return;
        int idx = FindAccountIndex(target);
        if (idx < 0) return;
        var current = settings.Accounts[idx];
        if (current.Provider == Providers.DeepAi) await QueryDeepAiBalanceAsync(current.Id);
        else if (Providers.IsBuddy(current.Provider)) await QueryBuddyBalanceAsync(current.Id);
    }

    private void SaveAccount_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var candidate = Clone();
            var old = editing >= 0 ? candidate.Accounts[editing] : null;
            string deepAiKey = DeepAiApiKeyBox.Password.Trim();
            if (settings.Provider == Providers.DeepAi && deepAiKey.Length > 0 && (deepAiKey.Length is < 16 or > 512 || deepAiKey.Any(c => c < 33 || c > 126)))
                throw new ArgumentException("DeepAI Code Api-Key 格式无效（应为不含空格的 16–512 位 ASCII 字符）。");
            string access = settings.Provider == Providers.DeepAi && deepAiKey.Length > 0 ? deepAiKey : old?.AccessToken ?? "";
            string login = settings.Provider == Providers.DeepAi ? (deepAiKey.Length > 0 && old?.AccessToken != deepAiKey ? "" : old?.Login ?? "") : AccountLogin.Text.Trim();
            bool enable = AccountEnabled.IsChecked == true;
            if (enable && !AllowsSeveralEnabled(settings))
            {
                for (int i = 0; i < candidate.Accounts.Count; i++)
                    if (i != editing && candidate.Accounts[i].Provider == settings.Provider)
                        candidate.Accounts[i].Enabled = false;
            }
            var value = new Account
            {
                Id = old?.Id ?? Guid.NewGuid().ToString("N"),
                AccessToken = access,
                TokenExpiresAt = old?.TokenExpiresAt ?? 0,
                Provider = settings.Provider,
                RefreshToken = AccountToken.Password.Length > 0 ? AccountToken.Password.Trim() : old?.RefreshToken ?? "",
                Name = AccountName.Text.Trim(),
                Login = login,
                Password = AccountPassword.Password.Length > 0 ? AccountPassword.Password : old?.Password ?? "",
                DeviceId = AccountDevice.Password.Length > 0 ? AccountDevice.Password.Trim() : old?.DeviceId ?? "",
                Enabled = enable
            };
            if (old != null)
            {
                value.BuddyUserId = old.BuddyUserId;
                value.BuddyDomain = old.BuddyDomain;
                value.BuddyEnterpriseId = old.BuddyEnterpriseId;
                value.BuddyAccountType = old.BuddyAccountType;
                value.BuddyRefreshExpiresAt = old.BuddyRefreshExpiresAt;
                value.BuddyRestricted = !enable && old.BuddyRestricted;
            }
            if (value.Name.Length == 0) throw new ArgumentException("请填写账号名称。");
            if (settings.Provider == Providers.DeepSeek && old != null && old.Login != value.Login && (AccountPassword.Password.Length == 0 || AccountDevice.Password.Length == 0))
                throw new ArgumentException("更换登录名时，请同时填写该账号的密码和 device_id。");
            if (editing >= 0) candidate.Accounts[editing] = value; else candidate.Accounts.Add(value);
            if (settings.Provider == Providers.DeepAi && deepAiKey.Length > 0 && old?.AccessToken != deepAiKey)
                buddyModels.Remove(Providers.DeepAi + ":" + value.Id);
            Save(candidate);
            ResetAccount();
            AccountEditorCard.Visibility = Visibility.Collapsed;
            UpdateEmptyAccountsVisibility();
            Tell("账号已加密保存。启动服务后可查看账号池状态。");
        }
        catch (Exception ex) { Error(ex); }
    }

    private void DeleteAccount_Click(object sender, RoutedEventArgs e)
    {
        if (editing < 0 || editing >= settings.Accounts.Count) { Tell("请先选择账号。"); return; }
        if (MessageBox.Show(this, "从本机删除选中账号的保存信息？", "删除账号", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            var candidate = Clone();
            candidate.Accounts.RemoveAt(editing);
            Save(candidate);
            ResetAccount();
            AccountEditorCard.Visibility = Visibility.Collapsed;
            UpdateEmptyAccountsVisibility();
            Tell("账号已从本机删除。");
        }
        catch (Exception ex) { Error(ex); }
    }

    private void DeviceHelp_Click(object sender, RoutedEventArgs e)
    {
        GuideExpander.IsExpanded = true;
        GuideExpander.BringIntoView();
    }

    private void SaveBuddyModel_Click(object sender, RoutedEventArgs e)
    {
        if (!Providers.IsBuddy(settings.Provider) && settings.Provider != Providers.DeepAi) return;
        try
        {
            var candidate = Clone(); string model = BuddyModelBox.Text.Trim();
            if (candidate.Provider == Providers.CodeBuddy) candidate.CodeBuddyModel = model;
            else if (candidate.Provider == Providers.WorkBuddy) candidate.WorkBuddyModel = model;
            else candidate.DeepAiModel = model;
            Save(candidate); Tell("默认测试模型已保存；客户端请求仍可自行指定当前账号有权限的模型。");
        }
        catch (Exception ex) { Error(ex); }
    }

    // DeepSeek and Qingyan always run several accounts; CodeBuddy / WorkBuddy only with the pool on.
    private static bool AllowsSeveralEnabled(Settings value) =>
        value.Provider is Providers.DeepSeek or Providers.Qingyan || Providers.IsBuddy(value.Provider) && value.BuddyPool;

    private bool CanStartBuddyOperation() => Providers.IsBuddy(settings.Provider) && CanMutateConfig;
    private bool CanStartDeepAiOperation() => settings.Provider == Providers.DeepAi && CanMutateConfig;
    private Func<HttpClient>? ProviderHttpFactory { get; set; }
    private string BuddyModelCacheKey() => settings.Provider + ":" + settings.Accounts.FirstOrDefault(a => a.Provider == settings.Provider && a.Enabled)?.Id;

    // The dropdown hides only models the catalog marks as paid; unstated ones stay listed, and the
    // model name already typed in is kept even when the filter hides it.
    private void ShowCatalogModels(ModelEntry[]? catalog)
    {
        shownCatalog = catalog;
        string typed = BuddyModelBox.Text;
        BuddyModelBox.ItemsSource = catalog == null ? new[] { settings.Model }
            : catalog.Where(model => HidePaidModelsBox.IsChecked != true || model.Cost != ModelCost.Paid).Select(model => model.Id).ToArray();
        BuddyModelBox.Text = typed;
    }

    private void HidePaidModels_Changed(object sender, RoutedEventArgs e) => ShowCatalogModels(shownCatalog);
    private HttpClient CreateProviderHttp() => ProviderHttpFactory != null ? ProviderHttpFactory() : GatewayHttp.CreateClient(settings.ProxyUrl, TimeSpan.FromSeconds(30));
    private static Task OpenBrowserAsync(Uri url) { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); return Task.CompletedTask; }

    private void SaveBuddyTokens(string provider, string id, BuddyTokens tokens)
    {
        var candidate = Clone();
        var account = candidate.Accounts.Single(a => a.Provider == provider && a.Id == id);
        tokens.Apply(account);
        PrivateStorage.Save(candidate);
        ApplyRotatedSettings(candidate);
    }

    private Account BuddyQueryAccount(bool selected, string? explicitId = null)
    {
        var candidate = Clone();
        var account = explicitId != null
            ? candidate.Accounts.FirstOrDefault(a => a.Provider == settings.Provider && a.Id == explicitId)
            : selected && editing >= 0 && editing < candidate.Accounts.Count && candidate.Accounts[editing].Provider == settings.Provider
                ? candidate.Accounts[editing]
                : candidate.Accounts.FirstOrDefault(a => a.Provider == settings.Provider && a.Enabled);
        if (account == null || account.RefreshToken.Length < 16)
            throw new ArgumentException(explicitId != null ? "该账号尚未完成浏览器授权，请先编辑账号并完成登录。" : "请先完成当前通道的浏览器授权，并启用一个账号。");
        return account;
    }

    private async void BuddyLogin_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartBuddyOperation()) return;
        string name = AccountName.Text.Trim(), provider = settings.Provider;
        if (name.Length == 0) { Tell("请先填写账号名称。"); return; }
        int index = editing; bool enabled = AccountEnabled.IsChecked == true;
        if (enabled && !settings.BuddyPool && settings.Accounts.Where((_, i) => i != index).Any(a => a.Provider == provider && a.Enabled)) { Tell("号池未开启，请先停用当前平台的其他账号，或在“模型与通道参数”中打开号池，再登录新的启用账号。"); return; }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        buddyOperationCancellation = cancellation; UpdateState(); BuddyLoginStatus.Text = "正在打开官方登录页，请在浏览器完成授权；最长等待 5 分钟。";
        try
        {
            using var http = CreateProviderHttp();
            var tokens = await new BuddyOAuth(http, provider).LoginAsync(OpenBrowserAsync, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested(); if (quitting) return;
            var candidate = Clone(); var account = index >= 0 ? candidate.Accounts[index] : new Account { Provider = provider };
            if (account.Provider != provider) throw new InvalidOperationException("账号平台已变化，请重新登录。");
            account.Name = name; account.Enabled = enabled; tokens.Apply(account);
            if (enabled) account.BuddyRestricted = false;
            if (index < 0) candidate.Accounts.Add(account);
            PrivateStorage.Save(candidate); settings = candidate; buddyModels.Remove(BuddyModelCacheKey());
            LoadSettings(); LoadAccounts(); AccountList.SelectedItem = account;
            BuddyLoginStatus.Text = "授权已加密保存，可以关闭浏览器。请刷新模型目录，再启动服务发送测试消息。";
            BuddyModelsStatus.Text = "授权已更新，请重新获取当前账号的模型目录。";
            Tell("浏览器授权已保存；尚未发送模型对话。");
        }
        catch (OperationCanceledException) { if (!quitting) { BuddyLoginStatus.Text = "登录已取消或超时，原有授权保持不变。"; Tell(BuddyLoginStatus.Text); } }
        catch (Exception ex) { if (!quitting) { BuddyLoginStatus.Text = "登录未完成或授权未能保存，原有设置保持不变。"; Error(ex); } }
        finally { buddyOperationCancellation = null; if (!quitting) UpdateState(); }
    }

    private async void RefreshBuddyModels_Click(object sender, RoutedEventArgs e)
    {
        if (settings.Provider == Providers.DeepAi) { await RefreshDeepAiModelsAsync(); return; }
        if (!CanStartBuddyOperation()) return;
        Account account;
        try { account = BuddyQueryAccount(false); } catch (Exception ex) { Error(ex); return; }
        string provider = settings.Provider;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        buddyOperationCancellation = cancellation; UpdateState(); BuddyModelsStatus.Text = "正在读取当前账号模型目录，不发送对话…";
        try
        {
            using var http = CreateProviderHttp();
            var client = new BuddyClient(http, account, (id, tokens) => Dispatcher.Invoke(() => SaveBuddyTokens(provider, id, tokens)));
            var models = await client.FetchModelsAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested(); if (quitting) return;
            var catalog = models.DistinctBy(model => model.Id, StringComparer.Ordinal).Select(model => new ModelEntry(model.Id, model.Cost)).ToArray();
            if (catalog.Length == 0) throw new InvalidOperationException("账号没有返回可用模型，未替换当前测试模型。");
            buddyModels[provider + ":" + account.Id] = catalog; ShowCatalogModels(catalog);
            var gated = models.Where(model => model.Cost == ModelCost.Paid).Select(model => $"{model.Id}（{model.Tier}）").Distinct(StringComparer.Ordinal).ToArray();
            var badged = models.Where(model => model.Tier != null && model.Cost != ModelCost.Paid).Select(model => $"{model.Id}（{model.Tier}）").Distinct(StringComparer.Ordinal).ToArray();
            BuddyModelsStatus.Text = $"已读取 {catalog.Length} 个模型；选择后点击“保存模型”。目录不按账号套餐过滤，不代表每个模型都能调用。" + ModelCosts.Summary(catalog)
                + (gated.Length == 0 ? "" : $"以下模型有套餐限制，免费账号调用会报 11158：{string.Join("、", gated)}。")
                + (badged.Length == 0 ? "" : $"以下模型带有其他角标，未判定是否付费：{string.Join("、", badged)}。");
            Tell("账号模型目录已读取，未发送模型对话。");
        }
        catch (OperationCanceledException) { if (!quitting) BuddyModelsStatus.Text = "模型查询已取消或超时，原有目录和测试模型保留。"; }
        catch (Exception ex) { if (!quitting) { BuddyModelsStatus.Text = "模型目录读取失败，原有目录和测试模型保留。"; Error(ex); } }
        finally { buddyOperationCancellation = null; if (!quitting) UpdateState(); }
    }

    private async void QueryBuddyBalance_Click(object sender, RoutedEventArgs e) => await QueryBuddyBalanceAsync(null);

    private bool ShouldUpdateEditorStatusFor(string accountId, string? explicitId) =>
        explicitId == null || AccountEditorCard.Visibility != Visibility.Visible || (editing >= 0 && editing < settings.Accounts.Count && settings.Accounts[editing].Id == accountId);

    private async Task QueryBuddyBalanceAsync(string? explicitId)
    {
        if (!CanStartBuddyOperation()) return;
        Account account;
        try { account = BuddyQueryAccount(true, explicitId); } catch (Exception ex) { Error(ex); return; }
        string provider = settings.Provider;
        bool syncEditorStatus = ShouldUpdateEditorStatusFor(account.Id, explicitId);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        buddyOperationCancellation = cancellation; UpdateState();
        if (syncEditorStatus) BuddyBalanceStatus.Text = "正在读取所选账号的积分余额…";
        else Tell($"正在读取账号「{account.Name}」的积分余额…");
        try
        {
            using var http = CreateProviderHttp();
            var client = new BuddyClient(http, account, (id, tokens) => Dispatcher.Invoke(() => SaveBuddyTokens(provider, id, tokens)));
            var balance = await client.FetchBalanceAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested(); if (quitting) return;
            string summary = $"{balance.Credits:0.####} 积分 · {balance.ActivePackages} 资源包";
            AccountDisplay.SessionQuotas[account.Id] = summary;
            RefreshAccountBadges();
            if (ShouldUpdateEditorStatusFor(account.Id, explicitId))
                BuddyBalanceStatus.Text = $"账号「{account.Name}」：{balance.Credits:0.####} 积分；{balance.ActivePackages} 个有效资源包；查询于 {balance.CheckedAt.ToLocalTime():MM-dd HH:mm}。";
            Tell($"积分余额已读取（{summary}），未领取奖励或发送对话。");
        }
        catch (OperationCanceledException) { if (!quitting) { if (ShouldUpdateEditorStatusFor(account.Id, explicitId)) BuddyBalanceStatus.Text = "积分查询已取消或超时，余额未确认。"; Tell("积分查询已取消或超时，余额未确认。"); } }
        catch (Exception ex) { if (!quitting) { if (ShouldUpdateEditorStatusFor(account.Id, explicitId)) BuddyBalanceStatus.Text = "积分余额读取失败，余额未确认。"; Error(ex); } }
        finally { buddyOperationCancellation = null; if (!quitting) UpdateState(); }
    }

    private void CancelBuddyLogin_Click(object sender, RoutedEventArgs e) { buddyOperationCancellation?.Cancel(); deepAiOperationCancellation?.Cancel(); }

    private Account DeepAiQueryAccount(bool selected, string? explicitId = null)
    {
        var candidate = Clone();
        var account = explicitId != null
            ? candidate.Accounts.FirstOrDefault(a => a.Provider == Providers.DeepAi && a.Id == explicitId)
            : selected && editing >= 0 && editing < candidate.Accounts.Count && candidate.Accounts[editing].Provider == Providers.DeepAi
                ? candidate.Accounts[editing]
                : candidate.Accounts.SingleOrDefault(a => a.Provider == Providers.DeepAi && a.Enabled);
        if (account == null || account.AccessToken.Length < 16)
            throw new ArgumentException(explicitId != null ? "该账号尚未配置有效 Api-Key，请先编辑账号完成登录或填写 Api-Key。" : "请先完成 DeepAI Code 浏览器登录或保存有效 Api-Key，并启用一个账号。");
        return account;
    }

    private async void DeepAiLogin_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartDeepAiOperation()) return;
        string name = AccountName.Text.Trim();
        if (name.Length == 0) { Tell("请先填写账号名称。"); return; }
        int index = editing; bool enabled = AccountEnabled.IsChecked == true;
        if (enabled && settings.Accounts.Where((_, i) => i != index).Any(a => a.Provider == Providers.DeepAi && a.Enabled)) { Tell("请先停用其他 DeepAI Code 账号，再登录新的启用账号。"); return; }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        deepAiOperationCancellation = cancellation; UpdateState(); DeepAiLoginStatus.Text = "正在打开 DeepAI 官方登录页，请在浏览器完成授权；最长等待 5 分钟。";
        try
        {
            using var http = CreateProviderHttp();
            var credentials = await new DeepAiOAuth(http).LoginAsync(OpenBrowserAsync, cancellation.Token, input =>
            {
                deepAiLoginInput = input; UpdateState();
                DeepAiLoginStatus.Text = "请在浏览器完成授权；若未自动跳回，可将回调地址中的 code 粘贴到下方。最长等待 5 分钟。";
            });
            cancellation.Token.ThrowIfCancellationRequested(); if (quitting) return;
            var candidate = Clone(); var account = index >= 0 ? candidate.Accounts[index] : new Account { Provider = Providers.DeepAi };
            if (account.Provider != Providers.DeepAi) throw new InvalidOperationException("账号平台已变化，请重新登录。");
            account.Name = name; account.Enabled = enabled; credentials.Apply(account);
            if (index < 0) candidate.Accounts.Add(account);
            PrivateStorage.Save(candidate); settings = candidate; buddyModels.Remove(BuddyModelCacheKey());
            LoadSettings(); LoadAccounts(); AccountList.SelectedItem = account;
            DeepAiLoginStatus.Text = "DeepAI Code Api-Key 已加密保存，可以关闭浏览器。请刷新模型目录，再启动服务发送测试消息。";
            BuddyModelsStatus.Text = "授权已更新，请重新获取 DeepAI Code 模型目录。";
            Tell("DeepAI Code 授权已保存；尚未发送模型对话或签到。");
        }
        catch (OperationCanceledException) { if (!quitting) { DeepAiLoginStatus.Text = "登录已取消或超时，原有凭据保持不变。"; Tell(DeepAiLoginStatus.Text); } }
        catch (Exception ex) { if (!quitting) { DeepAiLoginStatus.Text = "登录未完成或凭据未能保存，原有设置保持不变。"; Error(ex); } }
        finally { deepAiLoginInput = null; DeepAiAuthorizationCode.Clear(); deepAiOperationCancellation = null; if (!quitting) UpdateState(); }
    }

    private void SubmitDeepAiCode_Click(object sender, RoutedEventArgs e)
    {
        bool accepted = deepAiLoginInput?.SubmitCode(DeepAiAuthorizationCode.Password) == true;
        DeepAiAuthorizationCode.Clear();
        DeepAiLoginStatus.Text = accepted ? "正在换取并保存 DeepAI Code Api-Key，请稍候。" : "未能提交，请粘贴本次登录回调中的完整 code；过期后需重新登录。";
        UpdateState();
    }

    private void CancelDeepAiLogin_Click(object sender, RoutedEventArgs e) => deepAiOperationCancellation?.Cancel();

    private async Task RefreshDeepAiModelsAsync()
    {
        if (!CanStartDeepAiOperation()) return;
        Account account;
        try { account = DeepAiQueryAccount(false); } catch (Exception ex) { Error(ex); return; }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        deepAiOperationCancellation = cancellation; UpdateState(); BuddyModelsStatus.Text = "正在读取 DeepAI Code 模型目录，不发送对话或签到…";
        try
        {
            using var http = CreateProviderHttp();
            var models = await new DeepAiClient(http, account).FetchModelsAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested(); if (quitting) return;
            var catalog = models.DistinctBy(model => model.Id, StringComparer.Ordinal).Select(model => new ModelEntry(model.Id, model.Cost)).ToArray();
            if (catalog.Length == 0) throw new InvalidOperationException("DeepAI Code 没有返回可用模型，未替换当前测试模型。");
            buddyModels[Providers.DeepAi + ":" + account.Id] = catalog; ShowCatalogModels(catalog);
            var responsesOnly = models.Where(m => m.IsResponsesOnly).Select(m => m.Id).Distinct(StringComparer.Ordinal).ToArray();
            int imageCount = models.DistinctBy(m => m.Id, StringComparer.Ordinal).Count(m => m.SupportsImages == true);
            BuddyModelsStatus.Text = $"已读取 {catalog.Length} 个模型（{imageCount} 个声明支持图片输入）；选择后点击“保存模型”。" + ModelCosts.Summary(catalog)
                + (responsesOnly.Length == 0 ? "" : $"以下模型仅支持 /v1/responses：{string.Join("、", responsesOnly)}。");
            Tell("DeepAI Code 模型目录已读取，未发送模型对话或签到。");
        }
        catch (OperationCanceledException) { if (!quitting) BuddyModelsStatus.Text = "模型查询已取消或超时，原有目录和测试模型保留。"; }
        catch (Exception ex) { if (!quitting) { BuddyModelsStatus.Text = "模型目录读取失败，原有目录和测试模型保留。"; Error(ex); } }
        finally { deepAiOperationCancellation = null; if (!quitting) UpdateState(); }
    }

    private async void QueryDeepAiBalance_Click(object sender, RoutedEventArgs e) => await QueryDeepAiBalanceAsync(null);

    private async Task QueryDeepAiBalanceAsync(string? explicitId)
    {
        if (!CanStartDeepAiOperation()) return;
        Account account;
        try { account = DeepAiQueryAccount(true, explicitId); } catch (Exception ex) { Error(ex); return; }
        bool syncEditorStatus = ShouldUpdateEditorStatusFor(account.Id, explicitId);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        deepAiOperationCancellation = cancellation; UpdateState();
        if (syncEditorStatus) DeepAiBalanceStatus.Text = "正在读取所选账号的 Theos 额度…";
        else Tell($"正在读取账号「{account.Name}」的 Theos 额度…");
        try
        {
            using var http = CreateProviderHttp();
            var balance = await new DeepAiClient(http, account).FetchBalanceAsync(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested(); if (quitting) return;
            string refreshNote = "";
            if (!string.IsNullOrEmpty(balance.RefreshAt))
                refreshNote = DateTimeOffset.TryParse(balance.RefreshAt, out var refresh) ? $"；刷新时间 {refresh.ToLocalTime():MM-dd HH:mm}" : $"；刷新时间 {balance.RefreshAt}";
            string summary = $"{balance.Balance:0.####} Theos";
            string laneNote = balance.LaneDrift ? $"上游当前协议车道为 {balance.LaneVersion}，本程序发送 {DeepAiProduct.LaneVersion}；对话若返回 426，请更新 EveProxy。" : "";
            AccountDisplay.SessionQuotas[account.Id] = summary;
            RefreshAccountBadges();
            if (ShouldUpdateEditorStatusFor(account.Id, explicitId))
                DeepAiBalanceStatus.Text = $"账号「{account.Name}」：余额 {balance.Balance:0.####} Theos（本次发放 {balance.Granted:0.####}）{refreshNote}；查询于 {balance.CheckedAt.ToLocalTime():MM-dd HH:mm}。{laneNote}";
            Tell($"DeepAI Code 额度已读取（{summary}），未发送模型对话。{laneNote}");
        }
        catch (OperationCanceledException) { if (!quitting) { if (ShouldUpdateEditorStatusFor(account.Id, explicitId)) DeepAiBalanceStatus.Text = "额度查询已取消或超时，余额未确认。"; Tell("额度查询已取消或超时，余额未确认。"); } }
        catch (Exception ex) { if (!quitting) { if (ShouldUpdateEditorStatusFor(account.Id, explicitId)) DeepAiBalanceStatus.Text = "Theos 额度读取失败，余额未确认。"; Error(ex); } }
        finally { deepAiOperationCancellation = null; if (!quitting) UpdateState(); }
    }

    private async void GrokLogin_Click(object sender, RoutedEventArgs e)
    {
        if (settings.Provider != Providers.Grok || !CanMutateConfig) return;
        string name = AccountName.Text.Trim();
        if (name.Length == 0) { Tell("请先填写 Grok 账号名称。"); return; }
        int index = editing; bool enabled = AccountEnabled.IsChecked == true;
        if (enabled && settings.Accounts.Where((_, i) => i != index).Any(a => a.Provider == Providers.Grok && a.Enabled)) { Tell("请先停用其他 Grok 账号，再登录新的启用账号。"); return; }
        grokLoginCancellation = new CancellationTokenSource(); UpdateState(); GrokLoginStatus.Text = "正在打开 xAI 官方登录页；请在浏览器完成授权，最长等待 5 分钟。";
        try
        {
            using var http = CreateProviderHttp();
            var tokens = await new GrokOAuth(http).LoginAsync(OpenBrowserAsync, grokLoginCancellation.Token, input =>
            {
                grokLoginInput = input; UpdateState();
                GrokLoginStatus.Text = "请在浏览器授权；若网页显示授权码，请粘贴到下方完成登录。最长等待 5 分钟。";
            });
            if (quitting) return;
            var candidate = Clone(); var account = index >= 0 ? candidate.Accounts[index] : new Account { Provider = Providers.Grok };
            account.Name = name; account.Enabled = enabled; account.AccessToken = tokens.AccessToken; account.RefreshToken = tokens.RefreshToken; account.TokenExpiresAt = tokens.ExpiresAt;
            if (index < 0) candidate.Accounts.Add(account);
            PrivateStorage.Save(candidate); settings = candidate; LoadSettings(); LoadAccounts(); AccountList.SelectedItem = account;
            GrokLoginStatus.Text = "Grok 授权已加密保存，可关闭浏览器页面，无需再次粘贴授权码。请启动服务后发送测试消息。";
            Tell("Grok 授权已保存；当前尚未发送模型对话。");
        }
        catch (OperationCanceledException) { if (!quitting) { GrokLoginStatus.Text = "登录已取消或超时，原有授权保持不变。"; Tell(GrokLoginStatus.Text); } }
        catch (Exception ex) { if (!quitting) { GrokLoginStatus.Text = "登录未完成，原有授权保持不变。"; Error(ex is IOException ? new InvalidOperationException("无法监听登录回调端口 56121，请完成或取消其他程序的 Grok 登录后重试。") : ex); } }
        finally { grokLoginInput = null; GrokAuthorizationCode.Clear(); grokLoginCancellation.Dispose(); grokLoginCancellation = null; if (!quitting) UpdateState(); }
    }

    private void SubmitGrokCode_Click(object sender, RoutedEventArgs e)
    {
        bool accepted = grokLoginInput?.SubmitCode(GrokAuthorizationCode.Password) == true;
        GrokAuthorizationCode.Clear();
        GrokLoginStatus.Text = accepted ? "正在换取并保存 Grok 授权，请稍候。" : "未能提交，请粘贴本次登录页面上的完整授权码；过期后需重新登录。";
        UpdateState();
    }

    private void CancelGrokLogin_Click(object sender, RoutedEventArgs e) => grokLoginCancellation?.Cancel();
}
