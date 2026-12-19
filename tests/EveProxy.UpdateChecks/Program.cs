using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using EveProxy.Core;

// A harmless fake desktop, used only in the temporary installation below.
if (args.Length == 2 && args[0] == "--update-session")
{
    // Record whether the other runtime patch was still installed when this new version started.
    File.WriteAllText(Path.Combine(args[1], "fixture-stale-runtime"), Directory.Exists(Path.Combine(AppContext.BaseDirectory, "runtime", "host", "fxr", "10.0.17")) ? "present" : "absent");
    File.WriteAllText(Path.Combine(args[1], "ready"), "fixture-ready");
    File.WriteAllText(Path.Combine(args[1], "fixture-pid"), Environment.ProcessId.ToString());
    await Task.Delay(TimeSpan.FromSeconds(30));
    return;
}

// Packaging check: the split update assets of a built release parse with the client's own code and rebuild
// exactly the full package, and a fresh installation of the release needs no runtime or engine download.
if (args.Length == 3 && args[0] == "--release")
{
    string dist = Path.GetFullPath(args[1]); var version = Version.Parse(args[2]);
    string name = $"EveProxy-{version}-win-x64";
    string work = Path.Combine(Path.GetTempPath(), "EveProxy-release-check-" + Guid.NewGuid().ToString("N"));
    try
    {
        var manifest = UpdateManifest.Parse(File.ReadAllText(Path.Combine(dist, UpdateManifest.FileName(version))), version);
        string split = Path.Combine(work, "split"), full = Path.Combine(work, "full");
        foreach (var component in manifest.Components)
            UpdatePackage.ExtractComponent(Path.Combine(dist, UpdateManifest.PackageName(version, component.Name)), version, component, split);
        UpdatePackage.ExtractVerified(Path.Combine(dist, name + ".zip"), Path.Combine(dist, name + ".zip.sha256"), version, full);
        static List<string> Tree(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => { using var stream = File.OpenRead(f); return Path.GetRelativePath(root, f).Replace('\\', '/').ToLowerInvariant() + " " + Convert.ToHexString(SHA256.HashData(stream)); })
            .Order(StringComparer.Ordinal).ToList();
        var fromComponents = Tree(split); var fromPackage = Tree(full);
        if (!fromComponents.SequenceEqual(fromPackage)) throw new Exception("The component packages do not rebuild the full package.");
        if (!manifest.Needed(full).Select(c => c.Name).SequenceEqual(new[] { UpdateManifest.App })) throw new Exception("A fresh installation must not need the runtime or engine packages again.");
        Console.WriteLine($"PASS: the split update assets of {version} rebuild the full package ({fromPackage.Count} files: " +
            string.Join(", ", manifest.Components.Select(c => $"{c.Name} {c.Files.Count}")) + ")");
    }
    finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    return;
}

string? explicitUpdater = null;
if (args.Length == 2 && args[0] == "--updater")
    explicitUpdater = Path.GetFullPath(args[1]);
else if (args.Length != 0)
    throw new ArgumentException("Unexpected UpdateChecks arguments.");

int checks = 0;
void Check(bool ok, string why) { checks++; if (!ok) throw new Exception(why); }
void Reject(Action action, string why)
{
    bool rejected = false; try { action(); } catch (Exception ex) when (ex is IOException or InvalidDataException) { rejected = true; }
    Check(rejected, why);
}
// The GitHub repository is named once; release lookup, package download and the releases page derive from it.
Check(UpdateFeed.Repository == "Lord-Eve/eveproxy-llm-gateway" && UpdateFeed.ReleasesUrl == "https://github.com/" + UpdateFeed.Repository + "/releases", "The releases page must be built from UpdateFeed.Repository.");
string sources = AppContext.BaseDirectory;
while (!File.Exists(Path.Combine(sources, "global.json")) || !Directory.Exists(Path.Combine(sources, "src")))
    sources = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(sources)) ?? throw new DirectoryNotFoundException("UpdateChecks must run from a source checkout.");
