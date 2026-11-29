using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Capacitor.App.Platform.Linux;
using Capacitor.App.Platform.Mac;

namespace Capacitor.App.Services;

/// Reduced motion from either the user's Appearance toggle or the OS setting (macOS Accessibility,
/// Windows client-area animations, or the Linux XDG settings portal). Re-checked on window activation.
public static partial class ReducedMotion {
    static bool _installed;
    static bool? _override;
    static bool _userPreferred;
    static bool _system;
    static bool _linuxSystem;
    static int _linuxReading;
    static int _linuxRereadWanted;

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
        _system = Read();
        Publish();
    }

    static void Publish() {
        var on = _override ?? (_userPreferred || _system);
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
            if (OperatingSystem.IsLinux()) {
                StartLinuxRead();
                return _linuxSystem;
            }
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
            return false;
        }
        return false;
    }

    // The portal answers over D-Bus, so the UI thread takes the last answer and publishes the next one when it lands.
    // A refresh asked for mid-read runs one more read after it, so a change made meanwhile is not missed.
    static void StartLinuxRead() {
        if (Interlocked.Exchange(ref _linuxReading, 1) == 1) {
            Volatile.Write(ref _linuxRereadWanted, 1);
            return;
        }
        _ = Task.Run(async () => {
            var reduced = await LinuxReducedMotion.PrefersReducedAsync().ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => {
                Volatile.Write(ref _linuxReading, 0);
                if (reduced is { } value && value != _linuxSystem) {
                    _linuxSystem = value;
                    _system = value;
                    Publish();
                }
                if (Interlocked.Exchange(ref _linuxRereadWanted, 0) == 1) StartLinuxRead();
            });
        });
    }

    const uint GetClientAreaAnimation = 0x1042;

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, out int value, uint winIni);
}
