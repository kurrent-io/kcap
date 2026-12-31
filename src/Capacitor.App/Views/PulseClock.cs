using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;

namespace Capacitor.App.Views;

/// One phase for every "checks running" marker. A style animation starts when its control
/// appears, so the sidebar, reader and rail would each fade on their own offset; these read the
/// same clock instead and stay in step wherever they are shown. With the OS set to reduce motion
/// every marker holds at full opacity and the clock does not tick.
public static class PulseClock {
    const double PeriodSeconds = 2.4;
    const double MinOpacity = 0.4;
    /// Ten frames a second is the whole cost of a pulse: each tick is one render pass of the window.
    public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);

    public static readonly AttachedProperty<bool> IsActiveProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("IsActive", typeof(PulseClock));

    // Active and attached, whether or not visible: hidden ones must be found again when they show.
    static readonly HashSet<Visual> Active = [];
    static readonly List<IReadOnlyList<Visual>> Undrawn = [];
    static readonly long Origin = TimeProvider.System.GetTimestamp();
    static DispatcherTimer? _timer;

    static PulseClock() {
        IsActiveProperty.Changed.AddClassHandler<Visual>((visual, e) => {
            if (e.NewValue is true) {
                visual.AttachedToVisualTree += OnAttached;
                visual.DetachedFromVisualTree += OnDetached;
                // A closed window is still the top level of its old content, so ask the tree.
                if (visual.IsAttachedToVisualTree()) Start(visual);
            } else {
                visual.AttachedToVisualTree -= OnAttached;
                visual.DetachedFromVisualTree -= OnDetached;
                Stop(visual);
            }
        });
        // Effective visibility is already updated when class handlers run, and it changes only
        // through IsVisible or attachment.
        Visual.IsVisibleProperty.Changed.AddClassHandler<Visual>((changed, _) => SyncUnder(changed));
        // A minimized window leaves its content effectively visible.
        Window.WindowStateProperty.Changed.AddClassHandler<Window>((window, _) => SyncUnder(window));
        ReducedMotion.Changed += Tick;
    }

    public static bool GetIsActive(Visual visual) => visual.GetValue(IsActiveProperty);
    public static void SetIsActive(Visual visual, bool value) => visual.SetValue(IsActiveProperty, value);

    internal static bool IsRunning => _timer?.IsEnabled ?? false;

    public static double Opacity {
        get {
            var phase = TimeProvider.System.GetElapsedTime(Origin).TotalSeconds % PeriodSeconds / PeriodSeconds;
            return MinOpacity + (1 - MinOpacity) * (0.5 - 0.5 * Math.Cos(2 * Math.PI * phase));
        }
    }

    static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e) => Start((Visual)sender!);
    static void OnDetached(object? sender, VisualTreeAttachmentEventArgs e) => Stop((Visual)sender!);

    static void Start(Visual visual) {
        if (Active.Add(visual)) Tick();
    }

    // A detached marker keeps no reference here.
    static void Stop(Visual visual) {
        if (!Active.Remove(visual)) return;
        visual.ClearValue(Visual.OpacityProperty);
        RepaintGlassAround([visual]);
        Tick();
    }

    static void SyncUnder(Visual changed) {
        if (Active.Count == 0) return;
        foreach (var visual in Active) {
            if (visual == changed || changed.IsVisualAncestorOf(visual)) {
                Tick();
                return;
            }
        }
    }

    // A hidden marker stays registered but is not painted, and the timer runs only while one shows,
    // so a collapsed section or a minimized window costs no render passes and no wakeups.
    internal static void Tick() {
        var still = ReducedMotion.IsOn;
        var opacity = still ? 1 : Opacity;
        var showing = false;
        List<Visual>? changed = null;
        foreach (var visual in Active) {
            if (!IsShowing(visual)) continue;
            showing = true;
            if (Math.Abs(visual.Opacity - opacity) < 0.001) continue;
            visual.Opacity = opacity;
            (changed ??= []).Add(visual);
        }
        if (changed is not null) RepaintGlassAround(changed);
        if (showing && !still) {
            _timer ??= new DispatcherTimer(TickInterval, DispatcherPriority.Render, (_, _) => Tick());
            _timer.Start();
        } else {
            _timer?.Stop();
        }
    }

    // Everything changed before a frame is drawn is one repaint, so glass lying between two markers that changed in
    // separate calls is patched too. A slow frame takes in several UI turns, so a change, and the glass repainted for
    // it, counts until its own is drawn. One skipped because the surface was not ready counts as drawn.
    static void RepaintGlassAround(IReadOnlyList<Visual> changed) {
        var glass = BackdropBlur.RepaintGlassAround(Undrawn.SelectMany(static visuals => visuals).Concat(changed).Distinct());
        if (changed.Select(ElementComposition.GetElementVisual).FirstOrDefault(visual => visual is not null) is not { } drawn) return;
        IReadOnlyList<Visual> pending = [.. changed, .. glass];
        Undrawn.Add(pending);
        _ = ForgetOnceDrawnAsync(pending, drawn.Compositor.RequestCompositionBatchCommitAsync().Rendered);
    }

    static async Task ForgetOnceDrawnAsync(IReadOnlyList<Visual> changed, Task drawn) {
        await drawn.ConfigureAwait(false);
        Dispatcher.UIThread.Post(() => Undrawn.Remove(changed));
    }

    static bool IsShowing(Visual visual) =>
        visual.IsEffectivelyVisible && TopLevel.GetTopLevel(visual) is not Window { WindowState: WindowState.Minimized };
}
