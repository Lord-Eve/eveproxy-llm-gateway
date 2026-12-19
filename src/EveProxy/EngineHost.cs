using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EveProxy.Core;
using EveProxy.Gateway;

namespace EveProxy;

internal sealed class EngineHost : IDisposable
{
    private const string EngineHash = "70a4dbe9a4d168c58f95e13b12e3c9bf7cb79801fec49b0b9d64f89cb4deb580";
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
    private Process? process;
    private bool spawned;
    private ProcessJob? job;
    private CancellationTokenSource? starting;
    private string? runDirectory;
    private string secret = "";
    private Settings? active;
    private ILocalGateway? gateway;
    public bool IsRunning => gateway?.IsRunning == true || spawned && process is { HasExited: false };
    public bool IsReady { get; private set; }
    public string? BaseUrl => active?.BaseUrl;
    public event Action<string>? Log;
    public event Action<string, string>? RefreshTokenChanged;
    public event Action<string, GrokTokens>? GrokTokensChanged;
    public event Action<string, BuddyTokens>? BuddyTokensChanged;
    // A CodeBuddy / WorkBuddy account the upstream restricted (11140); the window disables it and saves that.
    public event Action<string>? BuddyAccountRestricted;

    public async Task StartAsync(Settings settings)
    {
        await gate.WaitAsync();
        try
        {
            if (IsRunning) throw new InvalidOperationException("服务已在运行。");
            await CleanupAsync();
            settings.Validate();
            if (settings.Provider != Providers.DeepSeek)
            {
                active = settings.Clone();
                starting = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                gateway = CreateGateway(active);
                await gateway.StartAsync(starting.Token);
                IsReady = true;
                return;
            }
            var path = Path.Combine(AppContext.BaseDirectory, "engine", "ds-free-api.exe");
            if (!File.Exists(path)) throw new FileNotFoundException("缺少协议引擎，请使用完整发布包，或运行 tools/prepare-engine.ps1。", path);
            using (var stream = File.OpenRead(path))
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(EngineHash, StringComparison.OrdinalIgnoreCase)) throw new IOException("协议引擎校验失败，请重新解压完整发布包。");
            // Fail before writing credentials or logging into upstream when the selected port is occupied.
            var listener = new TcpListener(IPAddress.Loopback, settings.Port);
            try { listener.Start(); } catch (SocketException) { throw new IOException($"端口 {settings.Port} 已被占用，请在设置中换一个端口。"); }
            finally { listener.Stop(); }
            active = settings.Clone();
            secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            starting = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            runDirectory = Path.Combine(PrivateStorage.Root, "runtime", Guid.NewGuid().ToString("N"));
            PrivateStorage.SecureDirectory(runDirectory);
            var configPath = Path.Combine(runDirectory, "config.toml");
            await File.WriteAllTextAsync(configPath, EngineConfig.Render(active, secret), new UTF8Encoding(false));
            var info = new ProcessStartInfo(path) { WorkingDirectory = runDirectory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            info.ArgumentList.Add("-c"); info.ArgumentList.Add(configPath);
            info.Environment["DS_DATA_DIR"] = runDirectory;
            info.Environment["RUST_LOG"] = "info";
            job = new ProcessJob();
            process = new Process { StartInfo = info };
            process.OutputDataReceived += (_, e) => OnEngineLog(e.Data);
            process.ErrorDataReceived += (_, e) => OnEngineLog(e.Data);
            if (!process.Start()) throw new IOException("无法启动协议引擎。");
            spawned = true;
            job.Assign(process);
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            Log?.Invoke("协议引擎启动中：将登录启用账号，并由上游引擎发送健康检查消息。");
            while (!starting.IsCancellationRequested)
            {
                if (process.HasExited) throw new IOException($"协议引擎已退出（代码 {process.ExitCode}）。请查看日志中的登录或网络错误。");
                try
                {
                    using var request = Request(HttpMethod.Get, "/v1/models");
                    using var response = await http.SendAsync(request, starting.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(starting.Token));
                        if (body.RootElement.TryGetProperty("data", out var models) && models.ValueKind == JsonValueKind.Array && models.GetArrayLength() > 0)
                        { IsReady = true; Log?.Invoke($"本地 API 已就绪：{active.BaseUrl}"); return; }
                    }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!starting.IsCancellationRequested) { }
                await Task.Delay(500, starting.Token);
            }
            starting.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { await CleanupAsync(); throw new IOException("启动已取消或超过 3 分钟，请检查账号登录信息和网络后重试。"); }
        catch { await CleanupAsync(); throw; }
        finally { starting?.Dispose(); starting = null; gate.Release(); }
    }

