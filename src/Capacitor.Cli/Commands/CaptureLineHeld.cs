namespace Capacitor.Cli.Commands;

/// <param name="LineNumber">The 0-based wire index of the line; the message prints it 1-based, as an editor counts.</param>
public sealed record CaptureLineHeld(string SessionId, string? AgentId, int LineNumber) : ImportWarning(SessionId, AgentId) {
    public override string Message =>
        $"{Scope}line {LineNumber + 1} could not be redacted in time; nothing from it on was sent, and the next import starts there";
}
