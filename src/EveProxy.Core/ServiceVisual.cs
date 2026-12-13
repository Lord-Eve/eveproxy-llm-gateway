namespace EveProxy.Core;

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

    // Resource prefix of the status pill (and status bar): green only while running with every account healthy,
    // amber while running with account trouble or between states, rose after a failed start (§4.3).
    public static string Tone(ServiceVisual visual, bool accountsHealthy) => visual switch
    {
        ServiceVisual.Running => accountsHealthy ? "EpOk" : "EpBusy",
        ServiceVisual.Starting or ServiceVisual.Stopping => "EpBusy",
        ServiceVisual.Error => "EpErr",
        _ => "EpIdle"
    };
}

// How the core card shows a service state (§5.2): layer opacities over the lit orb, the dashed ring, the label and
// the hint, and which loops run. Brush names are theme resource keys.
public sealed record CoreLook(
    double Off, double Fault, double Dim, double Halo, double HaloFault, double Ring, string RingBrush,
    string Label, string LabelBrush, string Hint, string OrbName,
    bool Breathe, bool BreatheFast, bool Spin, bool SpinFast, bool Shake)
{
    public static CoreLook Of(ServiceVisual visual) => visual switch
    {
        ServiceVisual.Starting => new(0, 0, 0.08, 0.5, 0, 0.8, "EpRing", "CORE · BOOTING", "EpBusyText", "正在拉起网关…", "核心光球：正在启动服务",
            Breathe: false, BreatheFast: true, Spin: false, SpinFast: true, Shake: false),
        ServiceVisual.Running => new(0, 0, 0, 1, 0, 1, "EpRing", "CORE · ONLINE", "EpAccentText", "长按光球 0.6 秒停止服务", "核心光球：长按 0.6 秒停止服务",
            Breathe: true, BreatheFast: false, Spin: true, SpinFast: false, Shake: false),
        ServiceVisual.Stopping => new(1, 0, 0, 0, 0, 0.4, "EpRing", "CORE · SHUTDOWN", "EpBusyText", "正在停止…", "核心光球：正在停止服务",
            Breathe: false, BreatheFast: false, Spin: false, SpinFast: false, Shake: false),
        ServiceVisual.Error => new(0, 1, 0, 0, 0.7, 0.7, "EpErrDot", "CORE · FAULT", "EpErrText", "启动未成功，单击光球重试", "核心光球：单击重新启动服务",
            Breathe: false, BreatheFast: false, Spin: false, SpinFast: false, Shake: true),
        _ => new(1, 0, 0, 0, 0, 0.4, "EpRing", "CORE · OFFLINE", "EpTertiary", "单击光球或「启动服务」开始", "核心光球：单击启动服务",
            Breathe: false, BreatheFast: false, Spin: false, SpinFast: false, Shake: false)
    };
}

// The armillary decoration round the orb (v3 §6): tick opacity and brushes, and the opacity the start sweep rests at
// once it has lit the bezel (0: the sweep is not shown; it plays once when a start begins); the outer and inner orbits'
// opacity and whether they turn (the middle one is the core ring, which CoreLook drives); the satellites' opacity and
// whether the active channel's satellite wears its halo. Fault draws the orbits and that halo in rose.
public sealed record ArmillaryLook(double Ticks, string TickBrush, string MajorBrush, double Sweep, double Orbits, bool Turn, double Satellites, bool Halo, bool Fault)
{
    public static ArmillaryLook Of(ServiceVisual visual) => visual switch
    {
        ServiceVisual.Starting => new(0.35, "EpTick", "EpTickMajor", 0.5, Orbits: 1, Turn: true, Satellites: 1, Halo: true, Fault: false),
        ServiceVisual.Running => new(0.6, "EpTick", "EpTickMajor", 0.5, Orbits: 1, Turn: true, Satellites: 1, Halo: true, Fault: false),
        ServiceVisual.Error => new(0.5, "EpErrDot", "EpErrDot", 0, Orbits: 0.5, Turn: false, Satellites: 1, Halo: true, Fault: true),
        _ => new(0.35, "EpTick", "EpTickMajor", 0, Orbits: 0.35, Turn: false, Satellites: 0.45, Halo: false, Fault: false)
    };
}

// Request, success and failure bars under the counters: the request bar is full once anything was requested,
// the others show their share of all requests and never less than 2% (§5.2).
public static class CountBars
{
    public static (double Total, double Success, double Failed) Of(long total, long success, long failed)
    {
        if (total <= 0) return (0, 0, 0);
        double Share(long part) => Math.Max(0.02, Math.Min(1, (double)Math.Max(0, part) / total));
        return (1, Share(success), Share(failed));
    }
}

// The engine only reports running totals every poll; this turns them into "requests since the last poll".
public sealed class RequestPulseTracker
{
    private long total, failed;

    public void Reset() => total = failed = 0;

    // A total that went backwards means the counters restarted, so it becomes the new baseline without a pulse.
    // The gateways count a request when it arrives and its failure when it ends, so a failure can land a poll after
    // its request: it still gets a pulse of its own, so Requests is never below Failures.
    public (int Requests, int Failures) Observe(long totalNow, long failedNow)
    {
        if (totalNow < total || failedNow < failed)
        {
            total = totalNow; failed = failedNow;
            return (0, 0);
        }
        long requests = totalNow - total, failures = failedNow - failed;
        total = totalNow; failed = failedNow;
        return ((int)Math.Min(Math.Max(requests, failures), int.MaxValue), (int)Math.Min(failures, int.MaxValue));
    }
}
