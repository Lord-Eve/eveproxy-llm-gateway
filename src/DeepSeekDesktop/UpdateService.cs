using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekDesktop.Core;

namespace DeepSeekDesktop;

internal static class UpdateService
{
    internal static string Cache => Path.Combine(PrivateStorage.Root, "updates");
    internal static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(60);
    public static async Task<string> PrepareAsync(DesktopRelease release, Func<bool> resumeService, IProgress<UpdateProgress> progress, CancellationToken cancellation, string proxyUrl = "")
    {
        string install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string session = Path.Combine(Cache, Guid.NewGuid().ToString("N"));
        UpdatePackage.ValidateInstall(install, session);
        if (UpdatePackage.Within(PrivateStorage.Root, install) || Path.GetFullPath(PrivateStorage.Root).Equals(install, StringComparison.OrdinalIgnoreCase))
            throw new IOException("用户数据目录不能位于软件目录内，请先迁移数据再更新。");
        PrivateStorage.SecureDirectory(Cache); PrivateStorage.SecureDirectory(session);
        try
        {
            // Check directory write permission before stopping a running service.
            string probe = Path.Combine(install, ".update-write-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probe)) { } File.Delete(probe);
            string staged = Path.Combine(session, "staged");
            if (release.Split)
            {
                // Download only the components whose files differ from this installation.
                progress.Report(new("正在读取更新清单，可取消…"));
                await DownloadAsync(release, session, [release.ManifestName], 0, "更新清单", "", progress, cancellation, proxyUrl);
                var manifest = UpdateManifest.Parse(File.ReadAllText(Path.Combine(session, release.ManifestName)), release.Version, release.Names);
                progress.Report(new("正在比对已安装的运行时与引擎，可取消…"));
                var needed = await Task.Run(() => manifest.Needed(install, cancellation), cancellation);
                string[] packages = needed.Select(c => UpdateManifest.PackageName(release.Version, c.Name, release.Names)).ToArray();
                long total = needed.All(c => release.ComponentSizes!.GetValueOrDefault(c.Name) > 0) ? needed.Sum(c => release.ComponentSizes![c.Name]) : 0;
                string what = string.Join("、", needed.Select(c => UpdateManifest.Label(c.Name)));
                progress.Report(DownloadWatch.Report(0, total, what, manifest.Unchanged(needed)));
                await DownloadAsync(release, session, packages, total, what, manifest.Unchanged(needed), progress, cancellation, proxyUrl);
                progress.Report(new("下载完成，正在校验 SHA-256 并解压…"));
                await Task.Run(() =>
                {
                    foreach (var component in needed)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        UpdatePackage.ExtractComponent(Path.Combine(session, UpdateManifest.PackageName(release.Version, component.Name, release.Names)), release.Version, component, staged, release.Names);
                    }
                }, cancellation);
            }
            else
            {
                progress.Report(new("正在连接 GitHub 下载更新包，可取消；完成后将退出并重启程序…"));
                await DownloadAsync(release, session, [release.PackageName, release.PackageName + ".sha256"], release.PackageSize, "更新包", "", progress, cancellation, proxyUrl);
                progress.Report(new("下载完成，正在校验 SHA-256 并解压…"));
                await Task.Run(() =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    UpdatePackage.ExtractVerified(Path.Combine(session, release.PackageName), Path.Combine(session, release.PackageName + ".sha256"), release.Version, staged, release.Names);
                }, cancellation);
            }
            string actual = FileVersionInfo.GetVersionInfo(Path.Combine(staged, release.Names.Executable)).ProductVersion?.Split('+')[0] ?? "";
            if (actual != release.Version.ToString()) throw new InvalidDataException("更新程序版本与发布版本不一致。");
            cancellation.ThrowIfCancellationRequested();
            // The new release's own updater installs it; it carries the release's names, which may differ from this build's.
            string stagedHelper = Path.Combine(session, "staged", release.Names.Updater);
            if (!File.Exists(stagedHelper)) throw new InvalidDataException("更新包缺少更新组件。");
            File.Copy(stagedHelper, Path.Combine(session, release.Names.Updater), true);
            using var process = Process.GetCurrentProcess();
            var plan = new UpdatePlan(process.Id, process.StartTime.ToUniversalTime().Ticks, install, session, release.Version.ToString(), resumeService());
            File.WriteAllText(Path.Combine(session, "plan.json"), JsonSerializer.Serialize(plan, UpdatePlanJsonContext.Default.UpdatePlan));
            return session;
        }
        catch { try { Directory.Delete(session, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; }
    }

    private static async Task DownloadAsync(DesktopRelease release, string session, string[] assets, long total, string what, string note, IProgress<UpdateProgress> progress, CancellationToken cancellation, string proxyUrl)
    {
        using var download = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var arguments = new List<string> { "release", "download", "v" + release.Version, "--repo", UpdateFeed.Repository };
        foreach (string asset in assets) { arguments.Add("--pattern"); arguments.Add(asset); }
        arguments.Add("--dir"); arguments.Add(session);
        // Stall detection ends hung connections, so the overall limit only bounds very slow but steady downloads.
        var task = UpdateChecker.RunGhAsync(arguments.ToArray(), TimeSpan.FromMinutes(60), download.Token, proxyUrl);
        var watch = new DownloadWatch(StallLimit);
        bool stalled = false;
        while (!task.IsCompleted && !cancellation.IsCancellationRequested)
        {
            await Task.WhenAny(task, Task.Delay(500, cancellation)).ConfigureAwait(true);
            if (task.IsCompleted || cancellation.IsCancellationRequested) break;
            long bytes = 0;
            foreach (string asset in assets)
                try { string path = Path.Combine(session, asset); if (File.Exists(path)) bytes += new FileInfo(path).Length; } catch (IOException) { }
            progress.Report(DownloadWatch.Report(bytes, total, what, note));
            if (watch.Stalled(bytes, DateTimeOffset.UtcNow)) { stalled = true; download.Cancel(); break; }
        }
        try { await task.ConfigureAwait(true); }
        catch (OperationCanceledException) when (stalled && !cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"下载已有 {StallLimit.TotalSeconds:0} 秒没有收到数据，已停止。" + (proxyUrl.Length == 0
                ? "使用 Clash 等透明代理时，可在“设置与更新”填写其 HTTP 代理端口（例如 http://127.0.0.1:7897）后重试。"
                : "请检查“设置与更新”中的代理是否可用后重试。"));
        }
    }

