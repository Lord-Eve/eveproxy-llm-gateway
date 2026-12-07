using System.Net;
using System.Net.Http.Headers;

namespace EveProxy.Core;

// Finds the latest release from github.com's web endpoints instead of the REST API: /releases/latest redirects to
// the latest release's tag page, and each asset's download URL redirects to its file. Neither needs the GitHub CLI
// or counts against the API rate limit, and one check transfers a few kilobytes instead of the whole release list.
// Each request is limited on its own and retried after a connection, TLS or truncation failure, which on a proxied
// link to GitHub usually succeeds a moment later.
public static class UpdateLookup
{
    public static readonly Uri GitHub = new("https://github.com/");
    public const string OriginVariable = "EVEPROXY_UPDATE_ORIGIN";
    public static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(8);
    public static readonly IReadOnlyList<TimeSpan> RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];
    private const int MaxRedirects = 4;

    // Checks may point at a local test server, never at another remote host.
    public static Uri Origin(string? overrideValue)
    {
        if (string.IsNullOrWhiteSpace(overrideValue)) return GitHub;
        if (!Uri.TryCreate(overrideValue.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !uri.IsLoopback || uri.UserInfo.Length > 0)
            throw new InvalidOperationException($"{OriginVariable} 只能指向本机测试地址。");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }

    public static async Task<DesktopRelease> LatestAsync(HttpClient http, Uri origin, CancellationToken cancellation, IReadOnlyList<TimeSpan>? retryDelays = null, TimeSpan? attemptLimit = null)
    {
        var delays = retryDelays ?? RetryDelays;
        var limit = attemptLimit ?? AttemptLimit;
        var releases = new Uri(origin, UpdateFeed.Repository + "/releases/");
        Version version = await RetryAsync(token => LatestVersionAsync(http, releases, token), delays, limit, cancellation);
        foreach (var product in UpdateProduct.Known)
        {
            Uri Asset(string name) => new(releases, $"download/v{version}/{Uri.EscapeDataString(name)}");
            Task<long?> Size(string name) => SizeAsync(http, Asset(name), delays, limit, cancellation);
            // All five assets are checked at once; each check takes two requests (the redirect, then the file),
            // each with its own time limit and retries.
            var packageSize = Size(product.Package(version) + ".zip");
            var manifestSize = Size(UpdateManifest.FileName(version, product));
            var componentSizes = UpdateManifest.Names.Select(c => Size(UpdateManifest.PackageName(version, c, product))).ToArray();
            await Task.WhenAll([packageSize, manifestSize, .. componentSizes]).ConfigureAwait(false);
            long? package = packageSize.Result, manifest = manifestSize.Result;
            if (package == null) continue;
            // Split updates need the manifest and every component package; otherwise the full package is used.
            Dictionary<string, long>? components = manifest != null && componentSizes.All(s => s.Result != null)
                ? UpdateManifest.Names.Zip(componentSizes).ToDictionary(p => p.First, p => p.Second.Result!.Value)
                : null;
            return new DesktopRelease(version, $"{UpdateFeed.ReleasesUrl}/tag/v{version}", package.Value, components, product);
        }
        throw new InvalidDataException($"最新发布 {version} 中没有 Windows 安装包，请前往下载页查看。");
    }

    // The version in the tag that /releases/latest redirects to, under the same repository.
    public static Version ParseLatestLocation(Uri releases, Uri? location)
    {
        if (location == null) throw new InvalidDataException("GitHub 未返回最新版本地址。");
        var target = location.IsAbsoluteUri ? location : new Uri(releases, location);
        string prefix = new Uri(releases, "tag/v").AbsolutePath;
        string path = target.AbsolutePath;
        if (Uri.Compare(target, releases, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0 ||
            target.UserInfo.Length > 0 || !path.StartsWith(prefix, StringComparison.Ordinal) ||
            !Version.TryParse(path[prefix.Length..], out var version) || version.Build < 0 || version.Revision >= 0)
            throw new InvalidDataException("GitHub 返回的最新版本地址格式不正确。");
        return version;
    }

    private static async Task<Version> LatestVersionAsync(HttpClient http, Uri releases, CancellationToken cancellation)
    {
        var uri = new Uri(releases, "latest");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        if (status is 301 or 302 or 303 or 307 or 308) return ParseLatestLocation(releases, response.Headers.Location);
        if (status == 404) throw new InvalidDataException("暂未找到已发布的版本，请前往下载页查看。");
        throw Unexpected(response.StatusCode);
    }

    // The size of a published asset, or null when the release has no such asset. HEAD requests follow the
    // download redirect without transferring the file; an empty asset counts as missing, as in UpdateFeed.Latest,
    // and so does a 404 at any hop (an interrupted upload). Each hop is limited and retried on its own, so a failed
    // TLS handshake with the download host does not repeat the request to github.com.
    private static async Task<long?> SizeAsync(HttpClient http, Uri uri, IReadOnlyList<TimeSpan> delays, TimeSpan limit, CancellationToken cancellation)
    {
        bool loopbackOrigin = uri.IsLoopback;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            var current = uri;
            var head = await RetryAsync(token => HeadAsync(http, current, token), delays, limit, cancellation).ConfigureAwait(false);
            if (head.Status is 301 or 302 or 303 or 307 or 308)
            {
                var next = head.Location ?? throw new InvalidDataException("GitHub 返回的下载地址无效。");
                uri = next.IsAbsoluteUri ? next : new Uri(current, next);
                // Without automatic redirects nothing else stops a downgrade to http, or a hop to this machine.
                // Plain http and loopback hosts belong to a local test origin only (Origin).
                if (uri.UserInfo.Length > 0 || (loopbackOrigin ? uri.Scheme is not ("http" or "https") || !uri.IsLoopback : uri.Scheme != "https" || uri.IsLoopback))
                    throw new InvalidDataException("GitHub 返回的下载地址无效。");
                continue;
            }
            if (head.Status == 404) return null;
            if (head.Status is >= 200 and < 300) return head.Length is null ? 0 : head.Length > 0 ? head.Length : null;
            throw Unexpected((HttpStatusCode)head.Status);
        }
        throw new InvalidDataException("GitHub 下载地址跳转次数过多。");
    }

    private sealed record Head(int Status, Uri? Location, long? Length);

    private static async Task<Head> HeadAsync(HttpClient http, Uri uri, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, uri);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        int status = (int)response.StatusCode;
        // Thrown here, inside the retried request, so that 429/5xx are retried like a failed connection.
        if (status is 429 or >= 500) throw Unexpected(response.StatusCode);
        return new Head(status, response.Headers.Location, response.Content.Headers.ContentLength);
    }

    private static Exception Unexpected(HttpStatusCode status) => (int)status is 429 or >= 500
        ? new HttpRequestException($"GitHub 暂时不可用（HTTP {(int)status}）。", null, status)
        : new InvalidDataException($"GitHub 返回了意外的响应（HTTP {(int)status}）。");

    // Transient: the request could not complete (connection, TLS, truncated response, proxy) or GitHub answered
    // 429/5xx; each attempt has its own time limit. Anything else fails at once.
    public static bool Transient(Exception error) => error is TimeoutException or IOException ||
        error is HttpRequestException http && (http.StatusCode == null || (int)http.StatusCode is 429 or >= 500);

    public static async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> attempt, IReadOnlyList<TimeSpan> delays, TimeSpan limit, CancellationToken cancellation)
    {
        for (int round = 0; ; round++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(limit);
            try { return await attempt(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                if (round >= delays.Count) throw new TimeoutException($"连接 GitHub 超时（每次 {limit.TotalSeconds:0} 秒，共试 {round + 1} 次）。");
            }
            catch (Exception error) when (Transient(error) && round < delays.Count) { }
            await Task.Delay(delays[round], cancellation).ConfigureAwait(false);
        }
    }

    // A short Chinese reason for a failed check, without URLs or response bodies.
    public static string Describe(Exception error) => error switch
    {
        TimeoutException or InvalidDataException or InvalidOperationException => error.Message,
        HttpRequestException { StatusCode: not null } http => $"GitHub 返回 HTTP {(int)http.StatusCode}",
        HttpRequestException http => http.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "无法解析 GitHub 域名",
            HttpRequestError.ConnectionError => "无法连接 GitHub",
            HttpRequestError.SecureConnectionError => "与 GitHub 的 TLS 握手失败",
            HttpRequestError.ResponseEnded => "连接在传输中途被断开",
            HttpRequestError.ProxyTunnelError => "代理拒绝或无法建立到 GitHub 的连接",
            _ => "网络连接失败"
        },
        IOException => "连接在传输中途被断开",
        _ => "网络连接失败"
    };

    // The cause in what the GitHub CLI wrote to stderr, such as "net/http: TLS handshake timeout": the first line
    // left after dropping hint lines (URLs, "Alternatively, ..."), with a request's "Get "<url>": " prefix removed and
    // the text kept short. A CLI that is not signed in is named as such. Empty when nothing usable remains.
    public static string GhReason(string stderr)
    {
        if (stderr.Contains("gh auth login", StringComparison.Ordinal)) return GhSignedOut;
        foreach (string raw in stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string line = raw;
            if (line.StartsWith("Get \"", StringComparison.Ordinal) || line.StartsWith("Head \"", StringComparison.Ordinal))
            {
                int colon = line.LastIndexOf("\": ", StringComparison.Ordinal);
                line = colon >= 0 ? line[(colon + 3)..] : "";
            }
            line = new string(line.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (line.Length == 0 || line.Contains("://", StringComparison.Ordinal) || line.StartsWith("Alternatively,", StringComparison.OrdinalIgnoreCase)) continue;
            return line.Length > 120 ? line[..120] + "…" : line;
        }
        return "";
    }

    public const string GhSignedOut = "GitHub CLI 未登录";

    public static ProductInfoHeaderValue UserAgent(string version) => new("EveProxy", version);
}
