using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>A vendor CLI command that prints the models its signed-in account can launch.</summary>
internal interface ICliModelList {
    /// <summary>The command's arguments for the CLI at <paramref name="cliPath"/>, whose build may decide them.</summary>
    IReadOnlyList<string> ArgumentsFor(string cliPath);

    /// <summary>Adjusts the daemon environment the command inherits, so it lists what a hosted launch is offered.
    /// <paramref name="workingDirectory"/> is the probe's own and already exists.</summary>
    void PrepareEnvironment(IDictionary<string, string?> environment, string workingDirectory) { }

    /// <summary>Files whose change can change the list, such as the vendor's sign-in or provider config.</summary>
    IReadOnlyList<string> FingerprintPaths { get; }

    /// <summary>The models in the command's standard output; empty only when the command says the account has
    /// none, and null when the output is no answer at all, so a failed probe never withdraws a working list.</summary>
    IReadOnlyList<VendorModelOption>? Parse(string stdout);
}
