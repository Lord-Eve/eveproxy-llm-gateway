using System;
using System.IO;
using EveProxy.Core;
using Microsoft.Win32;

namespace EveProxy;

// Reads and writes this program's own value in the current user's Run key and nothing else. The keys
// are parameters so WindowsChecks can work under a throwaway key instead of the real startup list.
internal sealed class StartupRegistration
{
    private readonly RegistryKey root;
    private readonly string runKey, approvedKey, valueName;

    internal StartupRegistration(RegistryKey root, string runKey, string approvedKey, string valueName)
    {
        this.root = root; this.runKey = runKey; this.approvedKey = approvedKey; this.valueName = valueName;
    }

    public static StartupRegistration CurrentUser { get; } = new(Registry.CurrentUser, StartupEntry.RunKey, StartupEntry.ApprovedKey, StartupEntry.ValueName);

    public StartupStatus Read(string executable)
    {
        using var run = root.OpenSubKey(runKey);
        object? value = run?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        // A value of another type under our name was not written by this program; show it as pointing elsewhere.
        string? command = value == null ? null : value as string ?? value.ToString() ?? "";
        using var approved = root.OpenSubKey(approvedKey);
        return StartupEntry.Evaluate(command, approved?.GetValue(valueName) as byte[], executable, LocalFileExists);
    }

    // Read runs on the UI thread at every activation. Probing an offline share or a disconnected mapped
    // drive waits for the SMB timeout, so network locations are reported as unchecked instead.
    // GetDriveType answers from the local drive table without contacting the server.
    private static bool? LocalFileExists(string path)
    {
        if (StartupEntry.IsNetworkPath(path)) return null;
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            try { if (new DriveInfo(path[..1]).DriveType == DriveType.Network) return null; }
            catch (ArgumentException) { return null; }
        }
        return File.Exists(path);
    }

    public void Enable(string executable)
    {
        string command = StartupEntry.Command(executable);
        using (var run = root.CreateSubKey(runKey, true)) run.SetValue(valueName, command, RegistryValueKind.String);
        // Turning it on here overrides an earlier disable in Task Manager, which would otherwise keep the entry from running.
        using var approved = root.OpenSubKey(approvedKey, true);
        approved?.DeleteValue(valueName, false);
    }

    // An entry that is already gone counts as off, the way Antigravity-Manager treats "file not found".
    public void Disable()
    {
        using (var run = root.OpenSubKey(runKey, true)) run?.DeleteValue(valueName, false);
        using var approved = root.OpenSubKey(approvedKey, true);
        approved?.DeleteValue(valueName, false);
    }
}
