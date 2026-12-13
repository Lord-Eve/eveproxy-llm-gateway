using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using EveProxy.Core;

namespace EveProxy;

// The channel list (§5.3), its drag-to-reorder with Alt+↑/↓ (§7), and the line from the active row to the orb with
// the request dots that climb it (§5.4).
public partial class MainWindow
{
    // Stage coordinates (380 × 592 design space) of the line: it leaves the row at x 14, climbs to y 178, turns
    // right at y 164 and meets the orb's lower-left edge at (69, 146).
    private const double LineX = 14, LineTop = 178, RowLeft = 28;
    // A poll sends at most six dots, the last of which lands about 2.5 s later, after the next poll: the pool holds two
    // batches and hands its dots out in turn, so a new batch never takes a dot that is still climbing.
    private const int PulseBatch = 6, PulsePool = 2 * PulseBatch;

    private MotionLoop? scopeLoop, liveDotLoop;
    private bool liveLoopsPending;
    private double lineRowY = double.NaN;
    private bool lineDashed;
    private readonly List<(Grid Dot, TranslateTransform Lift)> pulseDots = new();
    private int nextPulse;

    private ProviderChannelItem? dragItem;
    private Point dragStart;
    private bool dragging;
    private int dragFrom, dragTo;
    private readonly List<FrameworkElement> dragRows = new();