    public static void Launch(string session)
    {
        string helper = UpdateProduct.Known.Select(p => Path.Combine(session, p.Updater)).FirstOrDefault(File.Exists) ?? throw new IOException("未找到更新组件。");
        var info = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = session };
        info.ArgumentList.Add(Path.Combine(session, "plan.json"));
        using var updater = Process.Start(info) ?? throw new IOException("未能启动更新组件。");
    }

    public static bool ConfirmRestart(string[] args)
    {
        if (args.Length != 2 || args[0] != "--update-session") return false;
        string session = Path.GetFullPath(args[1]);
        if (!string.Equals(Path.GetDirectoryName(session), Path.GetFullPath(Cache), StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(Path.GetFileName(session), "N", out _)) throw new IOException("更新重启参数无效。");
        UpdatePackage.NoLinks(session);
        var plan = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(session, "plan.json")), UpdatePlanJsonContext.Default.UpdatePlan) ?? throw new IOException("更新重启信息缺失。");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.InstallDirectory)), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase) || plan.Version != App.Version)
            throw new IOException("更新重启版本不匹配。");
        File.WriteAllText(Path.Combine(session, "ready"), App.Version);
        return plan.ResumeService;
    }

    public static void CleanCompleted()
    {
        string install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        // Best-effort and off the UI thread: a large installation folder must not delay startup.
        if (File.Exists(Path.Combine(install, UpdatePackage.Executable)))
            _ = Task.Run(() => { try { UpdatePackage.CleanStaleTemporaries(install); } catch (Exception) { } });
        if (!Directory.Exists(Cache)) return;
        UpdatePackage.NoLinks(Cache);
        foreach (string session in Directory.EnumerateDirectories(Cache))
        {
            if (!Guid.TryParseExact(Path.GetFileName(session), "N", out _) || !File.Exists(Path.Combine(session, "complete"))) continue;
            try { UpdatePackage.NoLinks(session); Directory.Delete(session, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
