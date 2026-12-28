using System.Text.RegularExpressions;

namespace Capacitor.Cli.Core.Harness.Copilot;

/// <summary>Reads a folder or file URI from VS Code's workspace storage as a local path.</summary>
public static partial class VsCodeFileUri {
    /// <summary>The local path a <c>file:</c> URI names; null for any other URI. VS Code escapes a drive letter's colon
    /// (<c>file:///c%3A/work</c>), which <see cref="Uri.LocalPath"/> keeps as <c>/c:/work</c>, a path no folder
    /// matches.</summary>
    public static string? LocalPath(string? uri) {
        if (uri is null) return null;

        var unescaped = EscapedDrive().Replace(uri, "file:///$1:");

        return Uri.TryCreate(unescaped, UriKind.Absolute, out var parsed) && parsed.IsFile ? parsed.LocalPath : null;
    }

    [GeneratedRegex("^file:///([A-Za-z])%3A", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EscapedDrive();
}
