using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using EveProxy.Core;

UpdatePlan? plan = null;
bool mayRestart = false;
try
{
    if (args.Length != 1) throw new IOException("更新参数缺失，请从主程序启动更新。");
    string planFile = Path.GetFullPath(args[0]);
    plan = JsonSerializer.Deserialize(File.ReadAllText(planFile), UpdatePlanJsonContext.Default.UpdatePlan) ?? throw new IOException("更新信息无效。");
    if (!string.Equals(Path.GetDirectoryName(planFile), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(Path.GetDirectoryName(planFile), plan.SessionDirectory, StringComparison.OrdinalIgnoreCase) ||
        !System.Version.TryParse(plan.Version, out _)) throw new IOException("更新暂存位置无效。");
    UpdatePackage.ValidateInstall(plan.InstallDirectory, plan.SessionDirectory);
    // A failed or slow shutdown must leave the installed files untouched.
    Process? parent = null;
    try { parent = Process.GetProcessById(plan.ParentId); } catch (ArgumentException) { }
    if (parent != null)
    {
        using (parent)
        {
            if (parent.StartTime.ToUniversalTime().Ticks != plan.ParentStarted) throw new IOException("更新进程标识已失效。");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await parent.WaitForExitAsync(timeout.Token);
        }
    }
    string targetExe = Path.Combine(plan.InstallDirectory, UpdatePackage.Executable);
    mayRestart = true;
    Process? restarted = null;
    try
    {
        await UpdatePackage.InstallAsync(Path.Combine(plan.SessionDirectory, "staged"), plan.InstallDirectory, Path.Combine(plan.SessionDirectory, "backup"), async () =>
        {
            var start = new ProcessStartInfo(targetExe) { UseShellExecute = false, WorkingDirectory = plan.InstallDirectory };
            start.ArgumentList.Add("--update-session"); start.ArgumentList.Add(plan.SessionDirectory);
            restarted = Process.Start(start) ?? throw new IOException("更新后无法重新启动程序。");
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (!File.Exists(Path.Combine(plan.SessionDirectory, "ready")))
            {
                if (restarted.HasExited || DateTime.UtcNow >= deadline)
                {
                    if (!restarted.HasExited) { restarted.Kill(true); await restarted.WaitForExitAsync(); }
                    throw new IOException("新版本未能正常初始化，已尝试恢复旧版本。");
                }
                await Task.Delay(250);
            }
        });
    }
    finally { restarted?.Dispose(); }
    File.WriteAllText(Path.Combine(plan.SessionDirectory, "complete"), plan.Version);
    // The small running updater is removed by the application on the next normal startup.
    foreach (string directory in new[] { "staged", "backup" })
        try { Directory.Delete(Path.Combine(plan.SessionDirectory, directory), true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    foreach (string file in Directory.EnumerateFiles(plan.SessionDirectory, "*.zip*"))
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}
catch (Exception ex)
{
    string detail = ex is AggregateException agg ? agg.InnerExceptions.FirstOrDefault()?.Message ?? agg.Message : ex.Message;
    if (plan != null)
    {
        // Keep backup and downloaded files for recovery on failure; never reset user settings.
        try { File.WriteAllText(Path.Combine(plan.SessionDirectory, "failed"), $"更新未完成，保留旧文件供恢复。\n{ex.GetType().Name}: {detail}"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (mayRestart && ex is not AggregateException && ex is not OperationCanceledException)
            // A rollback may have restored a build published under other names (the bridge's DeepSeekDesktop.exe):
            // start whichever known program is on disk.
            try
            {
                string? installed = UpdatePackage.InstalledExecutable(plan.InstallDirectory);
                if (installed != null) Process.Start(new ProcessStartInfo(installed) { UseShellExecute = false, WorkingDirectory = plan.InstallDirectory });
            }
            catch (Exception) { }
    }
    string reason = string.IsNullOrWhiteSpace(detail) ? "" : "\n\n原因：" + detail;
    NativeDialog.ShowError("更新未完成。" + (ex is AggregateException ? "恢复也遇到问题，请保留备份并手动恢复。" : "原版本和设置已保留，可稍后重试。") +
        reason +
        (plan == null ? "" : "\n\n更新备份位置：" + plan.SessionDirectory), "EveProxy 更新");
    Environment.ExitCode = 1;
}

internal static class NativeDialog
{
    private const uint MbOkIconError = 0x00000010;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    public static void ShowError(string text, string caption) => _ = MessageBoxW(IntPtr.Zero, text, caption, MbOkIconError);
}
