using System;
using System.IO;
using System.Security;
using System.Windows;
using EveProxy.Core;

namespace EveProxy;

public partial class MainWindow
{
    // Both are replaceable so UiChecks can drive the switch against a throwaway registry key.
    private StartupRegistration startupRegistration = StartupRegistration.CurrentUser;
    private Func<string?> startupExecutable = DefaultStartupExecutable;
    // Set while the window itself writes IsChecked, so only a user's or an assistive tool's toggle acts.
    private bool syncingStartup;

    // Only the installed EveProxy.exe on the default data directory registers itself: a logon start
    // cannot carry EVEPROXY_DATA_DIR, and test or check processes must never touch the real startup list.
    private static string? DefaultStartupExecutable()
    {
        string? exe = Environment.ProcessPath;
        return exe != null && PrivateStorage.UsesDefaultRoot && StartupEntry.IsUsableExecutable(exe)
            && string.Equals(Path.GetFileName(exe), UpdatePackage.Executable, StringComparison.OrdinalIgnoreCase) ? exe : null;
    }

    private void ShowStartupState(bool isOn, bool enabled, string text)
    {
        syncingStartup = true;
        try { AutoStartBox.IsChecked = isOn; AutoStartBox.IsEnabled = enabled; AutoStartStatus.Text = text; }
        finally { syncingStartup = false; }
    }

    private void RefreshStartupState()
    {
        string? exe = startupExecutable();
        if (exe == null)
        {
            ShowStartupState(false, false, $"只有在默认数据目录下运行 {UpdatePackage.Executable} 时才能设置开机自启；使用 EVEPROXY_DATA_DIR 等自定义数据目录时，请用下方的静默启动参数自行配置。");
            return;
        }
        try
        {
            var status = startupRegistration.Read(exe);
            // A path too long for the Run key could only ever be stored, never run; an entry that is already on stays switchable off.
            if (!StartupEntry.FitsRunKey(exe) && status.State != StartupState.On) { ShowStartupState(false, false, StartupEntry.TooLongMessage); return; }
            ShowStartupState(status.State == StartupState.On, true, StartupEntry.Describe(status));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            ShowStartupState(false, true, "未能读取开机启动项：" + ex.Message);
        }
    }

    // Checked/Unchecked rather than Click: UI Automation's Toggle (screen readers, automation tools)
    // changes IsChecked without raising Click, and must still write or remove the entry.
    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (syncingStartup) return;
        string? exe = startupExecutable();
        bool enable = AutoStartBox.IsChecked == true;
        if (exe == null) { RefreshStartupState(); return; }
        try
        {
            if (enable) startupRegistration.Enable(exe); else startupRegistration.Disable();
            Tell(enable ? "已开启开机自动启动。" : "已关闭开机自动启动。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            Error(new IOException((enable ? "未能开启" : "未能关闭") + "开机自动启动：" + ex.Message, ex));
        }
        // Whatever happened, the switch shows what Windows now holds.
        RefreshStartupState();
    }
}
