using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Capacitor.App.Platform.Mac;

/// Puts each extended window's traffic lights in the system title bar. An empty toolbar is
/// what draws them in the window material and down from the top edge; Avalonia never moves them.
/// A toolbar left in place through fullscreen draws a bar across the content, so it comes off for
/// that state and the transparent title bar is put back once the state change has cleared it.
internal static partial class MacTitleBar {
    const string ObjC = "/usr/lib/libobjc.A.dylib";
    const string ToolbarId = "kcap.chrome";
    const long Unified = 3;
    const long UnifiedCompact = 4;
    const long SeparatorNone = 1;
    const long TitleHidden = 1;
    const long ZoomButton = 2;

    /// Centre and zoom-button right edge until a live frame replaces them. Modern's unified bar
    /// centres the buttons 26pt down, with the zoom button ending at x=79; Classic's compact bar
    /// centres them 20pt down, ending at x=72. Classic's own header is the title bar, so it keeps
    /// the shorter one.
    internal static double ButtonCenterY { get; private set; } = 26;
    internal static double ZoomRight { get; private set; } = 79;

    internal static void Note(Window window) {
        if (!OperatingSystem.IsMacOS() || !_installed) return;
        Sync(window);
    }

    internal static event Action? LayoutChanged;

    // Every window activation syncs, so going back to the estimates each time would shift the header twice.
    static (double CenterY, double Right)? _unifiedMeasured;
    static (double CenterY, double Right)? _compactMeasured;

    static bool _installed;
    static readonly ConditionalWeakTable<Window, Wait> Waits = new();

    sealed class Wait { public bool Once; }

    internal static void Install() {
        if (!OperatingSystem.IsMacOS() || _installed) return;
        _installed = true;
        VisualIsVisible();
        Window.WindowStateProperty.Changed.AddClassHandler<Window>((window, _) => Sync(window));
    }

    static void VisualIsVisible() =>
        Visual.IsVisibleProperty.Changed.AddClassHandler<Window>((window, change) => {
            if (change.NewValue is true) Sync(window);
        });

    static void Sync(Window window) {
        if (!window.ExtendClientAreaToDecorationsHint) return;
        var ns = NsWindow(window);
        if (ns == 0) {
            var wait = Waits.GetOrCreateValue(window);
            if (wait.Once) return;
            wait.Once = true;
            window.Opened += (_, _) => Sync(window);
            Dispatcher.UIThread.Post(() => Sync(window), DispatcherPriority.Loaded);
            return;
        }

        if (window.WindowState == WindowState.FullScreen) {
            AppKitInterop.SendVoid(ns, AppKitInterop.Selector("setToolbar:"), 0);
            return;
        }

        Adopt(window, ns);
        Dispatcher.UIThread.Post(() => Finish(window), DispatcherPriority.Loaded);
    }

    static void Finish(Window window) {
        if (window.WindowState == WindowState.FullScreen) return;
        var ns = NsWindow(window);
        if (ns == 0) return;
        AppKitInterop.SendVoid(ns, AppKitInterop.Selector("setTitlebarAppearsTransparent:"), 1);
        if (window is Views.MainWindow) Measure(ns, UsesUnifiedBar(window));
    }

    /// Only the 52pt floating-island shells (Modern main/Settings windows and onboarding) take the
    /// unified bar; Classic shells and the 40pt modal dialogs take the compact bar so their traffic
    /// lights stay centred with their 40pt title band.
    internal static bool UsesUnifiedBar(Window window) => window switch {
        Views.MainWindow { Onboarding: not null } => true,
        Views.MainWindow or Views.SettingsWindow => window.Classes.Contains(DesktopModernChrome.ModernClass),
        _ => false,
    };

