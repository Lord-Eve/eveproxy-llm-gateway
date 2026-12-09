namespace EveProxy.Core;

public enum StartupState { Off, On, OtherLocation, DisabledBySystem }

// What the current user's startup entry says. OtherExecutable names the program an entry of ours
// launches when it is not this copy (the folder was moved, or another copy registered itself).
public sealed record StartupStatus(StartupState State, string? OtherExecutable = null, bool OtherExists = true);

// Logon start follows the per-user Run key, as tauri-plugin-autostart does on Windows: no elevation,
// no scheduled task. Like clash-verge-rev, the switch shows what Windows actually holds rather than a
// saved flag, so an entry removed or disabled outside the program is never reported as on.
public static class StartupEntry
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Task Manager's "Startup apps" and Settings > Apps > Startup record a user's disable here,
    // keeping the Run value but no longer launching it.
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    public const string ValueName = "EveProxy";

    // Logon start stays in the tray; the local service then resumes as the user last left it.
    public static string Command(string executable)
    {
        string exe = (executable ?? "").Trim();
        if (!IsUsableExecutable(exe)) throw new ArgumentException("开机启动项只能指向一个完整路径的 .exe 文件。");
        return $"\"{exe}\" {ServiceLaunch.TrayArgument}";
    }

    public static bool IsUsableExecutable(string exe) =>
        exe.Length is > 7 and < 32768 && !exe.Contains('"') && !exe.Any(char.IsControl) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && (exe.Length > 2 && char.IsAsciiLetter(exe[0]) && exe[1] == ':' && exe[2] is '\\' or '/' || exe.StartsWith(@"\\", StringComparison.Ordinal));

    // The program a Run command launches: the quoted first token, or else everything up to the
    // first ".exe" followed by the end or a space (Windows resolves unquoted paths the same way).
    public static string? ExecutableOf(string? command)
    {
        string text = (command ?? "").Trim();
        if (text.Length == 0) return null;
        if (text[0] == '"')
        {
            int close = text.IndexOf('"', 1);
            return close > 1 ? text[1..close].Trim() : null;
        }
        int at = 0;
        while ((at = text.IndexOf(".exe", at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = at + 4;
            if (end == text.Length || text[end] == ' ') return text[..end];
            at = end;
        }
        return null;
    }

    public static bool SamePath(string? left, string? right)
    {
        static string Normalize(string path) => path.Trim().Replace('/', '\\').TrimEnd('\\');
        return left != null && right != null && string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
    }

    // StartupApproved holds a binary value whose first byte is even (02, 06) while the entry may run
    // and odd (03, 07) once the user disabled it; a missing value means it was never disabled.
    public static bool DisabledBySystem(byte[]? approved) => approved is { Length: > 0 } && (approved[0] & 1) == 1;

    public static StartupStatus Evaluate(string? command, byte[]? approved, string executable, Func<string, bool>? exists = null)
    {
        if (command == null) return new(StartupState.Off);
        string? target = ExecutableOf(command);
        if (!SamePath(target, executable)) return new(StartupState.OtherLocation, target ?? command.Trim(), target != null && (exists?.Invoke(target) ?? true));
        return DisabledBySystem(approved) ? new(StartupState.DisabledBySystem) : new(StartupState.On);
    }

    public static string Describe(StartupStatus status) => status.State switch
    {
        StartupState.On => "已开启：登录 Windows 后在系统托盘静默启动，本地服务按上次退出时的状态恢复。",
        StartupState.OtherLocation => $"开机启动项指向另一位置：{status.OtherExecutable}{(status.OtherExists ? "" : "（文件不存在）")}。打开开关会改为当前程序。",
        StartupState.DisabledBySystem => "启动项已在任务管理器或系统设置的“启动应用”中被禁用，登录时不会运行；打开开关会重新启用。",
        _ => "登录 Windows 后在系统托盘静默启动（--tray），本地服务按上次退出时的状态恢复；只写入当前用户的启动项，不需要管理员权限。"
    };
}
