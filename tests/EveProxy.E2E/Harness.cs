using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using EveProxy.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Capturing;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace EveProxy.E2E;

internal sealed class CheckFailure(string message) : Exception(message);

// Drives the real desktop executable from outside, through UI Automation only. Every launch gets the given
// isolated data directory, a PATH that resolves `gh` to FakeGh and no proxy variables.
internal sealed class Harness(string app, bool clipboard, string artifacts) : IDisposable
{
    private readonly List<Process> launched = [];
    private readonly List<string> dataDirectories = [];
    public UIA3Automation Automation { get; } = new();
    public string App { get; } = app;
    public bool UseClipboard { get; } = clipboard;
    public string Version { get; } = FileVersionInfo.GetVersionInfo(app).ProductVersion?.Split('+')[0] ?? "";
    public int Checks { get; private set; }
    public Window? Current { get; private set; }

    public void Check(bool condition, string message)
    {
        Checks++;
        if (!condition) throw new CheckFailure(message);
    }

    // ------------------------------------------------------------------ processes and data

    public static string DefaultApp()
    {
        var bin = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        string configuration = bin.Parent!.Name;
        string repo = Path.GetFullPath(Path.Combine(bin.FullName, "..", "..", "..", "..", ".."));
        return Path.Combine(repo, "src", "EveProxy", "bin", configuration, "net10.0-windows", "EveProxy.exe");
    }

