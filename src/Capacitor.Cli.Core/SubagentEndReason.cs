namespace Capacitor.Cli.Core;

/// <summary>The <see cref="AcpEventEnvelope.EndReason"/> of a <see cref="AcpEventKind.SubagentCompleted"/> whose run did not
/// complete. One that did, or whose vendor does not say, has none.</summary>
public static class SubagentEndReason {
    public const string Interrupted = "interrupted";
    public const string Failed      = "failed";
}
