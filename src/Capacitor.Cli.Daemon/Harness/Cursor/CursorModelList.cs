using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Cursor;

/// <summary><c>cursor-agent models</c>: an "Available models" heading, one <c>id - Name</c> line per
/// model, marked <c>(current, default)</c> where it applies, then a tip. The ids are Cursor's display
/// ids, which a launch resolves against its session's parameterized ones.</summary>
internal sealed partial class CursorModelList(CursorPaths paths, Func<string, string?> variable) : ICliModelList {
    const string Heading = "Available models";
    const string Tip     = "Tip:";
    const string None    = "No models available for this account.";

    public IReadOnlyList<string> ArgumentsFor(string cliPath) => ["models"];

    public IReadOnlyList<string> FingerprintPaths => [Path.Combine(ConfigDir, "cli-config.json")];

    /// <summary>The directory the CLI resolves its config in: <c>CURSOR_CONFIG_DIR</c>, then
    /// <c>XDG_CONFIG_HOME/cursor</c>, then <c>~/.cursor</c>.</summary>
    string ConfigDir =>
        Set("CURSOR_CONFIG_DIR") ?? (Set("XDG_CONFIG_HOME") is { } xdg ? Path.Combine(xdg, "cursor") : paths.CursorDir);

    string? Set(string name) => variable(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
        var lines = stdout.Split('\n').Select(l => l.Trim()).ToArray();
        if (lines.Contains(None)) return [];

        var start = Array.IndexOf(lines, Heading);
        if (start < 0) return null;

        var models = lines.Skip(start + 1)
            .TakeWhile(line => !line.StartsWith(Tip, StringComparison.Ordinal))
            .Select(Entry)
            .OfType<VendorModelOption>()
            .ToArray();
        return models.Length == 0 ? null : models;
    }

    static VendorModelOption? Entry(string line) {
        var entry = Markers().Replace(line, "");
        var dash  = entry.IndexOf(" - ", StringComparison.Ordinal);
        var id    = (dash < 0 ? entry : entry[..dash]).Trim();
        var name  = dash < 0 ? "" : entry[(dash + 3)..].Trim();
        return id.Length > 0 ? new(id, name.Length > 0 ? name : id) : null;
    }

    [GeneratedRegex(@"\s+\((?:current|default)(?:,\s*(?:current|default))*\)$")]
    private static partial Regex Markers();
}
