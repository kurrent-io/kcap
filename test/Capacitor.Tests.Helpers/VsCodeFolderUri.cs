namespace Capacitor.Tests.Helpers;

public static class VsCodeFolderUri {
    /// <summary>A folder's URI as VS Code writes it in <c>workspace.json</c>: a Windows drive's colon escaped, as in
    /// <c>file:///c%3A/work</c>.</summary>
    public static string For(string folder) {
        var uri = new Uri(folder).AbsoluteUri;

        return uri.StartsWith("file:///", StringComparison.Ordinal) && uri.Length > 9 && char.IsAsciiLetter(uri[8]) && uri[9] == ':'
            ? string.Concat(uri.AsSpan(0, 9), "%3A", uri.AsSpan(10))
            : uri;
    }
}
