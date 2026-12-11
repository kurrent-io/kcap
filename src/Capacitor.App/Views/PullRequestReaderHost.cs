using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Views;

/// Holds the workspace's pull request reader and swaps the unified page for the tabbed reader when
/// the switch is turned off. In Modern glass the unified page scrolls beneath the session header;
/// the tabbed reader keeps starting below it.
public sealed class PullRequestReaderHost : ContentControl, IHeaderOverlapHost {
    internal const string UnifiedReaderResource = "KcapUnifiedPullRequestReader";
    static readonly StyledProperty<bool> UnifiedProperty =
        AvaloniaProperty.Register<PullRequestReaderHost, bool>("Unified", ExperimentalFeatures.UnifiedPullRequestReader.OnByDefault);

    protected override Type StyleKeyOverride => typeof(ContentControl);

    double _headerOverlap;
    IDisposable? _gate;
    PullRequestContextViewModel? _model;
    bool _active;

    public double HeaderOverlap {
        get => _headerOverlap;
        set {
            if (_headerOverlap.Equals(value)) return;
            _headerOverlap = value;
            ApplyHeaderOverlap();
        }
    }

    void ApplyHeaderOverlap() {
        if (Content is UnifiedPullRequestReader unified) {
            Padding = default;
            unified.HeaderOverlap = _headerOverlap;
        } else Padding = _headerOverlap > 0 ? new Thickness(0, _headerOverlap, 0, 0) : default;
    }

    internal void Show(PullRequestContextViewModel? model, bool active) {
        if (model is not null && _model is not null && !ReferenceEquals(_model, model)) Reset();
        _active = active;
        if (active && model is not null && _model is null) {
            _model = model;
            _gate = Bind(UnifiedProperty, this.GetResourceObservable(UnifiedReaderResource));
            UpdateReader();
        }
        if (Content is Control reader) reader.IsVisible = active;
    }

    internal void Reset() {
        _active = false;
        var model = _model;
        _model = null;
        _gate?.Dispose();
        _gate = null;
        model?.SetUnifiedReader(false);
        if (Content is Control reader) reader.DataContext = null;
        Content = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == UnifiedProperty) UpdateReader();
    }

    void UpdateReader() {
        if (_model is not { } model) return;
        var unified = GetValue(UnifiedProperty);
        if (unified ? Content is UnifiedPullRequestReader : Content is PullRequestReader) return;
        var old = Content as Control;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() as Visual;
        var restoreFocus = _active && old is not null && focused is not null
            && (ReferenceEquals(focused, old) || old.IsVisualAncestorOf(focused));
        old?.DataContext = null;
        var page = model.SetUnifiedReader(unified);
        Control next = page is not null
            ? new UnifiedPullRequestReader { DataContext = page }
            : new PullRequestReader { DataContext = model };
        next.IsVisible = _active;
        Content = next;
        ApplyHeaderOverlap();
        if (!restoreFocus) return;
        Dispatcher.UIThread.Post(() => {
            if (!_active || !ReferenceEquals(Content, next) || TopLevel.GetTopLevel(this) is not { } top) return;
            if (top.FocusManager.GetFocusedElement() is Visual current && current.IsAttachedToVisualTree() && current.IsEffectivelyVisible
                && !this.IsVisualAncestorOf(current)) return;
            if (next is UnifiedPullRequestReader reader) reader.FocusReader();
            else ((PullRequestReader)next).FocusReader();
        }, DispatcherPriority.Loaded);
    }
}