    public async Task StopAsync()
    {
        starting?.Cancel();
        await gate.WaitAsync();
        try { await CleanupAsync(); } finally { gate.Release(); }
    }

    private ILocalGateway CreateGateway(Settings current) => current.Provider switch
    {
        Providers.DeepAi => new DeepAiGateway(current, line => Log?.Invoke(line)),
        Providers.CodeBuddy or Providers.WorkBuddy => new BuddyGateway(current, (id, tokens) => BuddyTokensChanged?.Invoke(id, tokens), line => Log?.Invoke(line), restrict: id => BuddyAccountRestricted?.Invoke(id)),
        Providers.Grok => new GrokGateway(current, (id, tokens) => GrokTokensChanged?.Invoke(id, tokens), line => Log?.Invoke(line)),
        Providers.Qingyan => new QingyanGateway(current, (old, next) => RefreshTokenChanged?.Invoke(old, next), line => Log?.Invoke(line)),
        _ => throw new ArgumentException("不支持的本地网关平台。")
    };

    private async Task CleanupAsync()
    {
        IsReady = false;
        if (gateway != null) { await gateway.DisposeAsync(); gateway = null; }
        if (process != null)
        {
            try
            {
                if (spawned && !process.HasExited)
                {
                    process.Kill(true);
                    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    try { await process.WaitForExitAsync(wait.Token); } catch (OperationCanceledException) { }
                }
            }
            catch (System.ComponentModel.Win32Exception) { Log?.Invoke("直接停止进程失败，将通过 Windows 托管对象结束后端。"); }
            finally { job?.Dispose(); job = null; process.Dispose(); process = null; spawned = false; }
        }
        job?.Dispose(); job = null;
        try { PrivateStorage.CleanRuntime(runDirectory); runDirectory = null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log?.Invoke("运行文件暂未清除，将在下次启动时清理。目录已限制为当前 Windows 用户可访问。"); }
        active = null;
        secret = "";
    }

