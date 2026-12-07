using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EveProxy.Core;

namespace EveProxy;

public static class UpdateChecker
{
    // First github.com's release redirects (UpdateLookup: no GitHub CLI, no API rate limit, retried on transient
    // failures); then, as before, the release list through the GitHub CLI, tried twice. Both reasons are reported.
    public static async Task<DesktopRelease> CheckAsync(CancellationToken cancellationToken = default, string proxyUrl = "")
    {
        string directReason;
        try
        {
            var origin = UpdateLookup.Origin(Environment.GetEnvironmentVariable(UpdateLookup.OriginVariable));
            using var http = CreateClient(proxyUrl);
            return await UpdateLookup.LatestAsync(http, origin, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or IOException or TimeoutException or InvalidDataException or InvalidOperationException or UriFormatException)
        {
            directReason = ex is UriFormatException ? "代理地址无效" : UpdateLookup.Describe(ex);
        }
        string[] list = { "api", "--hostname", "github.com", "repos/" + UpdateFeed.Repository + "/releases?per_page=100" };
        for (int attempt = 0; ; attempt++)
        {
            try { return UpdateFeed.Latest(await RunGhAsync(list, TimeSpan.FromSeconds(15), cancellationToken, proxyUrl).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException && attempt == 0 && !ex.Message.Contains("未安装", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or InvalidDataException or JsonException)
            {
                // Keep the cause, not the advice that follows it in the CLI message.
                string ghReason = ex is JsonException ? "返回内容无效" : ex.Message.Split(["，请", "；也可"], 2, StringSplitOptions.None)[0].TrimEnd('。');
                throw new InvalidOperationException($"未能读取更新信息：直接访问 GitHub 失败（{directReason.TrimEnd('。')}），GitHub CLI 备用方式也失败（{ghReason}）。请检查网络或代理设置后重试，或前往下载页查看。");
            }
        }
    }

    // The settings' proxy when one is configured, otherwise the system proxy, as other Windows programs use it.
    private static HttpClient CreateClient(string proxyUrl)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (proxyUrl.Length > 0) { handler.UseProxy = true; handler.Proxy = new WebProxy(proxyUrl); }
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(UpdateLookup.UserAgent(App.Version));
        return http;
    }
    // gh honours the standard proxy variables; the configured proxy replaces whatever the app inherited,
    // so a transparent proxy that stalls GitHub downloads can be bypassed from the settings page.
    internal static void ApplyProxy(ProcessStartInfo info, string proxyUrl)
    {
        if (proxyUrl.Length == 0) return;
        foreach (string name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" }) info.Environment[name] = proxyUrl;
        info.Environment.Remove("ALL_PROXY"); info.Environment.Remove("all_proxy");
        info.Environment["NO_PROXY"] = "localhost,127.0.0.1,::1";
    }
    internal static async Task<string> RunGhAsync(string[] arguments, TimeSpan limit, CancellationToken cancellationToken, string proxyUrl = "")
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("gh.exe")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        info.Environment["GH_PROMPT_DISABLED"] = "1";
        ApplyProxy(info, proxyUrl);
        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("本机未安装 GitHub CLI；也可打开发布页手动更新。");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"GitHub CLI 执行失败{UpdateLookup.GhReason(await errors.ConfigureAwait(false))}，请确认网络或代理设置后重试。");
            return await output.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"GitHub CLI 在 {limit.TotalSeconds:0} 秒内未完成，请稍后重试。");
        }
        finally
        {
            if (!process.HasExited)
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (Win32Exception) { }
        }
    }
}
