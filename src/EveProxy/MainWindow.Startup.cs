using System;
using System.IO;
using System.Security;
using System.Windows;
using EveProxy.Core;

namespace EveProxy;

public partial class MainWindow
{
    internal StartupRegistration Startup { get; set; } = StartupRegistration.CurrentUser;

    // Only the installed EveProxy.exe on the default data directory registers itself: a logon start
    // cannot carry EVEPROXY_DATA_DIR, and test or check processes must never touch the real startup list.
    private static string? StartupExecutable()
    {
        string? exe = Environment.ProcessPath;
        return exe != null && PrivateStorage.UsesDefaultRoot && StartupEntry.IsUsableExecutable(exe)
            && string.Equals(Path.GetFileName(exe), UpdatePackage.Executable, StringComparison.OrdinalIgnoreCase) ? exe : null;
    }

    private void RefreshStartupState()
    {
        string? exe = StartupExecutable();
        if (exe == null)
        {
            AutoStartBox.IsChecked = false; AutoStartBox.IsEnabled = false;
            AutoStartStatus.Text = $"只有在默认数据目录下运行 {UpdatePackage.Executable} 时才能设置开机自启；使用 EVEPROXY_DATA_DIR 等自定义数据目录时，请用下方的静默启动参数自行配置。";
            return;
        }
        try
        {
            var status = Startup.Read(exe);
            AutoStartBox.IsEnabled = true;
            AutoStartBox.IsChecked = status.State == StartupState.On;
            AutoStartStatus.Text = StartupEntry.Describe(status);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            AutoStartBox.IsChecked = false; AutoStartBox.IsEnabled = true;
            AutoStartStatus.Text = "未能读取开机启动项：" + ex.Message;
        }
    }

    private void AutoStart_Click(object sender, RoutedEventArgs e)
    {
        string? exe = StartupExecutable();
        bool enable = AutoStartBox.IsChecked == true;
        if (exe == null) { RefreshStartupState(); return; }
        try
        {
            if (enable) Startup.Enable(exe); else Startup.Disable();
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
