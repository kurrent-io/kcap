using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary><c>agy models</c>: one line per model, its id then its label, and <c>--model</c> takes the id. A
/// TAB separates them when the output is piped; a terminal gets space-aligned columns instead.
/// Under the Google Cloud credentials the daemon gives hosted launches (<c>AGY_ADC_AUTH=1</c>) agy
/// refuses to list models, so the command runs on the account sign-in instead. Its list can differ
/// from what a launch on those credentials may run.</summary>
internal sealed partial class AntigravityModelList(AntigravityPaths paths) : ICliModelList {
    internal const string AdcFlagVariable = "AGY_ADC_AUTH";

    public IReadOnlyList<string> ArgumentsFor(string cliPath) => ["models"];

    public void PrepareEnvironment(IDictionary<string, string?> environment) => environment.Remove(AdcFlagVariable);

    /// <summary>Custom models are declared in agy's CLI settings; the sign-in itself is in the keyring.</summary>
    public IReadOnlyList<string> FingerprintPaths => [paths.CliSettingsJson];

    public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
        var models = new List<VendorModelOption>();
        foreach (var raw in stdout.Split('\n')) {
            // Only the end is trimmed: a row that starts with a separator has an empty id column.
            var line  = raw.TrimEnd();
            var split = Separator().Match(line);
            var id    = (split.Success ? line[..split.Index] : line).Trim();
            var label = split.Success ? line[(split.Index + split.Length)..].Trim() : "";
            if (id.Length == 0 || id.Any(char.IsWhiteSpace)) continue;
            if (models.Any(m => m.Value == id)) continue;
            models.Add(new(id, label.Length > 0 ? label : id));
        }
        return models.Count == 0 ? null : models;
    }

    /// <summary>A single space is never a column break: progress and error text is ordinary prose.</summary>
    [GeneratedRegex(@"\t+| {2,}")]
    private static partial Regex Separator();
}
