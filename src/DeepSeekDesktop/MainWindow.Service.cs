using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DeepSeekDesktop.Core;

namespace DeepSeekDesktop;

public partial class MainWindow
{
    private async void Start_Click(object sender, RoutedEventArgs e) => await StartServiceAsync(true);

    private async Task StartServiceAsync(bool manual)
    {
        poolStatus = null; startFailure = null;
        int stops = stopRequests;
        AccountEditorCard.Visibility = Visibility.Collapsed;
        UpdateEmptyAccountsVisibility();
        busy = true; UpdateState(); TotalCount.Text = SuccessCount.Text = FailedCount.Text = "0"; requestPulses.Reset();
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
                    // Runs once per launch without a dialog; the saved state stays for the next launch.
                    startFailure = LogRedactor.Redact(ex.Message, settings, "");
                    Tell("服务未能自动启动：" + startFailure);
                    logs.Enqueue("服务未能自动启动：" + startFailure);
                }
            }
        }
        finally { busy = false; UpdateState(); }
        await RefreshAsync();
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
        stopInProgress = true; stopRequests++; startFailure = null; SaveServiceDesired(false); testCancellation?.Cancel(); UpdateState();
        try { await engine.StopAsync(); Tell("服务已停止。"); }
        catch (Exception ex) { if (!quitting) Error(ex); }
        finally { poolStatus = null; stopInProgress = false; UpdateState(); }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e) => await StopServiceAsync();

    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        try { var models = await engine.ModelsAsync(); Tell("本地接口正常，可用模型：" + string.Join("、", models) + "。此检查未发送对话消息。"); }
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
        if (polling || !engine.IsReady || !engine.IsRunning || stopInProgress) return;
        polling = true;
        try
        {
            var stats = await engine.AdminAsync("stats");
            TotalCount.Text = Number(stats, "total_requests");
            SuccessCount.Text = Number(stats, "success_requests");
            FailedCount.Text = Number(stats, "failed_requests");
            var (requests, failures) = requestPulses.Observe(Count(stats, "total_requests"), Count(stats, "failed_requests"));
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

    private static string Number(JsonElement element, string key) => element.TryGetProperty(key, out var value) ? value.ToString() : "0";

    private static long Count(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long count) ? count : 0;

    private readonly RequestPulseTracker requestPulses = new();

    // Requests the engine answered since the previous poll; the request light dots on the channel line listen here.
    internal event Action<int, int>? RequestPulsed;

    private void RequestPulse(int requests, int failures) => RequestPulsed?.Invoke(requests, failures);
}
