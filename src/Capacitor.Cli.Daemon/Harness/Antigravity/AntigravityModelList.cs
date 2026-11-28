using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary><c>agy models</c>: one <c>id&lt;TAB&gt;label</c> line per model, and <c>--model</c> takes the id.
/// Under the Google Cloud credentials the daemon gives hosted launches (<c>AGY_ADC_AUTH=1</c>) agy
/// refuses to list models, so the command runs on the account sign-in instead. Its list can differ
/// from what a launch on those credentials may run.</summary>
internal sealed class AntigravityModelList(AntigravityPaths paths) : ICliModelList {
    public IReadOnlyList<string> ArgumentsFor(string cliPath) => ["models"];

    internal const string AdcFlagVariable = "AGY_ADC_AUTH";

    public void PrepareEnvironment(IDictionary<string, string?> environment) => environment.Remove(AdcFlagVariable);

    /// <summary>Custom models are declared in agy's CLI settings; the sign-in itself is in the keyring.</summary>
    public IReadOnlyList<string> FingerprintPaths => [paths.CliSettingsJson];

    public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
        var models = new List<VendorModelOption>();
        foreach (var line in stdout.Split('\n')) {
            var tab   = line.IndexOf('\t');
            var id    = (tab < 0 ? line : line[..tab]).Trim();
            var label = tab < 0 ? "" : line[(tab + 1)..].Trim();
            if (id.Length == 0 || id.Any(char.IsWhiteSpace)) continue;
            if (models.Any(m => m.Value == id)) continue;
            models.Add(new(id, label.Length > 0 ? label : id));
        }
        return models.Count == 0 ? null : models;
    }
}
