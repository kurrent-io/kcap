using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Capacitor.App.Platform.Windows;

/// The per-user registration that has Windows start the app for a kcap:// link, passing the link as its argument.
/// Written at every start from an installed copy, so it follows the install wherever it is, and removed with it.
public static class WindowsLinkScheme {
    public const string ClassesKey = @"Software\Classes";
    const string Scheme = "kcap";
    const string CommandKey = @"shell\open\command";

    public static string CommandFor(string appExe) => $"\"{appExe}\" \"%1\"";

    /// The executable a registered command starts, or null when it is not one this class writes.
    public static string? ExecutableOf(string? command) =>
        command is ['"', .. var rest] && rest.IndexOf('"') is > 0 and var end ? rest[..end] : null;

    [SupportedOSPlatform("windows")]
    public static void Register(string appExe, string classesKey = ClassesKey) {
        using var scheme = Registry.CurrentUser.CreateSubKey($@"{classesKey}\{Scheme}");
        if (string.Equals(Current(scheme), CommandFor(appExe), StringComparison.Ordinal)) return;
        scheme.SetValue("", "URL:kcap", RegistryValueKind.String);
        scheme.SetValue("URL Protocol", "", RegistryValueKind.String);
        using var command = scheme.CreateSubKey(CommandKey);
        command.SetValue("", CommandFor(appExe), RegistryValueKind.String);
    }

    /// Removes the registration when it starts a copy under <paramref name="appDirectory"/>; another install's stays.
    [SupportedOSPlatform("windows")]
    public static void Unregister(string appDirectory, string classesKey = ClassesKey) {
        string? registered;
        using (var scheme = Registry.CurrentUser.OpenSubKey($@"{classesKey}\{Scheme}")) {
            if (scheme is null) return;
            registered = ExecutableOf(Current(scheme));
        }
        if (registered is not null && LegacyPaths.Within(registered, appDirectory))
            Registry.CurrentUser.DeleteSubKeyTree($@"{classesKey}\{Scheme}", throwOnMissingSubKey: false);
    }

    [SupportedOSPlatform("windows")]
    static string? Current(RegistryKey scheme) {
        using var command = scheme.OpenSubKey(CommandKey);
        return command?.GetValue("") as string;
    }
}
