using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// Look and feel, density, reading font, contrast and motion, saved for this computer across profiles
/// and applied as soon as this is built.
public sealed class DesktopAppearanceSettings : ReactiveObject, IDisposable {
    readonly IAppStateStore _store;
    readonly Action<DesktopAppearancePreferences> _apply;
    DesktopAppearancePreferences _selected;
    DesktopAppearancePreferences _saved;
    bool _disposed;

    internal DesktopAppearanceSettings(IAppStateStore store, IReadOnlyDictionary<string, string>? preferences,
            Action<DesktopAppearancePreferences> apply) {
        _store = store;
        _apply = apply;
        _saved = _selected = DesktopAppearancePreferences.Read(preferences);
        _apply(_selected);
    }

    public static IReadOnlyList<DesktopLookAndFeel> LookAndFeels { get; } = [DesktopLookAndFeel.Classic, DesktopLookAndFeel.Modern];
    public static IReadOnlyList<DesktopDensity> Densities { get; } = [DesktopDensity.Comfortable, DesktopDensity.Compact];
    public static IReadOnlyList<DesktopReadingFont> ReadingFonts { get; } = [DesktopReadingFont.Inter, DesktopReadingFont.Monospace];

    public DesktopLookAndFeel LookAndFeel {
        get => _selected.LookAndFeel;
        set => Select(_selected with { LookAndFeel = value });
    }
    public DesktopDensity Density {
        get => _selected.Density;
        set => Select(_selected with { Density = value });
    }
    public DesktopReadingFont ReadingFont {
        get => _selected.ReadingFont;
        set => Select(_selected with { ReadingFont = value });
    }
    public bool HighContrast {
        get => _selected.HighContrast;
        set => Select(_selected with { HighContrast = value });
    }
    public bool ReduceMotion {
        get => _selected.ReduceMotion;
        set => Select(_selected with { ReduceMotion = value });
    }
    public string? Problem { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    void Select(DesktopAppearancePreferences choice) {
        if (_disposed || _selected == choice) return;
        Show(choice);
        Problem = null;
        if (PendingSave.IsCompleted) PendingSave = SaveAsync();
    }

    void Show(DesktopAppearancePreferences choice) {
        var previous = _selected;
        _selected = choice;
        _apply(choice);
        if (previous.LookAndFeel != choice.LookAndFeel) this.RaisePropertyChanged(nameof(LookAndFeel));
        if (previous.Density != choice.Density) this.RaisePropertyChanged(nameof(Density));
        if (previous.ReadingFont != choice.ReadingFont) this.RaisePropertyChanged(nameof(ReadingFont));
        if (previous.HighContrast != choice.HighContrast) this.RaisePropertyChanged(nameof(HighContrast));
        if (previous.ReduceMotion != choice.ReduceMotion) this.RaisePropertyChanged(nameof(ReduceMotion));
    }

    async Task SaveAsync() {
        while (true) {
            var choice = _selected;
            var previous = _saved;
            if (await _store.UpdateAsync(state => Save(state, previous, choice))) _saved = choice;
            if (_selected != choice) continue;
            if (_saved != choice && !_disposed) {
                Show(_saved);
                Problem = "Could not save your reading and accessibility settings. Try again.";
            }
            return;
        }
    }

    static AppState Save(AppState state, DesktopAppearancePreferences previous, DesktopAppearancePreferences choice) {
        var values = state.DesktopAppearance is { } current
            ? new Dictionary<string, string>(current, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (choice.LookAndFeel != previous.LookAndFeel) values["look_and_feel"] = choice.LookAndFeel == DesktopLookAndFeel.Modern ? "modern" : "classic";
        if (choice.Density != previous.Density) values["density"] = choice.Density == DesktopDensity.Compact ? "compact" : "comfortable";
        if (choice.ReadingFont != previous.ReadingFont) values["reading_font"] = choice.ReadingFont == DesktopReadingFont.Monospace ? "monospace" : "inter";
        if (choice.HighContrast != previous.HighContrast) values["high_contrast"] = choice.HighContrast ? "true" : "false";
        if (choice.ReduceMotion != previous.ReduceMotion) values["reduce_motion"] = choice.ReduceMotion ? "true" : "false";
        return state with { DesktopAppearance = values };
    }

    public void Dispose() => _disposed = true;
}
