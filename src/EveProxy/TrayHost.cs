using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

namespace EveProxy;

internal sealed class TrayHost : IDisposable
{
    private readonly Forms.NotifyIcon tray;
    private readonly Icon trayIcon;

    public TrayHost(Action onOpen, Func<Task> onStop, Func<Task> onQuit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 EveProxy", null, (_, _) => onOpen());
        menu.Items.Add("停止服务", null, async (_, _) => await onStop());
        menu.Items.Add("退出程序", null, async (_, _) => await onQuit());

        using var resource = Application.GetResourceStream(new Uri("pack://application:,,,/EveProxy;component/Assets/eveproxy.ico"))!.Stream;
        using var icon = new Icon(resource, Forms.SystemInformation.SmallIconSize);
        trayIcon = (Icon)icon.Clone();
        tray = new Forms.NotifyIcon
        {
            Text = "EveProxy · 已停止",
            Icon = trayIcon,
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => onOpen();
    }

    public void SetStatus(string statusText) => tray.Text = "EveProxy · " + statusText;

    public void Dispose()
    {
        tray.Dispose();
        trayIcon.Dispose();
    }
}
