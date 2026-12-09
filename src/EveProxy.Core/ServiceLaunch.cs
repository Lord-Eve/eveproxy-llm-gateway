namespace EveProxy.Core;

public static class ServiceLaunch
{
    public const string StartServiceArgument = "--start-service", TrayArgument = "--tray";
    public static bool Has(IEnumerable<string> args, string argument) => args.Contains(argument, StringComparer.OrdinalIgnoreCase);
    public static bool ShouldStart(bool? desired, bool startArgument, bool updateResume) => startArgument || updateResume || desired == true;
    // Settings saved before this field existed have no record, but a service resumed by an update had been started by the user.
    public static bool? AfterUpdateResume(bool? desired, bool updateResume) => desired ?? (updateResume ? true : null);
    // Waits before each retry of an automatic start that failed for a network reason: about three minutes
    // in all, enough for Wi-Fi or a local proxy started from the same Run key to come up.
    public static IReadOnlyList<TimeSpan> RetryDelays { get; } = Array.AsReadOnly(new[] { 10, 20, 30, 60, 60 }.Select(s => TimeSpan.FromSeconds(s)).ToArray());
    public static TimeSpan? RetryDelay(int failedAttempts) => failedAttempts >= 0 && failedAttempts < RetryDelays.Count ? RetryDelays[failedAttempts] : null;
}