    public string NewDataDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "eveproxy-e2e-" + Guid.NewGuid().ToString("N"));
        dataDirectories.Add(path);
        return path;
    }

    public void WriteSettings(string dataDirectory, Settings settings)
    {
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", dataDirectory);
        PrivateStorage.Save(settings);
    }

    public Settings ReadSettings(string dataDirectory)
    {
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", dataDirectory);
        return PrivateStorage.Load();
    }

    public Process Launch(string dataDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo(App) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(App)! };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["EVEPROXY_DATA_DIR"] = dataDirectory;
        info.Environment["PATH"] = string.Join(';', FakeGh.Directory, Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        // The direct lookup on github.com is pointed at a closed local port, so it fails at once and the check falls back to FakeGh.
        info.Environment[UpdateLookup.OriginVariable] = FakeGh.ClosedOrigin;
        foreach (string name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "https_proxy", "http_proxy", "all_proxy" }) info.Environment.Remove(name);
        var process = Process.Start(info) ?? throw new CheckFailure("Could not start " + App);
        launched.Add(process);
        return process;
    }

    public Window MainWindow(Process process, int seconds = 60)
    {
        var window = WaitFor(() =>
        {
            process.Refresh();
            if (process.HasExited) throw new CheckFailure($"The program exited with code {process.ExitCode} before showing its window.");
            return process.MainWindowHandle == IntPtr.Zero ? null : Automation.FromHandle(process.MainWindowHandle).AsWindow();
        }, "the main window", seconds);
        WaitUntil(() => window.Title == "EveProxy" && Find(window, "ServiceStatus") != null, "the main window to finish loading", seconds);
        Current = window;
        return window;
    }

    public static void Kill(Process process)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: true);
        process.WaitForExit(15000);
    }

    public bool HasVisibleWindow(Process process)
    {
        bool visible = false;
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out uint pid);
            if (pid == process.Id && IsWindowVisible(handle)) visible = true;
            return true;
        }, IntPtr.Zero);
        return visible;
    }

    public static bool IsVisible(Window window) => IsWindowVisible(window.Properties.NativeWindowHandle.ValueOrDefault);

    // ------------------------------------------------------------------ waiting

    public T WaitFor<T>(Func<T?> probe, string what, int seconds = 15) where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        Exception? last = null;
        while (true)
        {
            try
            {
                var value = probe();
                if (value != null) return value;
            }
            catch (CheckFailure) { throw; }
            catch (Exception ex) { last = ex; }
            if (DateTime.UtcNow > deadline)
                throw new CheckFailure($"Timed out after {seconds}s waiting for {what}." + (last == null ? "" : $" Last error: {last.GetType().Name}: {last.Message}"));
            Thread.Sleep(150);
        }
    }

    public void WaitUntil(Func<bool> condition, string what, int seconds = 15)
    {
        Checks++;
        WaitFor(() => condition() ? "done" : null, what, seconds);
    }

    // ------------------------------------------------------------------ UI Automation

    public static AutomationElement? Find(AutomationElement root, string automationId) =>
        root.FindFirstDescendant(cf => cf.ByAutomationId(automationId));

    public static AutomationElement? FindByName(AutomationElement root, string name, ControlType type) =>
        root.FindFirstDescendant(cf => cf.ByName(name).And(cf.ByControlType(type)));

    public AutomationElement Get(AutomationElement root, string automationId, int seconds = 15) =>
        WaitFor(() => Find(root, automationId), "element " + automationId, seconds);

    public AutomationElement Named(AutomationElement root, string name, ControlType type, int seconds = 15) =>
        WaitFor(() => FindByName(root, name, type), $"{type} \"{name}\"", seconds);

    public static bool IsShown(AutomationElement? element) => element != null && !element.Properties.IsOffscreen.ValueOrDefault;

    public static string Text(AutomationElement element) =>
        element.Patterns.Value.TryGetPattern(out var value) ? value.Value.ValueOrDefault ?? "" : element.Properties.Name.ValueOrDefault ?? "";

    public string TextOf(AutomationElement root, string automationId) => Text(Get(root, automationId));

    public static void Invoke(AutomationElement element) => element.Patterns.Invoke.Pattern.Invoke();
    public static void Select(AutomationElement element) => element.Patterns.SelectionItem.Pattern.Select();
    public static bool IsSelected(AutomationElement element) => element.Patterns.SelectionItem.Pattern.IsSelected.ValueOrDefault;
    public static void Toggle(AutomationElement element) => element.Patterns.Toggle.Pattern.Toggle();
    public static void SetValue(AutomationElement element, string value) => element.Patterns.Value.Pattern.SetValue(value);

    // A modal message box owned by `owner`: its text, after pressing its only button.
    public string DismissDialog(Window owner, int seconds = 15)
    {
        var dialog = WaitFor(() => owner.ModalWindows.FirstOrDefault(), "a message box", seconds);
        string text = string.Join(" ", dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(t => t.Properties.Name.ValueOrDefault));
        var button = dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button)) ?? throw new CheckFailure("The message box has no button.");
        Invoke(button);
        WaitUntil(() => owner.ModalWindows.Length == 0, "the message box to close");
        return text;
    }

    // A top-level message box shown by another process (no owner window).
    public string DismissProcessDialog(Process process, int seconds = 30)
    {
        var dialog = WaitFor(() => Automation.GetDesktop()
            .FindAllChildren(cf => cf.ByProcessId(process.Id).And(cf.ByControlType(ControlType.Window)))
            .FirstOrDefault(), "a message box from the second launch", seconds);
        string text = string.Join(" ", dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(t => t.Properties.Name.ValueOrDefault));
        var button = dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button)) ?? throw new CheckFailure("The message box has no button.");
        Invoke(button);
        return text;
    }

    // Every interactive control a screen reader can reach needs a name. Template parts of a control are not
    // separate targets, and the window's own caption buttons belong to WPF-UI.
    public void CheckAccessibleNames(Window window, string context)
    {
        var missing = new List<string>();
        foreach (string own in new[] { "SidebarUpdateButton", "ThemeToggleButton" })
            if (Find(window, own) is { } button && IsShown(button) && string.IsNullOrWhiteSpace(button.Properties.Name.ValueOrDefault)) missing.Add(own);
        void Walk(AutomationElement element, int depth)
        {
            foreach (var child in element.FindAllChildren())
            {
                var type = child.Properties.ControlType.ValueOrDefault;
                string id = child.Properties.AutomationId.ValueOrDefault ?? "";
                // Template parts and scroll bars are parts of the control that owns them.
                if (id.StartsWith("PART_", StringComparison.Ordinal) || type == ControlType.ScrollBar) continue;
                bool interactive = type is ControlType.Button or ControlType.CheckBox or ControlType.RadioButton or ControlType.Edit or ControlType.ComboBox or ControlType.ListItem or ControlType.Hyperlink
                    || child.Patterns.ExpandCollapse.IsSupported;
                if (interactive && string.IsNullOrWhiteSpace(child.Properties.Name.ValueOrDefault))
                    missing.Add($"{type} id='{id}' class='{child.Properties.ClassName.ValueOrDefault}' at {child.Properties.BoundingRectangle.ValueOrDefault}");
                if (interactive && type != ControlType.ListItem) continue;
                if (depth < 60) Walk(child, depth + 1);
            }
        }
        Walk(window, 0);
        Check(missing.Count == 0, $"{context}: interactive controls without an accessible name: {string.Join("; ", missing.Distinct())}");
    }

    // No element of the window may show these values, in its name or its value.
    public void CheckNotShown(Window window, string context, params string[] secrets)
    {
        foreach (var element in window.FindAllDescendants())
        {
            string name = element.Properties.Name.ValueOrDefault ?? "";
            string value = "";
            try { if (element.Patterns.Value.TryGetPattern(out var pattern)) value = pattern.Value.ValueOrDefault ?? ""; }
            catch (Exception) { }
            foreach (string secret in secrets)
                Check(!name.Contains(secret, StringComparison.Ordinal) && !value.Contains(secret, StringComparison.Ordinal), $"{context}: a saved credential is visible in the UI Automation tree.");
        }
    }

    public void CheckInside(Window window, string context, params string[] automationIds)
    {
        var bounds = window.BoundingRectangle;
        foreach (string id in automationIds)
        {
            var rect = Get(window, id).BoundingRectangle;
            Check(rect.Width > 0 && rect.Left >= bounds.Left - 1 && rect.Right <= bounds.Right + 1 && rect.Bottom <= bounds.Bottom + 1,
                $"{context}: {id} at {rect} must stay inside the window {bounds}.");
        }
    }

    // ------------------------------------------------------------------ the local API

    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static (HttpStatusCode Status, string Body) Models(int port, string? key, string? origin = null)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/models");
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (origin != null) request.Headers.Add("Origin", origin);
        try
        {
            using var response = client.Send(request);
            return (response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        }
        catch (HttpRequestException) { return (0, ""); }
        catch (TaskCanceledException) { return (0, ""); }
    }

    public static bool Accepts(IPAddress address, int port)
    {
        using var client = new TcpClient(address.AddressFamily);
        try { return client.ConnectAsync(address, port).Wait(TimeSpan.FromSeconds(2)) && client.Connected; }
        catch (AggregateException) { return false; }
        catch (SocketException) { return false; }
    }

    public static IEnumerable<IPAddress> NonLoopbackAddresses() =>
        Dns.GetHostAddresses(Dns.GetHostName()).Where(a => !IPAddress.IsLoopback(a) && a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal);

    // ------------------------------------------------------------------ clipboard (only with --clipboard)

    public static string? ClipboardText()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    IntPtr data = GetClipboardData(13);
                    if (data == IntPtr.Zero) return null;
                    IntPtr pointer = GlobalLock(data);
                    try { return Marshal.PtrToStringUni(pointer); }
                    finally { GlobalUnlock(data); }
                }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(50);
        }
        return null;
    }

    // ------------------------------------------------------------------ failure evidence

    public void SaveEvidence(string reason)
    {
        try
        {
            Directory.CreateDirectory(artifacts);
            string stamp = DateTime.Now.ToString("HHmmss");
            Capture.Screen().ToFile(Path.Combine(artifacts, $"{stamp}-{reason}.png"));
            if (Current != null)
            {
                var tree = new StringBuilder();
                void Dump(AutomationElement element, int depth)
                {
                    tree.Append(' ', depth * 2).Append(element.Properties.ControlType.ValueOrDefault).Append(" id='")
                        .Append(element.Properties.AutomationId.ValueOrDefault).Append("' name='").Append(element.Properties.Name.ValueOrDefault)
                        .Append("' offscreen=").Append(element.Properties.IsOffscreen.ValueOrDefault).Append(" enabled=")
                        .Append(element.Properties.IsEnabled.ValueOrDefault).AppendLine();
                    if (depth < 40) foreach (var child in element.FindAllChildren()) Dump(child, depth + 1);
                }
                Dump(Current, 0);
                File.WriteAllText(Path.Combine(artifacts, $"{stamp}-{reason}-tree.txt"), tree.ToString(), new UTF8Encoding(false));
                // Also in the log, where CI failures are read.
                Console.Error.WriteLine("UI Automation tree at the failure:");
                foreach (string line in tree.ToString().Split('\n').Take(400)) Console.Error.WriteLine(line.TrimEnd('\r'));
            }
        }
        catch (Exception ex) { Console.Error.WriteLine("Could not save failure evidence: " + ex.Message); }
    }

    public void Dispose()
    {
        foreach (var process in launched)
        {
            try { Kill(process); } catch (InvalidOperationException) { }
            process.Dispose();
        }
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", null);
        foreach (string directory in dataDirectories)
            for (int attempt = 0; attempt < 10 && Directory.Exists(directory); attempt++)
            {
                try { Directory.Delete(directory, true); }
                catch (IOException) { Thread.Sleep(300); }
                catch (UnauthorizedAccessException) { Thread.Sleep(300); }
            }
        Automation.Dispose();
    }

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(IntPtr memory);
}

