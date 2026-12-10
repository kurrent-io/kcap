namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// A runtime whose session hooks record but whose approvals and questions reach a person as ACP
/// interactions. The server admits an interaction only for a session bound to the agent, so the
/// orchestrator binds <see cref="AcpSessionId"/> once the server holds the agent. It never forwards
/// a transcript for it: the hooks already record that session.
/// </summary>
internal interface IAcpInteractionSource {
    string  AcpSessionId  { get; }
    string? ResolvedModel { get; }

    /// <summary>The server has bound the session (<paramref name="bound"/>), or never will. Nothing may be
    /// asked before this, and nothing at all when it is false.</summary>
    void ServerBindSettled(bool bound);
}