    static void Adopt(Window window, nint ns) {
        var unified = UsesUnifiedBar(window);
        if (Responds(ns, "setToolbarStyle:"))
            AppKitInterop.SendVoid(ns, AppKitInterop.Selector("setToolbarStyle:"), (nint)(unified ? Unified : UnifiedCompact));
        if (window is Views.MainWindow) {
            var (centerY, right) = unified ? _unifiedMeasured ?? (26, 79) : _compactMeasured ?? (20, 72);
            Seed(centerY, right);
        }
        if (Responds(ns, "setTitlebarSeparatorStyle:"))
            AppKitInterop.SendVoid(ns, AppKitInterop.Selector("setTitlebarSeparatorStyle:"), (nint)SeparatorNone);
        AppKitInterop.SendVoid(ns, AppKitInterop.Selector("setTitleVisibility:"), (nint)TitleHidden);
        AppKitInterop.SendVoid(ns, AppKitInterop.Selector("setTitlebarAppearsTransparent:"), 1);

        var toolbar = AppKitInterop.Send(ns, AppKitInterop.Selector("toolbar"));
        if (IsOurs(toolbar)) return;
        var created = CreateToolbar();
        AppKitInterop.SendVoid(ns, AppKitInterop.Selector("setToolbar:"), created);
        AppKitInterop.Release(created);
    }

    static nint CreateToolbar() {
        var toolbar = AppKitInterop.Send(AppKitInterop.GetClass("NSToolbar"), AppKitInterop.Selector("alloc"));
        toolbar = AppKitInterop.Send(toolbar, AppKitInterop.Selector("initWithIdentifier:"), AppKitInterop.String(ToolbarId));
        AppKitInterop.SendVoid(toolbar, AppKitInterop.Selector("setAllowsUserCustomization:"), 0);
        AppKitInterop.SendVoid(toolbar, AppKitInterop.Selector("setAutosavesConfiguration:"), 0);
        if (Responds(toolbar, "setShowsBaselineSeparator:"))
            AppKitInterop.SendVoid(toolbar, AppKitInterop.Selector("setShowsBaselineSeparator:"), 0);
        return toolbar;
    }

    static bool IsOurs(nint toolbar) {
        if (toolbar == 0) return false;
        var ident = AppKitInterop.Send(toolbar, AppKitInterop.Selector("identifier"));
        if (ident == 0) return false;
        var expected = AppKitInterop.String(ToolbarId);
        return (AppKitInterop.Send(ident, AppKitInterop.Selector("isEqualToString:"), expected) & 0xFF) != 0;
    }

    static void Measure(nint window, bool unified) {
        var button = AppKitInterop.Send(window, AppKitInterop.Selector("standardWindowButton:"), (nint)ZoomButton);
        if (button == 0) return;
        var frame = Frame(button);
        var super = AppKitInterop.Send(button, AppKitInterop.Selector("superview"));
        if (super == 0 || frame.Width < 1 || frame.Height < 1) return;
        var bounds = Bounds(super);
        var centerY = bounds.Height - frame.Y - frame.Height / 2;
        var right = frame.X + frame.Width;
        if (centerY is < 8 or > 64 || right is < 40 or > 160) return;
        if (unified) _unifiedMeasured = (centerY, right);
        else _compactMeasured = (centerY, right);
        Seed(centerY, right);
    }

    static void Seed(double centerY, double right) {
        if (Math.Abs(ButtonCenterY - centerY) < 0.5 && Math.Abs(ZoomRight - right) < 0.5) return;
        ButtonCenterY = centerY;
        ZoomRight = right;
        LayoutChanged?.Invoke();
    }

    static nint NsWindow(Window window) {
        var platform = window.TryGetPlatformHandle();
        if (platform is null || platform.Handle == 0) return 0;
        if (platform.HandleDescriptor == "NSWindow") return platform.Handle;
        var windowSelector = AppKitInterop.Selector("window");
        if (!Responds(platform.Handle, windowSelector)) return 0;
        return AppKitInterop.Send(platform.Handle, windowSelector);
    }

    static bool Responds(nint target, string selector) =>
        Responds(target, AppKitInterop.Selector(selector));

    static bool Responds(nint target, nint selector) =>
        (AppKitInterop.Send(target, AppKitInterop.Selector("respondsToSelector:"), selector) & 0xFF) != 0;

    static NsRect Frame(nint view) => Rect(view, AppKitInterop.Selector("frame"));
    static NsRect Bounds(nint view) => Rect(view, AppKitInterop.Selector("bounds"));

    static NsRect Rect(nint view, nint selector) {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64) return SendRect(view, selector);
        SendRectStret(out var rect, view, selector);
        return rect;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NsRect {
        public double X;
        public double Y;
        public double Width;
        public double Height;
    }

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
    private static partial NsRect SendRect(nint receiver, nint selector);

    [LibraryImport(ObjC, EntryPoint = "objc_msgSend_stret")]
    private static partial void SendRectStret(out NsRect rect, nint receiver, nint selector);
}
