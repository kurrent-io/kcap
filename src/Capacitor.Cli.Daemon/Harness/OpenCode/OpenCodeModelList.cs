using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.OpenCode;

/// <summary><c>opencode models</c>: one <c>provider/model</c> id per line, the value <c>opencode acp</c>'s
/// model option takes. <c>--standalone</c> answers from a private server, so the probe never starts
/// OpenCode's background service. It runs in a directory of its own, so no repository's config adds to
/// the list.</summary>
internal sealed partial class OpenCodeModelList(OpenCodePaths paths, Func<string, string?> variable) : ICliModelList {
    public IReadOnlyList<string> Arguments => ["models", "--standalone"];

    /// <summary>Hosted launches run without external plugins, and a plugin can add a provider.</summary>
    public void PrepareEnvironment(IDictionary<string, string?> environment) =>
        environment[OpenCodeLaunchEnvironment.PureVariable] = "1";

    public IReadOnlyList<string> FingerprintPaths => [
        .. OpenCodeHeadlessConfig.UserConfigFiles(paths, variable),
        Path.Combine(paths.DataDir, "auth.json"),
    ];

    public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
        var models = stdout.Split('\n')
            .Select(l => l.Trim())
            .Where(l => ModelId().IsMatch(l))
            .Distinct(StringComparer.Ordinal)
            .Select(id => new VendorModelOption(id, id))
            .ToArray();
        return models.Length == 0 ? null : models;
    }

    [GeneratedRegex(@"^[^\s/]+/\S+$")]
    private static partial Regex ModelId();
}
