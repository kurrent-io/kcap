namespace Capacitor.Cli.Core.LocalIpc;

/// <summary>A spawn of a vendor with no terminal. The daemon answers it with an attached frame carrying the text to print,
/// then an exit frame; a daemon without <see cref="Capability"/> starts only the vendors that have a terminal.</summary>
public static class HostedStartWire {
    public const string Capability = "hosted-start/1";
}
