using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using EveProxy.Core;
using EveProxy.Gateway;

namespace EveProxy;

public partial class MainWindow
{
    private async void Start_Click(object sender, RoutedEventArgs e) => await StartServiceAsync(true);

    // Automatic starts (launch restore, logon start, --start-service) retry failures that a network or local
    // proxy coming up later can cure: the Run key gives no start order, so Wi-Fi or Clash may be ready only after
    // this program. Any newer start, a stop (the stop button reads "取消重试" while one waits), quitting or a
    // channel switch cancels the pending retry.
    private CancellationTokenSource? startRetry;
    private string retryNote = "";

    private void CancelStartRetry() { startRetry?.Cancel(); startRetry?.Dispose(); startRetry = null; retryNote = ""; }

    private async Task StartServiceAsync(bool manual, int failedAttempts = 0)
    {
        CancelStartRetry();
        poolStatus = null; startFailure = null;
        int stops = stopRequests;
        AccountEditorCard.Visibility = Visibility.Collapsed;
        UpdateEmptyAccountsVisibility();
        busy = true; UpdateState(); ShowCounts(0, 0, 0); requestPulses.Reset();
        try
        {
            await engine.StartAsync(settings);
            Tell("本地端口已启动，正在确认账号状态。");
            if (manual && stops == stopRequests && !quitting) SaveServiceDesired(true);
        }
        catch (Exception ex)
        {
            if (!quitting && !stopInProgress && stops == stopRequests)
            {
                if (manual) Error(ex);
                else
                {
                    // No dialog; the saved state stays for the next launch, and a network failure is retried a few times.
                    TimeSpan? retry = GatewayHttp.IsTransientStartFailure(ex) ? ServiceLaunch.RetryDelay(failedAttempts) : null;
                    startFailure = LogRedactor.Redact(ex.Message, settings, "") + (retry == null && failedAttempts > 0 ? $" 已自动重试 {failedAttempts} 次。" : "");
                    string note = retry is TimeSpan wait ? $"{wait.TotalSeconds:0} 秒后自动重试（第 {failedAttempts + 1}/{ServiceLaunch.RetryDelays.Count} 次）。" : "";
                    Tell("服务未能自动启动：" + startFailure + (note.Length > 0 ? " " + note : ""));
                    logs.Enqueue("服务未能自动启动：" + startFailure + (note.Length > 0 ? " " + note : ""));
                    if (retry is TimeSpan delay) { _ = RetryStartAsync(delay, failedAttempts + 1, stops); retryNote = note; }
                }
            }
        }
        finally { busy = false; UpdateState(); }
        await RefreshAsync();
    }

    private async Task RetryStartAsync(TimeSpan delay, int failedAttempts, int stops)
    {
        var cancellation = new CancellationTokenSource();
        startRetry = cancellation;
        try { await Task.Delay(delay, cancellation.Token); }
        catch (OperationCanceledException) { return; }
        if (startRetry != cancellation) return;
        startRetry = null; retryNote = ""; cancellation.Dispose();
        // Every path that should cancel does; these guards also hold if one is ever missed.
        if (quitting || stopInProgress || stops != stopRequests || engine.IsRunning || busy || updating || IsSigningIn)
        {
            if (!quitting) { logs.Enqueue("程序正在登录、更新或已有启动，已跳过这次自动重试。"); UpdateState(); }
            return;
        }
        logs.Enqueue($"正在自动重试启动服务（第 {failedAttempts}/{ServiceLaunch.RetryDelays.Count} 次）。");
        await StartServiceAsync(false, failedAttempts);
    }

    private void StartRequested()
    {
        if (quitting) return;
        if (engine.IsRunning || busy) logs.Enqueue($"收到 {ServiceLaunch.StartServiceArgument}：服务已在运行或正在启动。");
        else if (stopInProgress || updating || IsSigningIn) logs.Enqueue($"收到 {ServiceLaunch.StartServiceArgument}：程序正在停止、登录或更新，已忽略。");
        else _ = StartServiceAsync(false);
    }

    private void SaveServiceDesired(bool desired)
    {
        if (settings.ServiceDesired == desired) return;
        // Bypasses Save(): this is the one setting that changes while the service runs.
        // Updates in place because the account list is bound to the current Account objects.
        try { var candidate = Clone(); candidate.ServiceDesired = desired; PrivateStorage.Save(candidate); settings.ServiceDesired = desired; }
        catch (Exception ex) { logs.Enqueue("未能保存服务启动状态：" + ex.GetType().Name); }
    }

