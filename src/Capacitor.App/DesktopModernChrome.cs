using Avalonia;
using Avalonia.Controls;
using Capacitor.App.Platform.Mac;
using Capacitor.App.Services;

namespace Capacitor.App;

/// Applies the Modern look-and-feel classes (<c>modern</c>, <c>modernGlass</c>, <c>modernMotion</c>)
/// and global accessibility gates (<c>noGlass</c>, <c>reduceMotion</c>) to every open window and popup
/// root, degrading glass to opaque surfaces under higher contrast, OS reduced-transparency or software
/// rendering, and dropping transitions when reduced motion is active.
internal sealed class DesktopModernChrome : IDisposable {
    public const string ModernClass = "modern";
    public const string GlassClass = "modernGlass";
    public const string NoGlassClass = "noGlass";
    public const string MotionClass = "modernMotion";
    public const string ReduceMotionClass = "reduceMotion";
    internal const string LookAndFeelResource = "KcapLookAndFeel";

    static readonly HashSet<WindowBase> Roots = [];
    static DesktopModernChrome? _active;
    static bool _hooked;

    readonly Application _application;
    readonly Func<bool>? _systemReducesTransparency;
    DesktopLookAndFeel _lookAndFeel;
    bool _highContrast;
    bool _reducesTransparency;
    bool _softwareRendered;
    bool _disposed;

    public DesktopModernChrome(Application application, Func<bool>? systemReducesTransparency = null) {
        _application = application;
        _systemReducesTransparency = systemReducesTransparency;
        EnsureHooked();
        _active = this;
        ReducedMotion.Changed += OnMotionChanged;
    }

    static void EnsureHooked() {
        if (_hooked) return;
        _hooked = true;
        Visual.IsVisibleProperty.Changed.AddClassHandler<WindowBase>((root, e) => {
            if (e.NewValue is true) {
                if (Roots.Add(root)) root.Closed += OnRootClosed;
                _active?.Sync(root);
            }
        });
        WindowBase.IsActiveProperty.Changed.AddClassHandler<WindowBase>((window, _) => {
            if (window.IsActive) _active?.SyncAll();
        });
    }

    static void OnRootClosed(object? sender, EventArgs e) {
        if (sender is not WindowBase root) return;
        root.Closed -= OnRootClosed;
        Roots.Remove(root);
        Clear(root);
    }

    public void Apply(DesktopLookAndFeel lookAndFeel, bool highContrast) {
        if (_disposed) return;
        _lookAndFeel = lookAndFeel;
        _highContrast = highContrast;
        if (lookAndFeel == DesktopLookAndFeel.Modern) _application.Resources[LookAndFeelResource] = DesktopLookAndFeel.Modern;
        else _application.Resources.Remove(LookAndFeelResource);
        SyncAll();
    }

    internal void Reset() => Apply(DesktopLookAndFeel.Classic, highContrast: false);

    void OnMotionChanged() {
        if (!_disposed) SyncAll();
    }

    /// Without a GPU, glass has no blur and its wide shadows are drawn on the CPU, so the app settles on the
    /// opaque surfaces for the rest of its run.
    internal static void NoteSoftwareRendering() {
        if (_active is not { _softwareRendered: false } chrome) return;
        chrome._softwareRendered = true;
        chrome.SyncAll();
    }

    void SyncAll() {
        _reducesTransparency = ReducesTransparency();
        // A copy: restyling a window can open or close a popup, which edits Roots.
        foreach (var root in Roots.ToArray()) {
            if (Roots.Contains(root)) Sync(root);
        }
    }

    void Sync(WindowBase root) {
        var modern = _lookAndFeel == DesktopLookAndFeel.Modern;
        var noGlass = _highContrast || _reducesTransparency || _softwareRendered;
        var glass = modern && !noGlass;
        var reduceMotion = ReducedMotion.IsOn;
        var motion = modern && !reduceMotion;
        ApplyClasses(root, modern, glass, noGlass, motion, reduceMotion);
    }

    bool ReducesTransparency() => _systemReducesTransparency?.Invoke() ?? OsReducesTransparency();

    static bool OsReducesTransparency() {
        if (OperatingSystem.IsWindows()) {
            try {
                return Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                    "EnableTransparency", 1) is 0;
            } catch {
                return false;
            }
        }
        if (!OperatingSystem.IsMacOS()) return false;
        try {
            var workspace = AppKitInterop.Send(AppKitInterop.GetClass("NSWorkspace"), AppKitInterop.Selector("sharedWorkspace"));
            return IsEnabled(workspace, "accessibilityDisplayShouldReduceTransparency")
                || IsEnabled(workspace, "accessibilityDisplayShouldIncreaseContrast");
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
            return false;
        }
    }

    static bool IsEnabled(nint target, string preference) {
        var selector = AppKitInterop.Selector(preference);
        return (AppKitInterop.Send(target, AppKitInterop.Selector("respondsToSelector:"), selector) & 0xFF) != 0
            && (AppKitInterop.Send(target, selector) & 0xFF) != 0;
    }

    static void ApplyClasses(WindowBase root, bool modern, bool glass, bool noGlass, bool motion, bool reduceMotion) {
        root.Classes.Set(ModernClass, modern);
        root.Classes.Set(GlassClass, glass);
        root.Classes.Set(NoGlassClass, noGlass);
        root.Classes.Set(MotionClass, motion);
        root.Classes.Set(ReduceMotionClass, reduceMotion);
        if (root is Window window) MacTitleBar.Note(window);
    }

    static void Clear(WindowBase root) => ApplyClasses(root, false, false, false, false, false);

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        ReducedMotion.Changed -= OnMotionChanged;
        if (ReferenceEquals(_active, this)) {
            _active = null;
            _application.Resources.Remove(LookAndFeelResource);
            foreach (var root in Roots.ToArray()) Clear(root);
        }
    }
}
