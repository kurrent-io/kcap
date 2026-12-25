namespace Capacitor.App.Views;

/// The name in the title bar. <see cref="MainWindow.TitleEnvVar"/> replaces the "kcap" prefix so a
/// second copy stays distinct. A title the window binds is not one of these fixed strings.
static class AppWindowTitle {
    public static string Prefix =>
        Environment.GetEnvironmentVariable(MainWindow.TitleEnvVar)?.Trim() is { Length: > 0 } raw ? raw : "kcap";

    public static string? Prefixed(string? title) => Prefixed(Prefix, title);

    internal static string? Prefixed(string prefix, string? title) => title switch {
        "kcap" or "kcap Desktop" => prefix,
        "kcap Update" => $"{prefix} — Update",
        "About kcap" => $"{prefix} — About",
        not null when title.StartsWith("kcap — ", StringComparison.Ordinal) => string.Concat(prefix, title.AsSpan("kcap".Length)),
        _ => null,
    };
}