    private async Task StopServiceAsync()
    {
        if (stopInProgress) return;
        stopInProgress = true; stopRequests++; startFailure = null; CancelStartRetry(); SaveServiceDesired(false); testCancellation?.Cancel(); UpdateState();
        try { await engine.StopAsync(); Tell("服务已停止。"); }
        catch (Exception ex) { if (!quitting) Error(ex); }
        finally { poolStatus = null; stopInProgress = false; UpdateState(); }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e) => await StopServiceAsync();

    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        try { var models = await engine.ModelsAsync(); Tell("本地接口正常，可用模型：" + string.Join("、", models.Select(m => m.Id)) + "。" + ModelCosts.Summary(models) + "此检查未发送对话消息。"); }
        catch (Exception ex) { Error(ex); }
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        testCancellation = new CancellationTokenSource(); UpdateState(); TestReply.Text = $"等待{settings.ProviderName}回复…";
        try { TestReply.Text = await engine.SendTestAsync(testCancellation.Token); Tell("已收到上游响应。"); }
        catch (OperationCanceledException) { TestReply.Text = "测试已取消。"; }
        catch (Exception ex) { TestReply.Text = "测试未成功，请查看运行日志。"; Error(ex); }
        finally { testCancellation.Dispose(); testCancellation = null; UpdateState(); }
    }

    private async Task RefreshAsync()
    {
        List<string>? batch = null;
        while (logs.TryDequeue(out var line))
        {
            string formatted = $"[{DateTime.Now:HH:mm:ss}] {line}";
            logHistory.Add(formatted);
            (batch ??= new()).Add(formatted);
        }
        bool trimmed = false;
        if (logHistory.Count > 1500)
        {
            logHistory.RemoveRange(0, logHistory.Count - 1200);
            trimmed = true;
        }
        if (batch != null)
            AppendOrRenderLogs(batch, trimmed);

        if (!busy && !stopInProgress && engine.IsReady && !engine.IsRunning)
        {
            try { await engine.StopAsync(); Tell("协议引擎已意外退出，运行配置已清理。请查看日志后重新启动。"); }
            catch (Exception ex) { Tell("引擎已退出，清理运行文件失败：" + ex.GetType().Name); }
        }
        UpdateState();
        RefreshBuddyPoolStates();
        if (polling || !engine.IsReady || !engine.IsRunning || stopInProgress) return;
        polling = true;
        try
        {
            var stats = await engine.AdminAsync("stats");
            long total = Count(stats, "total_requests"), failed = Count(stats, "failed_requests");
            ShowCounts(total, Count(stats, "success_requests"), failed);
            var (requests, failures) = requestPulses.Observe(total, failed);
            if (requests > 0) RequestPulse(requests, failures);
            var status = await engine.AdminAsync("status");
            if (engine.IsRunning && !stopInProgress)
            {
                var next = PoolStatus.Parse(status);
                if (poolStatus != next) Tell(next.Detail);
                poolStatus = next;
                UpdateState();
            }
        }
        catch (Exception)
        {
            if (engine.IsRunning && !stopInProgress)
            {
                poolStatus = null;
                UpdateState();
                Tell("状态读取暂时失败，账号可用性尚未确认，请检查本地接口或查看日志。");
            }
        }
        finally { polling = false; }
    }

    // Account rows show 可用 / 冷却到 HH:MM（模型） / 受限需申诉 while a CodeBuddy / WorkBuddy service runs; the
    // runtime state goes away with the service, the restriction mark stays on the saved account.
    private void RefreshBuddyPoolStates()
    {
        var snapshot = engine.IsReady ? engine.BuddyPool() : null;
        var next = snapshot?.Accounts.ToDictionary(a => a.AccountId, a => AccountDisplay.PoolStateText(a, snapshot.PausedUntil), StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        if (next.Count == AccountDisplay.PoolStates.Count && next.All(pair => AccountDisplay.PoolStates.TryGetValue(pair.Key, out var shown) && shown == pair.Value)) return;
        AccountDisplay.PoolStates.Clear();
        foreach (var pair in next) AccountDisplay.PoolStates[pair.Key] = pair.Value;
        if (AccountList.Items.Count > 0) RefreshAccountBadges();
    }

    private static long Count(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long count) ? count : 0;

    private readonly RequestPulseTracker requestPulses = new();

    // Requests the engine answered since the previous poll; the request light dots on the channel line listen here.
    internal event Action<int, int>? RequestPulsed;

    private void RequestPulse(int requests, int failures) => RequestPulsed?.Invoke(requests, failures);
}