string Source(string relative) => File.ReadAllText(Path.Combine(sources, relative));
Check(Source("src/EveProxy/UpdateChecker.cs").Contains("\"repos/\" + UpdateFeed.Repository + \"/releases?per_page=100\""), "The release lookup must query the repository named by UpdateFeed.Repository.");
Check(Source("src/EveProxy/UpdateService.cs").Contains("\"--repo\", UpdateFeed.Repository"), "The package download must use the repository named by UpdateFeed.Repository.");
// Spelled in two parts so that a repository-wide grep for the old name only finds the names kept on purpose.
const string oldRepository = "deepseek" + "-desktop";
const string grokIdentifier = "request.Headers.Add(\"x-grok-client-identifier\", \"" + oldRepository + "\");";
const string repositoryDeclaration = "public const string Repository = \"Lord-Eve/eveproxy-llm-gateway\";";
// Only text sources are scanned; binary assets such as icons and fonts are skipped. Violations are collected
// so that each rule counts as one check, whatever the size of the source tree.
string[] textSources = { ".cs", ".xaml", ".csproj", ".props", ".targets", ".manifest", ".json", ".md", ".txt", ".xml", ".config", ".resx" };
var oldNameLeft = new List<string>();
var repositoryElsewhere = new List<string>();
foreach (string file in Directory.EnumerateFiles(Path.Combine(sources, "src"), "*", SearchOption.AllDirectories))
{
    string relative = Path.GetRelativePath(sources, file).Replace('\\', '/');
    if (relative.Contains("/bin/") || relative.Contains("/obj/") || !textSources.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
    int number = 0;
    foreach (string line in File.ReadLines(file).Select(l => l.Trim()))
    {
        number++;
        if (line.Contains(oldRepository, StringComparison.OrdinalIgnoreCase) && !(relative == "src/EveProxy.Gateway/GrokClient.cs" && line == grokIdentifier))
            oldNameLeft.Add(relative + ":" + number);
        if (line.Contains("Lord-Eve", StringComparison.OrdinalIgnoreCase) && !(relative == "src/EveProxy.Core/UpdateFeed.cs" && line == repositoryDeclaration))
            repositoryElsewhere.Add(relative + ":" + number);
    }
}
Check(oldNameLeft.Count == 0, "The old repository name must not remain under src/ (only the Grok client identifier keeps it): " + string.Join(", ", oldNameLeft));
Check(repositoryElsewhere.Count == 0, "The repository may only be named by UpdateFeed.Repository: " + string.Join(", ", repositoryElsewhere));
string root = Path.Combine(Path.GetTempPath(), "EveProxy-update-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
const string package = "EveProxy-0.4.0-win-x64";
string zip = Path.Combine(root, package + ".zip"), checksum = zip + ".sha256";
void Archive(params (string Path, string Content)[] entries)
{
    using (var stream = File.Create(zip))
    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        foreach (var item in entries) { using var writer = new StreamWriter(archive.CreateEntry(item.Path).Open()); writer.Write(item.Content); }
    using var file = File.OpenRead(zip);
    File.WriteAllText(checksum, Convert.ToHexString(SHA256.HashData(file)) + "  " + package + ".zip\n");
}
(string, string)[] Required() => new[] { (package + "/EveProxy.exe", "new-app"), (package + "/EveProxy.Updater.exe", "new-helper"), (package + "/engine/ds-free-api.exe", "new-engine"), (package + "/engine-lock.json", "fixture-lock"), (package + "/runtime/host/fxr/10.0.16/hostfxr.dll", "new-fxr") };
try
{
    string staged = Path.Combine(root, "stage");
    Archive(Required());
    UpdatePackage.ExtractVerified(zip, checksum, new Version(0, 4, 0), staged);
    Check(File.ReadAllText(Path.Combine(staged, UpdatePackage.Executable)) == "new-app", "A matching ZIP and checksum must extract the expected release layout.");
    File.AppendAllText(zip, "tamper");
    Reject(() => UpdatePackage.ExtractVerified(zip, checksum, new Version(0, 4, 0), Path.Combine(root, "bad-hash")), "A modified archive must fail checksum verification before extraction.");
    foreach (string bad in new[] { package + "/../../escape.txt", package + "/C:/evil", package + "/source/CON.txt", package + "/source/COM¹.txt", package + "/source/lpt³.log", "other-release/file.txt", package + "/file:stream", package + "/dot./file" })
    {
        Archive(Required().Append((bad, "bad")).ToArray());
        string destination = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Reject(() => UpdatePackage.ExtractVerified(zip, checksum, new Version(0, 4, 0), destination), "Unsafe archive paths must be rejected: " + bad);
        Check(!Directory.Exists(destination), "Unsafe archives must be rejected before any output is created.");
    }
    Archive(Required().Append((package + "/eveproxy.EXE", "duplicate")).ToArray());
    Reject(() => UpdatePackage.ExtractVerified(zip, checksum, new Version(0, 4, 0), Path.Combine(root, "duplicate")), "Windows case-insensitive duplicate file names must be rejected.");
    Archive((package + "/README.md", "incomplete"));
    Reject(() => UpdatePackage.ExtractVerified(zip, checksum, new Version(0, 4, 0), Path.Combine(root, "incomplete")), "Incomplete releases must not be installed.");
    string install = Path.Combine(root, "install"), session = Path.Combine(root, "session");
    Directory.CreateDirectory(install); Directory.CreateDirectory(session);
    File.WriteAllText(Path.Combine(install, UpdatePackage.Executable), "old-app");
    File.WriteAllText(Path.Combine(install, "my-notes.txt"), "keep-me");
    string data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
    File.WriteAllText(Path.Combine(data, "settings.dpapi"), "fixture-encrypted-settings");
    string replacement = Path.Combine(session, "staged"); Directory.Move(staged, replacement);
    bool restarted = false;
    await UpdatePackage.InstallAsync(replacement, install, Path.Combine(session, "backup"), () => { restarted = true; return Task.CompletedTask; });
    Check(restarted && File.ReadAllText(Path.Combine(install, UpdatePackage.Executable)) == "new-app" && File.ReadAllText(Path.Combine(install, "my-notes.txt")) == "keep-me", "Installation must replace managed files and preserve unrelated user files.");
    Check(File.ReadAllText(Path.Combine(data, "settings.dpapi")) == "fixture-encrypted-settings", "Installation must not touch the external settings directory.");
    File.WriteAllText(Path.Combine(replacement, UpdatePackage.Executable), "broken-new-app");
    File.WriteAllText(Path.Combine(replacement, "new-file.txt"), "new");
    bool failed = false;
    try { await UpdatePackage.InstallAsync(replacement, install, Path.Combine(session, "backup-failure"), () => throw new IOException("fixture initialization failure")); } catch (IOException) { failed = true; }
    Check(failed && File.ReadAllText(Path.Combine(install, UpdatePackage.Executable)) == "new-app" && !File.Exists(Path.Combine(install, "new-file.txt")), "A failed restart must restore overwritten files and remove newly installed files.");
    string lockedStage = Path.Combine(session, "locked-stage"); Directory.CreateDirectory(lockedStage);
    File.WriteAllText(Path.Combine(lockedStage, "first.txt"), "new-first"); File.WriteAllText(Path.Combine(install, "first.txt"), "old-first");
    File.WriteAllText(Path.Combine(lockedStage, "locked.txt"), "new-locked"); File.WriteAllText(Path.Combine(install, "locked.txt"), "old-locked");
    using (var locked = new FileStream(Path.Combine(install, "locked.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        bool blocked = false;
        string blockedMessage = "";
        try { await UpdatePackage.InstallAsync(lockedStage, install, Path.Combine(session, "backup-locked"), () => throw new Exception("Must not restart"), TimeSpan.FromMilliseconds(150)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { blocked = true; blockedMessage = ex.Message; }
        Check(blocked && blockedMessage.Contains("locked.txt", StringComparison.Ordinal) && File.ReadAllText(Path.Combine(install, "first.txt")) == "old-first" && File.ReadAllText(Path.Combine(install, "locked.txt")) == "old-locked", "A locked target must report the locked file, leave its original intact and restore any earlier replacements.");
    }
    string transientStage = Path.Combine(session, "transient-stage"); Directory.CreateDirectory(transientStage);
    File.WriteAllText(Path.Combine(transientStage, UpdatePackage.Executable), "recovered-after-transient-lock");
    var transientLock = new FileStream(Path.Combine(install, UpdatePackage.Executable), FileMode.Open, FileAccess.Read, FileShare.Read);
    var releaseLockTask = Task.Run(async () => { await Task.Delay(320); transientLock.Dispose(); });
    bool transientRestarted = false;
    await UpdatePackage.InstallAsync(transientStage, install, Path.Combine(session, "backup-transient"), () => { transientRestarted = true; return Task.CompletedTask; });
    await releaseLockTask;
    Check(transientRestarted && File.ReadAllText(Path.Combine(install, UpdatePackage.Executable)) == "recovered-after-transient-lock" && !Directory.EnumerateFiles(install, "*.update-*").Any(), "Transient post-exit or antivirus file locks must be retried to completion without leaving temporary files.");
    string readOnlyTarget = Path.Combine(install, "readonly.txt");
    File.WriteAllText(readOnlyTarget, "old-readonly");
    File.SetAttributes(readOnlyTarget, FileAttributes.ReadOnly);
    try
    {
        string roStage = Path.Combine(session, "ro-stage"); Directory.CreateDirectory(roStage);
        File.WriteAllText(Path.Combine(roStage, "readonly.txt"), "new-readonly");
        var sw = Stopwatch.StartNew();
        string roError = "";
        try { await UpdatePackage.InstallAsync(roStage, install, Path.Combine(session, "backup-ro"), () => throw new Exception("Must not restart")); }
        catch (IOException ex) { roError = ex.Message; }
        sw.Stop();
        Check(roError.Length > 0 && !roError.Contains("占用", StringComparison.Ordinal) && sw.Elapsed < TimeSpan.FromSeconds(2) && File.ReadAllText(readOnlyTarget) == "old-readonly", "Permanent non-lock errors such as read-only targets must fail immediately without waiting out the lock retry window or blaming Explorer/antivirus.");
    }
    finally
    {
        File.SetAttributes(readOnlyTarget, FileAttributes.Normal);
        File.Delete(readOnlyTarget);
    }
    string staleTemp = Path.Combine(install, "EveProxy.exe.update-0123456789abcdef0123456789abcdef");
    string userDraft = Path.Combine(install, "notes.update-draft.txt");
    File.WriteAllText(staleTemp, "stale-temp");
    File.WriteAllText(userDraft, "keep-user-draft");
    UpdatePackage.CleanStaleTemporaries(install);
    Check(!File.Exists(staleTemp) && File.Exists(userDraft), "CleanStaleTemporaries must remove leftover .update-<32hex> files without touching unrelated user files.");
    // v1.0.1: CleanStaleTemporaries must refuse to walk a Git workspace.
    string gitWork = Path.Combine(root, "git-workspace");
    Directory.CreateDirectory(Path.Combine(gitWork, ".git"));
    string gitTemp = Path.Combine(gitWork, "EveProxy.exe.update-abcdef0123456789abcdef0123456789");
    File.WriteAllText(gitTemp, "do-not-delete-in-git");
    UpdatePackage.CleanStaleTemporaries(gitWork);
    Check(File.Exists(gitTemp), "CleanStaleTemporaries must never delete files inside a Git workspace.");
    // v1.0.1: rollback must retry a transient file lock on the target being restored instead of failing with AggregateException.
    {
        string rbStage = Path.Combine(session, "rb-lock-stage"); Directory.CreateDirectory(rbStage);
        File.WriteAllText(Path.Combine(rbStage, UpdatePackage.Executable), "bad-new-exe");
        string beforeExe = File.ReadAllText(Path.Combine(install, UpdatePackage.Executable));
        string rbException = "";
        bool rbAggregate = false;
        try
        {
            await UpdatePackage.InstallAsync(rbStage, install, Path.Combine(session, "backup-rb-lock"), () =>
            {
                // Hold a brief read lock on the replaced executable right as rollback begins.
                var rbLock = new FileStream(Path.Combine(install, UpdatePackage.Executable), FileMode.Open, FileAccess.Read, FileShare.Read);
                _ = Task.Run(async () => { await Task.Delay(250); rbLock.Dispose(); });
                throw new IOException("fixture: restart failed while exe briefly locked");
            }, TimeSpan.FromSeconds(2));
        }
        catch (AggregateException) { rbAggregate = true; }
        catch (IOException ex) { rbException = ex.Message; }
        Check(!rbAggregate && rbException.Contains("restart failed") && File.ReadAllText(Path.Combine(install, UpdatePackage.Executable)) == beforeExe,
            "Rollback must retry transient file locks and restore the original file cleanly without throwing AggregateException.");
    }
    Directory.CreateDirectory(Path.Combine(install, ".git"));
    Reject(() => UpdatePackage.ValidateInstall(install, session), "Self-update must refuse a Git workspace."); Directory.Delete(Path.Combine(install, ".git"));
    Reject(() => UpdatePackage.ValidateInstall(install, Path.Combine(install, "cache")), "The update cache must stay outside the installation.");

    // Run the actual updater process against a fake desktop and a disposable parent process.
    string liveSession = Path.Combine(root, "live-session"), liveInstall = Path.Combine(root, "live-install");
    Directory.CreateDirectory(liveSession); Directory.CreateDirectory(liveInstall);
    if (explicitUpdater != null)
    {
        Check(File.Exists(explicitUpdater), "The specified published updater executable must exist.");
        File.Copy(explicitUpdater, Path.Combine(liveSession, UpdatePackage.Updater));
    }
    else
    {
        string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string helperBin = Path.Combine(repo, "src/EveProxy.Updater/bin", configuration, "net10.0-windows");
        foreach (string file in Directory.EnumerateFiles(helperBin)) File.Copy(file, Path.Combine(liveSession, Path.GetFileName(file)));
    }
    string liveStage = Path.Combine(liveSession, "staged"); Directory.CreateDirectory(liveStage);
    foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory)) File.Copy(file, Path.Combine(liveStage, Path.GetFileName(file)));
    File.Copy(Path.Combine(liveStage, "EveProxy.UpdateChecks.exe"), Path.Combine(liveStage, UpdatePackage.Executable));
    // The installation the rename bridge leaves: its programs carry the legacy names, which this release replaces.
    File.WriteAllText(Path.Combine(liveInstall, UpdateProduct.Legacy.Executable), "old-fixture");
    File.WriteAllText(Path.Combine(liveInstall, UpdateProduct.Legacy.Updater), "old-updater");
    // A runtime update to a lower patch (as when a release rolls back a faulty .NET patch): the installed higher patch,
    // which the application host would prefer, must be gone before the new version starts.
    foreach (var (relative, text) in new[] { ("runtime/host/fxr/10.0.17/hostfxr.dll", "other-fxr"), ("runtime/host/fxr/10.0.16/hostfxr.dll", "new-fxr") })
    {
        string path = Path.Combine(relative.StartsWith("runtime/host/fxr/10.0.17", StringComparison.Ordinal) ? liveInstall : liveStage, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text);
    }
    using var parent = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true })!;
    // Feed a frozen v0.4.0–v1.0.0 wire-format JSON payload so any breaking change to UpdatePlan's contract is caught.
    string planFile = Path.Combine(liveSession, "plan.json");
    string frozenWireJson =
        "{" +
        $"\"ParentId\":{parent.Id}," +
        $"\"ParentStarted\":{parent.StartTime.ToUniversalTime().Ticks}," +
        $"\"InstallDirectory\":{JsonSerializer.Serialize(liveInstall)}," +
        $"\"SessionDirectory\":{JsonSerializer.Serialize(liveSession)}," +
        "\"Version\":\"0.4.0\"," +
        "\"ResumeService\":false" +
        "}";
    File.WriteAllText(planFile, frozenWireJson);
    var helperInfo = new ProcessStartInfo(Path.Combine(liveSession, UpdatePackage.Updater)) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = liveSession };
    helperInfo.ArgumentList.Add(planFile);
    using var helper = Process.Start(helperInfo)!;
    try
    {
        await Task.Delay(500);
        Check(File.ReadAllText(Path.Combine(liveInstall, UpdateProduct.Legacy.Executable)) == "old-fixture" && !File.Exists(Path.Combine(liveInstall, UpdatePackage.Executable)), "The updater must wait for the original desktop process to exit before replacing files.");
        parent.Kill(true); await parent.WaitForExitAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await helper.WaitForExitAsync(deadline.Token);
        Check(helper.ExitCode == 0 && File.Exists(Path.Combine(liveSession, "complete")) && File.Exists(Path.Combine(liveSession, "ready")), "The actual updater must launch the new desktop, observe readiness and complete successfully.");
        Check(File.ReadAllText(Path.Combine(liveSession, "fixture-stale-runtime")) == "absent" && !Directory.Exists(Path.Combine(liveInstall, "runtime", "host", "fxr", "10.0.17")) &&
              File.ReadAllText(Path.Combine(liveInstall, "runtime", "host", "fxr", "10.0.16", "hostfxr.dll")) == "new-fxr",
            "A runtime update must remove the other runtime patch before the new version starts, and keep the new runtime.");
        Check(File.Exists(Path.Combine(liveInstall, UpdatePackage.Executable)) && !File.Exists(Path.Combine(liveInstall, UpdateProduct.Legacy.Executable)) && !File.Exists(Path.Combine(liveInstall, UpdateProduct.Legacy.Updater)),
            "Updating the bridge's legacy-named installation must start EveProxy.exe and remove the legacy programs.");
    }
    finally
    {
        if (!parent.HasExited) { parent.Kill(true); await parent.WaitForExitAsync(); }
        if (!helper.HasExited) { helper.Kill(true); await helper.WaitForExitAsync(); }
        string pid = Path.Combine(liveSession, "fixture-pid");
        if (File.Exists(pid)) try { using var fake = Process.GetProcessById(int.Parse(File.ReadAllText(pid))); fake.Kill(true); await fake.WaitForExitAsync(); } catch (ArgumentException) { }
    }
    Console.WriteLine($"PASS: {checks} update package, rollback and real updater process checks (temporary installation only)");
}
finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