    private void OnEngineLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || active == null) return;
        if (line.Contains("admin panel:", StringComparison.OrdinalIgnoreCase)) return;
        Log?.Invoke(LogRedactor.Redact(line, active, secret));
    }

    private HttpRequestMessage Request(HttpMethod method, string path, bool admin = false)
    {
        if (active == null) throw new InvalidOperationException("请先启动本地服务。");
        var request = new HttpRequestMessage(method, $"http://127.0.0.1:{active.Port}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin ? AdminToken.Create(secret) : active.ApiKey);
        return request;
    }

    // Each model carries the "free" flag the gateway listed; the DeepSeek engine lists none, so
    // its models take the channel default.
    public async Task<List<ModelEntry>> ModelsAsync()
    {
        string provider = active?.Provider ?? "";
        using var request = Request(HttpMethod.Get, "/v1/models");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return ModelCosts.ParseList(doc.RootElement, provider);
    }

    // Per-account pool state of a running CodeBuddy / WorkBuddy service; null for other channels or when stopped.
    public BuddyPoolSnapshot? BuddyPool() => gateway is BuddyGateway buddy && IsRunning ? buddy.Snapshot() : null;

    public async Task<JsonElement> AdminAsync(string resource)
    {
        if (resource is not ("stats" or "status")) throw new ArgumentException("不支持的状态资源。");
        if (gateway != null) return gateway.Status(resource);
        using var request = Request(HttpMethod.Get, "/admin/api/" + resource, true);
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private async Task<bool> IsDeepAiResponsesModelAsync(string modelId, CancellationToken cancellation)
    {
        if (active?.Provider != Providers.DeepAi) return false;
        try
        {
            using var request = Request(HttpMethod.Get, "/v1/models");
            using var response = await http.SendAsync(request, cancellation);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return false;
            foreach (var item in data.EnumerateArray())
                if (item.TryGetProperty("id", out var id) && id.GetString() == modelId)
                    return item.TryGetProperty("api", out var api) && string.Equals(api.GetString(), "responses", StringComparison.OrdinalIgnoreCase);
        }
        catch (HttpRequestException) { }
        catch (JsonException) { }
        return false;
    }

    public async Task<string> SendTestAsync(CancellationToken cancellation)
    {
        bool useResponses = await IsDeepAiResponsesModelAsync(active!.Model, cancellation);
        using var request = Request(HttpMethod.Post, useResponses ? "/v1/responses" : "/v1/chat/completions");
        request.Content = JsonContent.Create(useResponses ? TestResponsesRequest(active!) : TestRequest(active!));
        // The short timeout on status requests must not cut off an actual model completion.
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(120) };
        using var response = await client.SendAsync(request, cancellation);
        string json = await response.Content.ReadAsStringAsync(cancellation);
        if (!response.IsSuccessStatusCode)
        {
            string detail = "请查看运行日志。";
            if (active!.Provider is Providers.Grok or Providers.CodeBuddy or Providers.WorkBuddy or Providers.DeepAi)
            {
                try
                {
                    using var error = JsonDocument.Parse(json);
                    if (error.RootElement.TryGetProperty("error", out var value) && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                        detail = message.GetString()![..Math.Min(message.GetString()!.Length, 500)];
                }
                catch (JsonException) { }
            }
            throw new IOException($"测试失败：HTTP {(int)response.StatusCode}。{detail}");
        }
        using var doc = JsonDocument.Parse(json);
        if (useResponses) return ExtractResponsesTestReply(doc.RootElement);
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "（返回内容为空）";
    }

    internal static object TestResponsesRequest(Settings settings) => new Dictionary<string, object>
    {
        ["model"] = settings.Model, ["input"] = "请仅回复：连接成功", ["store"] = false, ["stream"] = false
    };

    internal static string ExtractResponsesTestReply(JsonElement root)
    {
        if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array) return "（返回内容为空）";
        var text = new StringBuilder();
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var t) || t.GetString() != "message") continue;
            if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
            foreach (var part in content.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("type", out var pt) && pt.GetString() == "output_text" && part.TryGetProperty("text", out var pv) && pv.ValueKind == JsonValueKind.String)
                    text.Append(pv.GetString());
        }
        return text.Length > 0 ? text.ToString() : "（返回内容为空）";
    }

    internal static object TestRequest(Settings settings)
    {
        var request = new Dictionary<string, object>
        {
            ["model"] = settings.Model, ["messages"] = new[] { new { role = "user", content = "请仅回复：连接成功" } },
            ["stream"] = false, ["web_search_options"] = new { search_context_size = "none" }
        };
        // Buddy and DeepAI catalogs decide the default: some models cannot disable reasoning.
        if (!Providers.IsBuddy(settings.Provider) && settings.Provider != Providers.DeepAi) request["reasoning_effort"] = settings.Provider == Providers.Grok ? "low" : "none";
        return request;
    }

    public void Dispose()
    {
        starting?.Cancel();
        job?.Dispose();
        process?.Dispose();
        http.Dispose();
    }
}