// The program checks github.com directly first and then falls back to `gh`; the checks make the first fail (ClosedOrigin)
// and resolve `gh` to a copy of this
// executable, which reports one newer release and refuses everything else, so nothing is ever downloaded.
internal static class FakeGh
{
    public const string Release = "99.0.0";
    // A loopback port that was free a moment ago: connections to it are refused, without touching the network.
    public static readonly string ClosedOrigin = ClosedPort();
    private static string ClosedPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start(); int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        return $"http://127.0.0.1:{port}/";
    }
    public static string Directory => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public static bool InvokedAsGh() =>
        string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "gh", StringComparison.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        if (args.Length > 0 && args[0] == "api")
        {
            Console.Out.Write($$"""[{"tag_name":"v{{Release}}","draft":false,"prerelease":false,"assets":[{"name":"EveProxy-{{Release}}-win-x64.zip","size":52428800}]}]""");
            return 0;
        }
        Console.Error.WriteLine("The end-to-end checks only list releases; nothing is downloaded.");
        return 1;
    }

    // The apphost finds EveProxy.E2E.dll next to itself, so the copy must live in this directory.
    public static void Install()
    {
        string self = Path.Combine(Directory, "EveProxy.E2E.exe");
        File.Copy(self, Path.Combine(Directory, "gh.exe"), overwrite: true);
    }
}
