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
        var limit = TimeSpan.FromSeconds(15);
        for (int attempt = 0; ; attempt++)
        {
            try { return UpdateFeed.Latest(await RunGhAsync(list, limit, cancellationToken, proxyUrl).ConfigureAwait(false)); }
            // A missing or signed-out CLI fails the same way every time; only other failures are tried again.
            catch (Exception ex) when (attempt == 0 && (ex is TimeoutException || ex is GhException { Deterministic: false }))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or GhException or InvalidDataException or JsonException)
            {
                string ghReason = ex switch
                {
                    GhException gh => gh.Reason.Length > 0 ? gh.Reason : "未说明原因",
                    TimeoutException => $"{limit.TotalSeconds:0} 秒内未完成",
                    JsonException => "返回内容无效",
                    _ => ex.Message.TrimEnd('。')
                };
                throw new InvalidOperationException($"未能读取更新信息：直接访问 GitHub 失败（{directReason.TrimEnd('。')}），GitHub CLI 备用方式也失败（{ghReason}）。请检查网络或代理设置后重试，或前往下载页查看。");
            }
        }
    }

    // The settings' proxy when one is configured, otherwise the system proxy, as other Windows programs use it.
    private static HttpClient CreateClient(string proxyUrl)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        // Local addresses bypass it, matching NO_PROXY in ApplyProxy.
        if (proxyUrl.Length > 0) { handler.UseProxy = true; handler.Proxy = new WebProxy(proxyUrl, BypassOnLocal: true); }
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
            throw new GhException("本机未安装 GitHub CLI；也可打开发布页手动更新。", "本机未安装 GitHub CLI", deterministic: true);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                string reason = UpdateLookup.GhReason(await errors.ConfigureAwait(false));
                if (reason == UpdateLookup.GhSignedOut)
                    throw new GhException("GitHub CLI 未登录，请先运行 gh auth login；也可打开发布页手动更新。", reason, deterministic: true);
                throw new GhException(reason.Length > 0 ? $"GitHub CLI 执行失败（{reason}），请确认网络或代理设置后重试。" : "GitHub CLI 执行失败，请确认网络或代理设置后重试。", reason, deterministic: false);
            }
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

// A failed GitHub CLI run: Reason is the short cause (or empty); Deterministic marks failures that repeat on retry,
// such as a CLI that is not installed or not signed in.
public sealed class GhException(string message, string reason, bool deterministic) : InvalidOperationException(message)
{
    public string Reason { get; } = reason;
    public bool Deterministic { get; } = deterministic;
}
