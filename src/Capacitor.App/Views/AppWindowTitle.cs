namespace Capacitor.App.Views;

/// The name in the title bar. <see cref="MainWindow.TitleEnvVar"/> replaces the "kcap" prefix so a
/// second copy stays distinct. A title the window binds is not one of these fixed strings.
static class AppWindowTitle {
    public static string Prefix =>
        Environment.GetEnvironmentVariable(MainWindow.TitleEnvVar)?.Trim() is { Length: > 0 } raw ? raw : "kcap";

    public static string? Prefixed(string? title) => Prefixed(Prefix, title);

    internal static string? Prefixed(string prefix, string? title) {
        if (string.IsNullOrEmpty(title)) return null;
        if (title is "kcap" or "kcap Desktop") return prefix;
        if (title.StartsWith("kcap — ", StringComparison.Ordinal))
            return string.Concat(prefix, title.AsSpan("kcap".Length));
        if (title == "kcap Update") return $"{prefix} — Update";
        if (title == "About kcap") return $"{prefix} — About";
        return null;
    }
}
