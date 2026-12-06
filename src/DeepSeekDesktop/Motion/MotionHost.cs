using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;

namespace DeepSeekDesktop;

// Owns every continuous animation in a window (§5.1). Loops run only while the window is visible and not minimized;
// hiding to the tray or minimizing pauses them, restoring resumes them, and with client-area animation turned off in
// Windows they stay on their still frame.
public sealed class MotionHost
{
    public const int FrameRate = 30;

    private readonly List<MotionLoop> loops = new();
    private bool visible, minimized;

    public MotionHost(Window window)
    {
        visible = window.IsVisible;
        minimized = window.WindowState == WindowState.Minimized;
        AnimationsEnabled = SystemParameters.ClientAreaAnimation;
        window.IsVisibleChanged += (_, e) => { visible = (bool)e.NewValue; Refresh(); };
        window.StateChanged += (_, _) => { minimized = window.WindowState == WindowState.Minimized; Refresh(); };
        // The process-wide event holds only a small relay with a weak reference, so a window that is never shown (and
        // so never closes) does not keep the host, its loops and their elements alive.
        var listener = new SystemSettingListener(this);
        window.Closed += (_, _) => listener.Detach();
    }

    // Visible, not minimized and allowed to animate.
    public bool IsActive => visible && !minimized && AnimationsEnabled;
    public bool AnimationsEnabled { get; private set; }
    public IReadOnlyList<MotionLoop> Loops => loops;

    // The storyboard's animations must name their targets (Storyboard.Target or TargetName inside `scope`).
    public MotionLoop Register(Storyboard storyboard, FrameworkElement scope)
    {
        if (storyboard.IsFrozen) storyboard = storyboard.Clone();
        Timeline.SetDesiredFrameRate(storyboard, FrameRate);
        var loop = new MotionLoop(this, storyboard, scope);
        loops.Add(loop);
        return loop;
    }

    // For loops on elements that come and go, such as the live row of a list: stops the loop and forgets it.
    public void Unregister(MotionLoop loop)
    {
        loop.Stop();
        loops.Remove(loop);
    }
    // For checks without a shown window: applies the same rules as the window events.
    internal void Simulate(bool isVisible, bool isMinimized, bool animationsEnabled)
    {
        visible = isVisible; minimized = isMinimized; AnimationsEnabled = animationsEnabled;
        Refresh();
    }

    private void SystemParameterChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or nameof(SystemParameters.ClientAreaAnimation))) return;
        AnimationsEnabled = SystemParameters.ClientAreaAnimation;
        Refresh();
    }

    // SystemParameters is a static class, so WeakEventManager<,> cannot name it; this relay does the same job and
    // unsubscribes itself once its host is gone.
    private sealed class SystemSettingListener
    {
        private readonly WeakReference<MotionHost> host;

        public SystemSettingListener(MotionHost host)
        {
            this.host = new WeakReference<MotionHost>(host);
            SystemParameters.StaticPropertyChanged += Changed;
        }

        public void Detach() => SystemParameters.StaticPropertyChanged -= Changed;

        private void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (host.TryGetTarget(out var target)) target.SystemParameterChanged(e);
            else Detach();
        }
    }

    private void Refresh()
    {
        foreach (var loop in loops) loop.Sync();
    }
}

// One registered loop. Play and Stop say whether the loop is wanted (for example: the orb breathes while running);
// the host decides whether a wanted loop actually runs.
public sealed class MotionLoop
{
    private readonly MotionHost host;
    private readonly Storyboard storyboard;
    private readonly FrameworkElement scope;
    private bool wanted, held, begun, paused;

    internal MotionLoop(MotionHost host, Storyboard storyboard, FrameworkElement scope)
    {
        this.host = host;
        this.storyboard = storyboard;
        this.scope = scope;
    }

    public bool IsWanted => wanted;
    public bool IsHeld => held;
    public bool IsRunning => begun && !paused;
    public bool IsPaused => begun && paused;

    public void Play() { wanted = true; Sync(); }

    public void Stop() { wanted = false; Sync(); }

    // Held while its elements sit on a page that is not shown: a wanted loop then rests as if the window were hidden.
    public void Hold(bool value)
    {
        if (held == value) return;
        held = value;
        Sync();
    }

    internal void Sync()
    {
        if (!wanted || !host.AnimationsEnabled)
        {
            // Stopping hands the properties back to their base values: the still frame.
            if (begun) storyboard.Stop(scope);
            begun = paused = false;
            return;
        }
        if (!host.IsActive || held)
        {
            if (begun && !paused) { storyboard.Pause(scope); paused = true; }
            return;
        }
        if (!begun) { storyboard.Begin(scope, true); begun = true; paused = false; }
        else if (paused) { storyboard.Resume(scope); paused = false; }
    }
}
