namespace DeepSeekDesktop.Core;

// What the window shows about the service: the core card, status pill, channel list and status bar switch together.
public enum ServiceVisual { Stopped, Starting, Running, Stopping, Error }

public static class ServiceVisuals
{
    // Same precedence as MainWindow.UpdateState: a stop in progress wins over a start, and an engine that listens
    // but has not finished starting still counts as starting. A failed start shows until the next start or stop.
    public static ServiceVisual Of(bool stopping, bool starting, bool running, bool ready, bool failed) =>
        stopping ? ServiceVisual.Stopping
        : starting ? ServiceVisual.Starting
        : running ? (ready ? ServiceVisual.Running : ServiceVisual.Starting)
        : failed ? ServiceVisual.Error
        : ServiceVisual.Stopped;
}

// The engine only reports running totals every poll; this turns them into "requests since the last poll".
public sealed class RequestPulseTracker
{
    private long total, failed;

    public void Reset() => total = failed = 0;

    // A total that went backwards means the counters restarted, so it becomes the new baseline without a pulse.
    public (int Requests, int Failures) Observe(long totalNow, long failedNow)
    {
        if (totalNow < total || failedNow < failed)
        {
            total = totalNow; failed = failedNow;
            return (0, 0);
        }
        long requests = totalNow - total, failures = failedNow - failed;
        total = totalNow; failed = failedNow;
        return ((int)Math.Min(requests, int.MaxValue), (int)Math.Min(failures, int.MaxValue));
    }
}
