using Capacitor.Cli.Recording;
namespace Capacitor.Cli.Commands;

/// <summary>
/// Progress events emitted by <see cref="SessionImporter.ImportSessionAsync"/>
/// and <see cref="SessionImporter.SendTranscriptBatches"/> for UI layers that
/// want to render a live view of an in-flight import.
/// </summary>
public abstract record ImportProgress;

/// <summary>
/// Fired after a transcript batch is flushed to the server.
/// <paramref name="AgentId"/> is non-null when the flushed batch belongs to a
/// subagent transcript, letting callers attribute lines to the right owner.
/// </summary>
public sealed record BatchFlushed(string? AgentId, int LinesAdded) : ImportProgress;

/// <summary>Fired when the importer begins streaming a subagent's transcript inline.</summary>
public sealed record SubagentStarted(string AgentId) : ImportProgress;

/// <summary>Fired after a subagent's transcript has been fully streamed.</summary>
public sealed record SubagentFinished(string AgentId, int LinesSent) : ImportProgress;

/// <summary>
/// Content the importer left behind without failing the session. Every sink must show these:
/// an import that reports success while a warning went unrendered is a silent loss. The session
/// id travels on the event because a routed source's sink is shared by every session of the run.
/// </summary>
public abstract record ImportWarning(string SessionId, string? AgentId) : ImportProgress {
    public abstract string Message { get; }

    protected string Scope => AgentId is null ? "" : $"subagent {AgentId} ";
}

/// <summary>A line that alone exceeds the batch byte budget; it cannot be split, so it is not sent.</summary>
/// <param name="LineNumber">The 0-based wire index; the message prints it 1-based, as an editor counts.</param>
public sealed record LineSkipped(string SessionId, string? AgentId, int LineNumber, int Bytes)
    : ImportWarning(SessionId, AgentId) {
    public override string Message =>
        $"{Scope}line {LineNumber + 1} skipped: {Bytes} bytes exceeds the {TranscriptBatchBuffer.MaxBytes >> 20} MiB per-line limit";
}

/// <summary>A batch the server refused, or that never reached it, on a path that keeps going past the loss.</summary>
/// <param name="FirstLineNumber">The 0-based wire index of the first line, as LastLineNumber is of the last; the message prints both 1-based.</param>
public sealed record BatchDropped(string SessionId, string? AgentId, int FirstLineNumber, int LastLineNumber, string Reason)
    : ImportWarning(SessionId, AgentId) {
    public override string Message => $"{Scope}lines {FirstLineNumber + 1}-{LastLineNumber + 1} dropped: {Reason}";
}

/// <summary>A subagent a resume gave up on so its parent can finish: its transcript is missing, or the server keeps
/// refusing its lines. What already landed stays.</summary>
public sealed record SubagentSkipped(string SessionId, string AgentId, string Reason)
    : ImportWarning(SessionId, AgentId) {
    public override string Message => $"{Scope}skipped: {Reason}";
}

/// <summary>A subagent of a loaded session that a pass over its subagents could not deliver. The server's watermark
/// for it stays where it was, so a later import tries again.</summary>
public sealed record SubagentNotDelivered(string SessionId, string AgentId, string Reason)
    : ImportWarning(SessionId, AgentId) {
    public override string Message => $"{Scope}not delivered: {Reason}. A later import retries it.";
}

/// <summary>Subagents a pass over loaded sessions could not list, so it left them for a later import.</summary>
public sealed record SubagentsUnlisted(string SessionId, string Reason) : ImportWarning(SessionId, null) {
    public override string Message => $"subagents could not be listed: {Reason}. A later import retries them.";
}
