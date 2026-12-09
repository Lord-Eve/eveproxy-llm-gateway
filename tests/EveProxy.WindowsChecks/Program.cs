using System.Diagnostics;
using System.Security.AccessControl;
using System.Text;
using EveProxy;
using EveProxy.Core;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("These checks require Windows.");
var root = Path.Combine(Path.GetTempPath(), "EveProxy-checks-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", root);
// A legacy data-directory variable left in the developer's shell must not redirect these checks.
Environment.SetEnvironmentVariable("DEEPSEEK_DESKTOP_DATA_DIR", null);
int checks = 0;
void Check(bool ok, string message) { checks++; if (!ok) throw new Exception(message); }
try
{
    var s = new Settings();
    s.Accounts.Add(new Account { Name = "测试", Login = "fixture@example.test", Password = "fixture-password-only", DeviceId = "fixture-device-only" });
    PrivateStorage.Save(s);
    var loaded = PrivateStorage.Load();
    Check(loaded.ApiKey == s.ApiKey && loaded.Accounts[0].Password == s.Accounts[0].Password, "DPAPI must round-trip for the current user.");
    var disk = File.ReadAllBytes(PrivateStorage.SettingsPath);
    Check(!Encoding.UTF8.GetString(disk).Contains(s.ApiKey) && !Encoding.UTF8.GetString(disk).Contains(s.Accounts[0].Password), "Settings file must not contain plaintext credentials.");
    var acl = new DirectoryInfo(root).GetAccessControl();
    Check(acl.AreAccessRulesProtected, "Data directory must disable inherited permissions.");
    Check(acl.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier)).Count == 1, "Data directory must grant only the current user an explicit access rule.");
    s.Provider = Providers.Qingyan;
    s.Accounts.Add(new Account { Provider = Providers.Qingyan, RefreshToken = "fixture-qingyan-original-token" });
    PrivateStorage.Save(s);
    s.Accounts[1].RefreshToken = "fixture-qingyan-rotated-token";
    PrivateStorage.Save(s);
    loaded = PrivateStorage.Load();
    Check(loaded.Provider == Providers.Qingyan && loaded.Accounts[1].RefreshToken == "fixture-qingyan-rotated-token" && loaded.Accounts[0].Password == "fixture-password-only" && loaded.ApiKey == s.ApiKey, "Encrypted token rotation must preserve other-platform accounts and the local key across reloads.");
    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(PrivateStorage.SettingsPath)).Contains("fixture-qingyan-rotated-token"), "Qingyan tokens must remain encrypted on disk.");
    s.Provider = Providers.Grok;
    s.Accounts.Add(new Account { Provider = Providers.Grok, AccessToken = "fixture-grok-access-only", RefreshToken = "fixture-grok-refresh-only", TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });
    PrivateStorage.Save(s);
    var grok = PrivateStorage.Load();
    Check(grok.Accounts[2].Id == s.Accounts[2].Id && grok.Accounts[2].AccessToken == s.Accounts[2].AccessToken && grok.Accounts[2].TokenExpiresAt == s.Accounts[2].TokenExpiresAt && grok.Accounts[1].RefreshToken == s.Accounts[1].RefreshToken, "Grok OAuth credentials must round-trip through DPAPI without changing Qingyan data.");
    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(PrivateStorage.SettingsPath)).Contains("fixture-grok-access-only"), "Grok access tokens must not be plaintext on disk.");
    s.Provider = Providers.WorkBuddy;
    s.Accounts.Add(new Account { Provider = Providers.WorkBuddy, AccessToken = "fixture-buddy-access-only", RefreshToken = "fixture-buddy-refresh-only", TokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(), BuddyUserId = "fixture-buddy-user", BuddyDomain = "www.workbuddy.ai", BuddyEnterpriseId = "", BuddyAccountType = "personal", BuddyRefreshExpiresAt = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds() });
    s.WorkBuddyModel = "deepseek-v4.1-flash-sg";
    PrivateStorage.Save(s);
    var buddy = PrivateStorage.Load();
    Check(buddy.Provider == Providers.WorkBuddy && buddy.WorkBuddyModel == s.WorkBuddyModel && buddy.Accounts[3].Id == s.Accounts[3].Id && buddy.Accounts[3].BuddyUserId == "fixture-buddy-user" && buddy.Accounts[3].BuddyDomain == "www.workbuddy.ai" && buddy.Accounts[3].BuddyRefreshExpiresAt == s.Accounts[3].BuddyRefreshExpiresAt && buddy.Accounts[2].AccessToken == s.Accounts[2].AccessToken, "Buddy authorization metadata and model must round-trip without changing the other providers.");
    s.Accounts[3].RefreshToken = "fixture-buddy-rotated-refresh";
    PrivateStorage.Save(s);
    Check(PrivateStorage.Load().Accounts[3].RefreshToken == "fixture-buddy-rotated-refresh", "Rotated Buddy refresh tokens must survive encrypted reload.");
    var buddyDisk = Encoding.UTF8.GetString(File.ReadAllBytes(PrivateStorage.SettingsPath));
    Check(!buddyDisk.Contains("fixture-buddy-access-only") && !buddyDisk.Contains("fixture-buddy-rotated-refresh") && !buddyDisk.Contains("fixture-buddy-user"), "Buddy credentials and identity must remain encrypted on disk.");
    s.Provider = Providers.DeepAi;
    s.DeepAiModel = "deepseek-v4.1-flash";
    s.Accounts.Add(new Account { Provider = Providers.DeepAi, Name = "DeepAI fixture", AccessToken = "fixture-deepai-apikey-0123456789", Login = "fixture-deepai-user" });
    PrivateStorage.Save(s);
    var deepAi = PrivateStorage.Load();
    Check(deepAi.Provider == Providers.DeepAi && deepAi.DeepAiModel == "deepseek-v4.1-flash" && deepAi.Accounts[4].Id == s.Accounts[4].Id && deepAi.Accounts[4].AccessToken == "fixture-deepai-apikey-0123456789" && deepAi.Accounts[3].RefreshToken == s.Accounts[3].RefreshToken, "DeepAI Code Api-Key and model must round-trip through DPAPI without changing other providers.");
    var deepAiDisk = Encoding.UTF8.GetString(File.ReadAllBytes(PrivateStorage.SettingsPath));
    Check(!deepAiDisk.Contains("fixture-deepai-apikey-0123456789") && !deepAiDisk.Contains("fixture-deepai-user"), "DeepAI Code credentials must remain encrypted on disk.");
    File.WriteAllBytes(PrivateStorage.SettingsPath, [0, 1, 2, 3]);
    bool failedClosed = false;
    try { _ = PrivateStorage.Load(); } catch (System.ComponentModel.Win32Exception) { failedClosed = true; }
    Check(failedClosed && File.ReadAllBytes(PrivateStorage.SettingsPath).Length == 4, "Unreadable settings must not be silently reset or overwritten.");
    using var process = new Process { StartInfo = new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul") { UseShellExecute = false, CreateNoWindow = true } };
    var job = new ProcessJob();
    try
    {
        process.Start(); job.Assign(process); job.Dispose();
        Check(process.WaitForExit(5000), "Closing the app job must terminate its engine process.");
    }
    finally { job.Dispose(); if (!process.HasExited) process.Kill(true); }
    // One-time move of the legacy data folder (temporary folders only; the real %LOCALAPPDATA% is never touched).
    string legacy = Path.Combine(root, "legacy-data"), moved = Path.Combine(root, "eveproxy-data");
    Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", legacy);
    var before = new Settings(); before.Accounts.Add(new Account { Name = "迁移", Login = "move@example.test", Password = "fixture-move-password", DeviceId = "fixture-move-device" });
    PrivateStorage.Save(before);
    Check(!PrivateStorage.MigrateLegacyRoot(), "An explicit data directory must never be moved.");
    using (new FileStream(PrivateStorage.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(!PrivateStorage.MoveLegacyRoot(legacy, moved) && File.Exists(Path.Combine(legacy, "settings.dpapi")) && !Directory.Exists(moved),
            "A legacy folder with an open file must stay in place, untouched, until a later start.");
    Check(PrivateStorage.MoveLegacyRoot(legacy, moved) && !Directory.Exists(legacy), "The legacy data folder must move to the new location.");
    Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", moved);
    var after = PrivateStorage.Load();
    Check(after.Accounts.Single().Password == "fixture-move-password" && after.Accounts[0].DeviceId == "fixture-move-device", "Moved DPAPI settings must still decrypt.");
    Check(new DirectoryInfo(moved).GetAccessControl().AreAccessRulesProtected, "The moved folder must keep its private ACL.");
    Directory.CreateDirectory(legacy);
    Check(!PrivateStorage.MoveLegacyRoot(legacy, moved) && Directory.Exists(legacy) && File.Exists(Path.Combine(moved, "settings.dpapi")), "An existing new data folder must never be replaced.");
    Check(!PrivateStorage.MoveLegacyRoot(Path.Combine(root, "missing"), Path.Combine(root, "unused")) && !Directory.Exists(Path.Combine(root, "unused")), "Without a legacy folder nothing is created.");
    Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", root);

    // The data-directory variable: EVEPROXY_DATA_DIR, with the name builds up to 1.2.3 read still honored.
    string legacyVariable = Path.Combine(root, "legacy-variable"), newVariable = Path.Combine(root, "new-variable");
    try
    {
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", null);
        Environment.SetEnvironmentVariable("DEEPSEEK_DESKTOP_DATA_DIR", legacyVariable);
        Check(PrivateStorage.Root == Path.GetFullPath(legacyVariable) && !PrivateStorage.MigrateLegacyRoot(), "The legacy data-directory variable alone must still select the folder, and never migrate.");
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", newVariable);
        Check(PrivateStorage.Root == Path.GetFullPath(newVariable), "EVEPROXY_DATA_DIR must take precedence over the legacy variable.");
    }
    finally
    {
        Environment.SetEnvironmentVariable("DEEPSEEK_DESKTOP_DATA_DIR", null);
        Environment.SetEnvironmentVariable("EVEPROXY_DATA_DIR", root);
    }
    Check(!PrivateStorage.UsesDefaultRoot, "An isolated data directory must not count as the default one, so it never registers a logon start.");

    // Logon start against a throwaway HKCU key: the user's real Run list is never read or written here.
    string scratch = @"Software\EveProxy-checks-" + Guid.NewGuid().ToString("N");
    try
    {
        var startup = new StartupRegistration(Microsoft.Win32.Registry.CurrentUser, scratch + @"\Run", scratch + @"\StartupApproved\Run", StartupEntry.ValueName);
        string exe = Path.Combine(root, "带 空格", "EveProxy.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!); File.WriteAllBytes(exe, []);
        Check(startup.Read(exe).State == StartupState.Off, "A missing Run key must read as off.");
        string tooLong = Path.Combine(root, new string('长', 260), "EveProxy.exe");
        bool refused = false;
        try { startup.Enable(tooLong); } catch (ArgumentException) { refused = true; }
        Check(refused && Microsoft.Win32.Registry.CurrentUser.OpenSubKey(scratch + @"\Run") == null, "A command over 260 characters must be refused before anything is written.");
        startup.Disable();
        Check(startup.Read(exe).State == StartupState.Off, "Turning off an entry that does not exist must succeed.");
        startup.Enable(exe);
        using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(scratch + @"\Run")!)
            Check(run.GetValueKind(StartupEntry.ValueName) == Microsoft.Win32.RegistryValueKind.String && (string)run.GetValue(StartupEntry.ValueName)! == StartupEntry.Command(exe) && run.GetValueNames().Length == 1,
                "Enabling must write one quoted REG_SZ command under our own value name only.");
        Check(startup.Read(exe).State == StartupState.On, "An entry for this copy must read as on.");
        using (var approved = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(scratch + @"\StartupApproved\Run"))
        {
            approved.SetValue(StartupEntry.ValueName, new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
            approved.SetValue("Other App", new byte[] { 3, 0 }, Microsoft.Win32.RegistryValueKind.Binary);
        }
        Check(startup.Read(exe).State == StartupState.DisabledBySystem, "An entry disabled in Task Manager must not read as on.");
        startup.Enable(exe);
        using (var approved = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(scratch + @"\StartupApproved\Run")!)
            Check(approved.GetValue(StartupEntry.ValueName) == null && approved.GetValue("Other App") != null, "Enabling again must clear only our own disable flag.");
        Check(startup.Read(exe).State == StartupState.On, "After re-enabling, the entry must read as on.");
        string secondCopy = Path.Combine(root, "moved", "EveProxy.exe");
        var other = startup.Read(secondCopy);
        Check(other is { State: StartupState.OtherLocation, OtherExists: true } && StartupEntry.SamePath(other.OtherExecutable, exe), "Another copy must see the entry as pointing to the first copy.");
        File.Delete(exe);
        Check(startup.Read(secondCopy) is { State: StartupState.OtherLocation, OtherExists: false }, "An entry whose program is gone must say so.");
        using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(scratch + @"\Run", true)!) run.SetValue("Other App", "\"C:\\Other\\other.exe\"");
        startup.Disable();
        using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(scratch + @"\Run")!)
            Check(run.GetValue(StartupEntry.ValueName) == null && run.GetValue("Other App") != null, "Disabling must remove only our own value.");
        Check(startup.Read(secondCopy).State == StartupState.Off, "After disabling, every copy must read the entry as off.");
    }
    finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(scratch, false); }
    Console.WriteLine($"PASS: {checks} native Windows checks");
}
finally
{
    if (Directory.Exists(root)) Directory.Delete(root, true);
}
