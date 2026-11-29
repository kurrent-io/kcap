using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Capacitor.App.Platform.Linux;
using Capacitor.App.Platform.Mac;

namespace Capacitor.App.Services;

/// Reduced motion from either the user's Appearance toggle or the OS setting (macOS Accessibility,
/// Windows client-area animations, or the Linux XDG settings portal). Re-checked on window activation.
public static partial class ReducedMotion {
    static bool _installed;
    static bool? _override;
    static bool _userPreferred;

    public static bool IsOn { get; private set; }

    /// Raised on the UI thread when <see cref="IsOn"/> changes.
    public static event Action? Changed;

    public static void Install() {
        if (_installed) return;
        _installed = true;
        Refresh();
        WindowBase.IsActiveProperty.Changed.AddClassHandler<WindowBase>((window, _) => {
            if (window.IsActive) Refresh();
        });
    }

    public static void SetUserPreference(bool reduce) {
        if (_userPreferred == reduce) return;
        _userPreferred = reduce;
        Refresh();
    }

    public static void Refresh() {
        var on = _override ?? (_userPreferred || Read());
        if (on == IsOn) return;
        IsOn = on;
        Changed?.Invoke();
    }

    /// Pins the setting for a test, or hands it back to the OS and user preference with null.
    internal static void OverrideForTesting(bool? on) {
        _override = on;
        Refresh();
    }

    static bool Read() {
        try {
            if (OperatingSystem.IsMacOS()) {
                var workspace = AppKitInterop.Send(AppKitInterop.GetClass("NSWorkspace"), AppKitInterop.Selector("sharedWorkspace"));
                return (AppKitInterop.Send(workspace, AppKitInterop.Selector("accessibilityDisplayShouldReduceMotion")) & 0xFF) != 0;
            }
            if (OperatingSystem.IsWindows())
                return SystemParametersInfo(GetClientAreaAnimation, 0, out var animations, 0) && animations == 0;
            if (OperatingSystem.IsLinux())
                return LinuxReducedMotion.PrefersReduced() == true;
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
            return false;
        }
        return false;
    }

    const uint GetClientAreaAnimation = 0x1042;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, out int value, uint winIni);
}