    private void InitializeChannels()
    {
        RequestPulsed += LaunchPulses;
        ProviderBox.LayoutUpdated += (_, _) => UpdateChannelLine();
        // ListBox selections bubble up through the pages too; only the page's own change matters here.
        Pages.SelectionChanged += (_, e) => { if (e.OriginalSource == Pages) HoldStageLoops(); };
        // Esc cancels a drag wherever the keyboard focus is (dragging by the handle does not move it).
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || dragItem == null) return;
            e.Handled = true;
            EndChannelDrag(commit: false);
        };
        for (int i = 0; i < PulsePool; i++)
        {
            var lift = new TranslateTransform();
            var dot = new Grid { Width = 14, Height = 14, Opacity = 0, RenderTransform = lift };
            dot.Children.Add(new Ellipse { Opacity = 0.28 });
            dot.Children.Add(new Ellipse { Width = 6, Height = 6 });
            // Comet tail (v3 §5.6): 14 long and 2 wide, from just inside the dot down past the grid, which does not clip.
            dot.Children.Add(new Rectangle
            {
                Width = 2, Height = 14, RadiusX = 1, RadiusY = 1, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = new TranslateTransform(0, 9)
            });
            Canvas.SetLeft(dot, LineX - 7);
            PulseLayer.Children.Add(dot);
            pulseDots.Add((dot, lift));
        }
    }

    private ProviderChannelItem[] BuildChannelItems()
    {
        var visual = ServiceState;
        return settings.ProviderOrder.Select((provider, index) =>
        {
            bool active = provider == settings.Provider;
            bool hasAccounts = settings.Accounts.Any(a => a.Provider == provider);
            return new ProviderChannelItem(provider, Providers.DisplayName(provider), settings.Accounts.Count(a => a.Provider == provider && a.Enabled), active)
            {
                Position = index + 1,
                HasAccounts = hasAccounts,
                Subtitle = ProviderTexts.ChannelSubtitle(provider, hasAccounts, active, visual),
                IsFault = active && visual == ServiceVisual.Error,
                IsLive = active && visual == ServiceVisual.Running
            };
        }).ToArray();
    }

    // The badge, list hint and lock follow the state on every update; they are cheap.
    private void ApplyChannelVisual()
    {
        var visual = ServiceState;
        bool live = visual == ServiceVisual.Running;
        ChannelBadgeText.Text = live ? "● 当前服务通道 · 运行中" : "当前服务通道";
        ChannelBadge.SetResourceReference(Border.BackgroundProperty, live ? "EpOkBg" : "EpAccentSoft");
        ChannelBadge.SetResourceReference(Border.BorderBrushProperty, live ? "EpOkBorder" : "EpSecondaryBtnBorder");
        ChannelBadgeText.SetResourceReference(TextBlock.ForegroundProperty, live ? "EpOkText" : "EpAccentText");
        bool locked = !ProviderBox.IsEnabled;
        ChannelListLock.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
        ChannelListHint.Text = !locked ? "单击选择 · 拖动排序"
            : visual is ServiceVisual.Starting or ServiceVisual.Running or ServiceVisual.Stopping ? "停止服务后可切换"
            : "完成当前操作后可切换";
    }

    // The scope and status light belong to the live row, whose elements change whenever the list is rebuilt; their
    // loops follow it, and like every loop they stop in the tray, when minimized or with animations off.
    private void AttachLiveRowLoops()
    {
        if (scopeLoop != null) { Motion.Unregister(scopeLoop); scopeLoop = null; }
        if (liveDotLoop != null) { Motion.Unregister(liveDotLoop); liveDotLoop = null; }
        var live = ProviderBox.Items.OfType<ProviderChannelItem>().FirstOrDefault(i => i.IsLive);
        if (live == null) { liveLoopsPending = false; return; }
        if (ProviderBox.ItemContainerGenerator.ContainerFromItem(live) is not ListBoxItem row || Descendant<ContentPresenter>(row) is not { } presenter
            || ProviderBox.ItemTemplate.FindName("ScopeLine", presenter) is not Polyline line || ProviderBox.ItemTemplate.FindName("LiveDot", presenter) is not Ellipse dot)
            return;
        liveLoopsPending = false;

        var scroll = new DoubleAnimation(0, -56, Token<Duration>("Dur.Scope")) { RepeatBehavior = RepeatBehavior.Forever };
        Storyboard.SetTarget(scroll, line);
        Storyboard.SetTargetProperty(scroll, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.X)"));
        scopeLoop = Motion.Register(new Storyboard { Children = { scroll } }, line);
        scopeLoop.Hold(!StageShown);
        scopeLoop.Play();

        var blink = new DoubleAnimation(1, 0.35, TimeSpan.FromTicks(Token<Duration>("Dur.Blink").TimeSpan.Ticks / 2))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = Token<IEasingFunction>("Ease.Float")
        };
        Storyboard.SetTarget(blink, dot);
        Storyboard.SetTargetProperty(blink, new PropertyPath(OpacityProperty));
        liveDotLoop = Motion.Register(new Storyboard { Children = { blink } }, dot, frameRate: 15);
        liveDotLoop.Hold(!StageShown);
        liveDotLoop.Play();
    }

    // The core card and the channel list sit on the first page; while another page is shown their loops rest, as they
    // do in the tray.
    private bool StageShown => Pages.SelectedIndex == 0;

    private void HoldStageLoops()
    {
        foreach (var loop in new[] { breatheLoop, breatheFastLoop, spinLoop, spinFastLoop, orbitOuterLoop, orbitInnerLoop, scopeLoop, liveDotLoop })
            loop?.Hold(!StageShown);
    }

    private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (Descendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    // Shown while starting (dashed, faint) and running (solid); redrawn when the active row moves.
    private void UpdateChannelLine()
    {
        if (liveLoopsPending) AttachLiveRowLoops();
        var visual = ServiceState;
        if (visual is not (ServiceVisual.Starting or ServiceVisual.Running))
        {
            if (ChannelLine.Visibility != Visibility.Collapsed) { ChannelLine.Visibility = Visibility.Collapsed; lineRowY = double.NaN; }
            return;
        }
        if (ProviderBox.SelectedItem == null || ProviderBox.ItemContainerGenerator.ContainerFromItem(ProviderBox.SelectedItem) is not FrameworkElement row
            || row.ActualHeight <= 0 || Stage.Child is not UIElement stage || !row.IsDescendantOf(stage))
            return;
        double y = Math.Round(row.TranslatePoint(new Point(0, row.ActualHeight / 2), stage).Y, 1);
        bool dashed = visual == ServiceVisual.Starting;
        if (y == lineRowY && dashed == lineDashed && ChannelLine.Visibility == Visibility.Visible) return;
        lineRowY = y;
        lineDashed = dashed;
        var path = Geometry.Parse(string.Create(CultureInfo.InvariantCulture, $"M{LineX},{y} L{LineX},{LineTop} Q14,164 28,164 L48,164 Q62,164 69,146"));
        LineGlow.Data = path;
        LineCore.Data = path;
        LineStub.Data = Geometry.Parse(string.Create(CultureInfo.InvariantCulture, $"M{LineX},{y} L{RowLeft},{y}"));
        Canvas.SetLeft(LineNode, LineX - LineNode.Width / 2);
        Canvas.SetTop(LineNode, y - LineNode.Height / 2);
        // Dash lengths are in stroke widths: 4 px on, 6 px off at 1.6 px.
        LineCore.StrokeDashArray = dashed ? new DoubleCollection { 2.5, 3.75 } : null;
        ChannelLine.Opacity = dashed ? 0.45 : 1;
        ChannelLine.Visibility = Visibility.Visible;
    }

    // Each poll with new requests sends up to six dots up the line, spread over 1.7 s; failures go last, in rose.
    // A failure that ended a poll after its request arrives with Requests == Failures (RequestPulseTracker).
    private void LaunchPulses(int requests, int failures)
    {
        if (ServiceState != ServiceVisual.Running || ChannelLine.Visibility != Visibility.Visible || double.IsNaN(lineRowY) || !Motion.IsActive || !StageShown) return;
        int count = Math.Min(Math.Max(requests, failures), PulseBatch), failed = Math.Min(failures, count);
        var rise = Token<Duration>("Dur.Pulse.Rise");
        double batch = Token<Duration>("Dur.Pulse.Batch").TimeSpan.TotalSeconds;
        for (int k = 0; k < count; k++)
        {
            var (dot, lift) = pulseDots[nextPulse];
            nextPulse = (nextPulse + 1) % pulseDots.Count;
            PaintPulse(dot, failed: k >= count - failed);
            var begin = TimeSpan.FromSeconds(k * batch / count);
            var climb = new DoubleAnimation(lineRowY - 7, LineTop - 7, rise) { BeginTime = begin, FillBehavior = FillBehavior.Stop };
            var fade = new DoubleAnimationUsingKeyFrames { BeginTime = begin, Duration = rise, FillBehavior = FillBehavior.Stop };
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.15)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromPercent(0.85)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
            // Like the loops, the dots run at the motion frame rate rather than the display's.
            Timeline.SetDesiredFrameRate(climb, MotionHost.FrameRate);
            Timeline.SetDesiredFrameRate(fade, MotionHost.FrameRate);
            lift.BeginAnimation(TranslateTransform.YProperty, climb);
            dot.BeginAnimation(OpacityProperty, fade);
        }
    }

    // A request dot and its glow take the pulse colour (rose for a failure); the tail fades from that colour at 60% to
    // nothing. Tail brushes are made once per colour and frozen.
    private void PaintPulse(Grid dot, bool failed)
    {
        string key = failed ? "EpPulseFail" : "EpPulse";
        ((Shape)dot.Children[0]).SetResourceReference(Shape.FillProperty, key);
        ((Shape)dot.Children[1]).SetResourceReference(Shape.FillProperty, key);
        var color = ((SolidColorBrush)FindResource(key)).Color;
        if (!cometTails.TryGetValue(color, out var tail))
        {
            var head = Color.FromArgb((byte)Math.Round(color.A * 0.6), color.R, color.G, color.B);
            tail = new LinearGradientBrush(head, Color.FromArgb(0, color.R, color.G, color.B), 90);
            tail.Freeze();
            cometTails[color] = tail;
        }
        ((Shape)dot.Children[2]).Fill = tail;
    }

    private readonly Dictionary<Color, LinearGradientBrush> cometTails = new();

    // --- Reordering -------------------------------------------------------------------------------------------

    // Saves the channel at its new place; the list, numbers and detail tag are rebuilt from the saved order.
    private bool ReorderChannel(string provider, int toIndex)
    {
        if (!initialized) return false;
        var order = Providers.Move(settings.ProviderOrder, provider, toIndex);
        if (order.SequenceEqual(settings.ProviderOrder)) return false;
        try
        {
            var candidate = Clone();
            candidate.ProviderOrder = order;
            Save(candidate);
            return true;
        }
        catch (Exception ex) { LoadSettings(); Error(ex); return false; }
    }

    // Only the handle starts a drag, so pressing it never switches the channel.
    private void ProviderBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!ProviderBox.IsEnabled || e.OriginalSource is not DependencyObject source) return;
        DependencyObject? node = source;
        while (node != null && node != ProviderBox && node is not FrameworkElement { Tag: "DragHandle" })
            node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        if (node is not FrameworkElement handle || ItemsControl.ContainerFromElement(ProviderBox, handle) is not ListBoxItem { DataContext: ProviderChannelItem item })
            return;
        e.Handled = true;
        dragItem = item;
        dragging = false;
        dragStart = e.GetPosition(ProviderBox);
        ProviderBox.CaptureMouse();
    }

    private void ProviderBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (dragItem == null || e.LeftButton != MouseButtonState.Pressed) return;
        double dy = e.GetPosition(ProviderBox).Y - dragStart.Y;
        if (!dragging)
        {
            if (Math.Abs(dy) < SystemParameters.MinimumVerticalDragDistance) return;
            StartChannelDrag(dragItem);
        }
        DragChannelBy(dy);
    }

    private void ProviderBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (dragItem == null) return;
        e.Handled = true;
        EndChannelDrag(commit: dragging);
    }

    private void ProviderBox_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (dragItem != null) EndChannelDrag(commit: false);
    }

    private void StartChannelDrag(ProviderChannelItem item)
    {
        dragItem = item;
        dragging = true;
        dragRows.Clear();
        foreach (var each in ProviderBox.Items)
            if (ProviderBox.ItemContainerGenerator.ContainerFromItem(each) is FrameworkElement row) dragRows.Add(row);
        dragFrom = dragTo = ProviderBox.Items.IndexOf(item);
        foreach (var row in dragRows) row.RenderTransform = new TranslateTransform();
        dragRows[dragFrom].Opacity = 0.45;
        Panel.SetZIndex(dragRows[dragFrom], 1);
    }

    // The dragged row follows the pointer; the rows it passes make room in 160 ms (§7, §8).
    private void DragChannelBy(double dy)
    {
        var dragged = dragRows[dragFrom];
        double pitch = dragged.ActualHeight + dragged.Margin.Bottom;
        int last = dragRows.Count - 1;
        double offset = Math.Clamp(dy, -dragFrom * pitch, (last - dragFrom) * pitch);
        ((TranslateTransform)dragged.RenderTransform).Y = offset;
        int target = Math.Clamp((int)Math.Round(dragFrom + offset / pitch), 0, last);
        if (target == dragTo) return;
        dragTo = target;
        for (int i = 0; i <= last; i++)
        {
            if (i == dragFrom) continue;
            double shift = dragFrom < target && i > dragFrom && i <= target ? -pitch
                : target < dragFrom && i >= target && i < dragFrom ? pitch
                : 0;
            var move = (TranslateTransform)dragRows[i].RenderTransform;
            if (!Motion.IsActive) { move.BeginAnimation(TranslateTransform.YProperty, null); move.Y = shift; continue; }
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(shift, Token<Duration>("Dur.Button")) { EasingFunction = Token<IEasingFunction>("EaseFn.Standard") },
                HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void EndChannelDrag(bool commit)
    {
        var item = dragItem;
        bool moved = dragging && commit && dragTo != dragFrom;
        int to = dragTo;
        foreach (var row in dragRows)
        {
            row.RenderTransform = Transform.Identity;
            row.ClearValue(OpacityProperty);
            Panel.SetZIndex(row, 0);
        }
        dragRows.Clear();
        dragItem = null;
        dragging = false;
        // Every end (drop, Esc, a state change, a press that never moved) gives the pointer back; LostMouseCapture then
        // finds no drag.
        if (ProviderBox.IsMouseCaptured) ProviderBox.ReleaseMouseCapture();
        if (moved && item != null) ReorderChannel(item.Provider, to);
    }

    // Alt+↑ / Alt+↓ on a focused row moves it one place; focus stays on the moved row. Not during a mouse drag: saving
    // would rebuild the rows the drag is moving.
    private void ProviderBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!ProviderBox.IsEnabled || (Keyboard.Modifiers & ModifierKeys.Alt) == 0 || key is not (Key.Up or Key.Down)) return;
        if (dragItem != null) { e.Handled = true; return; }
        if (Keyboard.FocusedElement is not DependencyObject focused || ItemsControl.ContainerFromElement(ProviderBox, focused) is not ListBoxItem { DataContext: ProviderChannelItem item })
            return;
        e.Handled = true;
        MoveChannelBy(item, key == Key.Up ? -1 : 1);
    }

    private void MoveChannelBy(ProviderChannelItem item, int delta)
    {
        int to = item.Position - 1 + delta;
        if (to < 0 || to >= settings.ProviderOrder.Count || !ReorderChannel(item.Provider, to)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => (ProviderBox.ItemContainerGenerator.ContainerFromIndex(to) as ListBoxItem)?.Focus());
    }
}
