using System.Reactive;
using System.Reactive.Concurrency;
using Avalonia.Collections;
using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// The session's pending wake-ups, as the composer band lists them: folded to a header that counts down until opened,
/// folded again once none is left, and ticking only while it shows one.
public sealed class WakeUpsBannerViewModel : ReactiveObject, IDisposable {
    static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(1);

    readonly AvaloniaList<WakeUpRow> _rows = new();
    readonly TimeProvider _time;
    readonly ITimer _timer;
    SessionWakeUps? _wakeUps;
    bool _ticking;
    bool _disposed;

    public WakeUpsBannerViewModel(TimeProvider time) {
        _time = time;
        ToggleCommand = ReactiveCommand.Create(() => { IsExpanded = !IsExpanded; });
        _timer = time.CreateTimer(_ => RxSchedulers.MainThreadScheduler.Schedule(Tick), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public IAvaloniaReadOnlyList<WakeUpRow> Rows => _rows;
    public int Count => _rows.Count;
    public bool HasRows => _rows.Count > 0;
    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }
    public string HeaderText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    /// Names the time rather than the countdown, so a screen reader is not handed a new name every second.
    public string AccessibleName => _wakeUps is { } wakeUps
        ? $"Wake-ups, {wakeUps.Items.Count} pending, next at {WakeUpText.TimeOf(wakeUps.Next, _time)}, {(IsExpanded ? "expanded" : "collapsed")}"
        : "Wake-ups, none pending";

    public bool IsExpanded {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(AccessibleName));
        }
    }

    /// Raised after every tick re-reads the clock, for a surface that words the same wake-ups.
    public event Action? Ticked;

    internal bool IsTickingForTesting => _ticking;

    internal void Show(SessionWakeUps? wakeUps) {
        if (_disposed) return;
        _wakeUps = wakeUps;
        var wanted = wakeUps?.Items.Select(item => _rows.FirstOrDefault(row => row.WakeUpId == item.WakeUpId) ?? new WakeUpRow(item.WakeUpId)).ToList() ?? [];
        StableRows.Sync(_rows, wanted);
        if (!HasRows) IsExpanded = false;
        Present();
        SetTicking(HasRows);
        this.RaisePropertyChanged(nameof(Count));
        this.RaisePropertyChanged(nameof(HasRows));
        this.RaisePropertyChanged(nameof(AccessibleName));
    }

    internal void Tick() {
        if (_disposed) return;
        Present();
        Ticked?.Invoke();
    }

    void Present() {
        if (_wakeUps is not { } wakeUps) {
            HeaderText = "";
            return;
        }
        HeaderText = WakeUpText.Header(wakeUps, _time);
        for (var i = 0; i < wakeUps.Items.Count; i++) _rows[i].Present(wakeUps, wakeUps.Items[i], _time);
    }

    void SetTicking(bool on) {
        if (_ticking == on) return;
        _ticking = on;
        var period = on ? TickEvery : Timeout.InfiniteTimeSpan;
        _timer.Change(period, period);
    }

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        ToggleCommand.Dispose();
    }
}
