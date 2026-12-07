using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using EveProxy.Core;

namespace EveProxy;

public partial class App : Application
{
    public static string Version { get; } = typeof(App).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private Mutex? instance;
    private EventWaitHandle? startRequest;
    private RegisteredWaitHandle? startRequestWait;
    protected override void OnStartup(StartupEventArgs e)
    {
        // A check process (UiChecks) uses App only for its resources and builds its own window. WPF still raises Startup
        // once its dispatcher runs, which used to open a second, real window with a tray icon; only this program starts one.
        if (Assembly.GetEntryAssembly() != typeof(App).Assembly) { base.OnStartup(e); return; }
        string scope = InstanceScope();
        bool startService = ServiceLaunch.Has(e.Args, ServiceLaunch.StartServiceArgument), startInTray = ServiceLaunch.Has(e.Args, ServiceLaunch.TrayArgument);
        bool updateSession = e.Args.Length == 2 && e.Args[0] == "--update-session";
        // Opened before the mutex so the running instance always shares the event a later launch signals.
        // The legacy names are kept so that this build and an older one never run side by side on the same data.
        startRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\DeepSeekDesktop-StartService-" + scope);
        instance = new Mutex(true, "Local\\DeepSeekDesktop-User-" + scope, out bool first);
        if (!first && updateSession)
        {
            try { first = instance.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            // Startup scripts and update restarts must never be held up by a dialog.
            if (startService) startRequest.Set();
            else if (!startInTray && !updateSession) MessageBox.Show("EveProxy 已在运行，请从系统托盘打开。", "EveProxy");
            Shutdown(); return;
        }
        if (!updateSession) PrivateStorage.MigrateLegacyRoot();
        base.OnStartup(e);
        var window = new MainWindow();
        if (startInTray) window.StartInTray(); else window.Show();
    }
    internal void ListenForStartRequests(Action requested) =>
        startRequestWait = startRequest == null ? null : ThreadPool.RegisterWaitForSingleObject(startRequest, (_, _) => requested(), null, Timeout.Infinite, false);
    // An isolated data directory is a separate instance, so testing it cannot signal the user's running program.
    private static string InstanceScope()
    {
        static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
        string root = Normalize(PrivateStorage.Root);
        // The legacy folder is the same default data before and after its one-time move, and an older build uses it.
        bool standard = root == Normalize(PrivateStorage.DefaultRoot) || root == Normalize(PrivateStorage.LegacyRoot);
        return Environment.UserName + (standard ? "" : "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..16]);
    }
    protected override void OnExit(ExitEventArgs e) { startRequestWait?.Unregister(null); startRequest?.Dispose(); instance?.Dispose(); base.OnExit(e); }
}
