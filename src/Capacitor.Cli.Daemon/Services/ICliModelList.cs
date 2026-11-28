using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>A vendor CLI command that prints the models its signed-in account can launch.</summary>
internal interface ICliModelList {
    IReadOnlyList<string> Arguments { get; }

    /// <summary>Adjusts the daemon environment the command inherits, so it lists what a hosted launch is offered.</summary>
    void PrepareEnvironment(IDictionary<string, string?> environment) { }

    /// <summary>Files whose change can change the list, such as the vendor's sign-in or provider config.</summary>
    IReadOnlyList<string> FingerprintPaths { get; }

    /// <summary>The models in the command's standard output, or null when it holds none, never an empty
    /// list: an empty one would hide the launcher's other sources.</summary>
    IReadOnlyList<VendorModelOption>? Parse(string stdout);
}
