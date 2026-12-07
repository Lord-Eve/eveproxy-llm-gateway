using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using EveProxy.Core;

namespace EveProxy;

public partial class MainWindow
{
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync();

    private async Task CheckForUpdatesAsync()
    {
        if (checkingUpdates || quitting || updating) return;
        checkingUpdates = true; UpdateState();
        UpdateStatus.Text = "正在检查更新…";
        try
        {
            var release = await UpdateChecker.CheckAsync(updateCancellation.Token, settings.ProxyUrl);
            if (quitting) return;
            bool newer = release.Version > Version.Parse(App.Version);
            availableRelease = newer ? release : null;
            updatePageUrl = newer ? release.PageUrl : UpdateFeed.ReleasesUrl;
            UpdateStatus.Text = newer ? $"发现新版本 {release.Version}，当前为 {App.Version}。可点击“下载并重启更新”；账号设置会保留。" : $"当前 {App.Version} 已是最新版本。";
            SidebarUpdateButton.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) when (quitting) { }
        catch (Exception ex)
        {
            if (!quitting) UpdateStatus.Text = ex is InvalidOperationException or TimeoutException or InvalidDataException
                ? ex.Message : "未能读取更新信息，请稍后重试或前往下载页查看。";
        }
        finally { checkingUpdates = false; if (!quitting) UpdateState(); }
    }

    private void ShowUpdates_Click(object sender, RoutedEventArgs e)
    {
        SelectPage(3);
        UpdateStatus.BringIntoView();
    }

    private void ShowUpdateProgress(UpdateProgress progress)
    {
        if (quitting || !updating) return;
        UpdateStatus.Text = progress.Message;
        UpdateProgressBar.IsIndeterminate = progress.Fraction == null;
        if (progress.Fraction is double fraction) UpdateProgressBar.Value = fraction * 100;
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (availableRelease == null || updating || checkingUpdates || quitting || IsSigningIn || busy || stopInProgress) return;
        string? session = null; bool launched = false;
        updating = true; installUpdateCancellation = CancellationTokenSource.CreateLinkedTokenSource(updateCancellation.Token);
        UpdateProgressBar.IsIndeterminate = true; UpdateProgressBar.Value = 0; UpdateState();
        try
        {
            session = await UpdateService.PrepareAsync(availableRelease, () => engine.IsRunning, new Progress<UpdateProgress>(ShowUpdateProgress), installUpdateCancellation.Token, settings.ProxyUrl);
            installUpdateCancellation.Token.ThrowIfCancellationRequested();
            UpdateService.Launch(session);
            launched = true;
            UpdateStatus.Text = "更新已准备好，正在退出并重启…";
            await QuitAsync();
        }
        catch (OperationCanceledException) { if (!quitting) UpdateStatus.Text = "更新已取消，当前版本继续运行。"; }
        catch (Exception ex) { if (!quitting) UpdateStatus.Text = "更新未完成，当前版本继续运行。" + (ex is IOException or InvalidDataException or InvalidOperationException or TimeoutException or UnauthorizedAccessException ? ex.Message : "请稍后重试。"); }
        finally
        {
            if (!launched && session != null) try { Directory.Delete(session, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            installUpdateCancellation.Dispose(); installUpdateCancellation = null; updating = false; if (!quitting) UpdateState();
        }
    }

    private void CancelUpdate_Click(object sender, RoutedEventArgs e) => installUpdateCancellation?.Cancel();

    private void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(updatePageUrl) { UseShellExecute = true }); }
        catch (Exception) { Tell("无法打开浏览器，请访问 GitHub 仓库的 Releases 页面下载新版。"); }
    }
}
