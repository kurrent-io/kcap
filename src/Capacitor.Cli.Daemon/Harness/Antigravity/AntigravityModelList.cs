using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary><c>agy models</c>: one line per model, its id then its label, and <c>--model</c> takes the id. A
/// TAB separates them when the output is piped; a terminal gets space-aligned columns instead.
/// The command runs on agy's own sign-in, as hosted launches do unless the operator gave the daemon
/// <see cref="AntigravityAdcFlag.Variable"/>: under that flag agy lists no models, and a launch on
/// Google Cloud credentials may be offered another set.</summary>
/// <param name="userHome">The operator's home, whose login keychain a mac probe links in.</param>
internal sealed partial class AntigravityModelList(
        string userHome, ILogger log, bool? macHost = null, bool? windowsHost = null) : ICliModelList {
    public IReadOnlyList<string> ArgumentsFor(string cliPath) => ["models"];

    /// <summary>Runs agy as a hosted launch does, under a private home with no agy config: a custom model
    /// declared in the operator's own settings would be listed yet unknown to a launch. The home persists in
    /// the probe's directory, so only a missing keychain link is made.</summary>
    public void PrepareEnvironment(IDictionary<string, string?> environment, string workingDirectory) {
        var home    = Path.Combine(workingDirectory, "home");
        var windows = windowsHost ?? OperatingSystem.IsWindows();

        foreach (var dir in AntigravityHostedAgentRuntimeFactory.LaunchDirectoriesIn(home, windows)) Directory.CreateDirectory(dir);
        if ((macHost ?? OperatingSystem.IsMacOS()) && !Path.Exists(Path.Combine(home, "Library", "Keychains")))
            AntigravityHomeKeychain.Apply(userHome, home, log);

        AntigravityHostedAgentRuntimeFactory.RedirectUserDirectories(environment, home, windows);
        environment.Remove("GEMINI_CLI_HOME");
        environment.Remove(AntigravityAdcFlag.Variable);
    }

    /// <summary>None: the private home holds no config of the operator's, and the sign-in is in the keychain.</summary>
    public IReadOnlyList<string> FingerprintPaths => [];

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
