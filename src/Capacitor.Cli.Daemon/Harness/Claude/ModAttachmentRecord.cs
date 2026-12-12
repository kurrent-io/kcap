namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>One Claude process attached to one session, as the server registered it. <paramref name="SessionId"/> is
/// as the mod gave it; <paramref name="ReplacesAgentId"/> and <paramref name="Interrupts"/> are sent on every
/// announcement, as the server asks.</summary>
/// <param name="Interrupts">Whether the mod stops the turn when kcap interrupts it. Absent from a file written before
/// mods declared it, which reads as false until the mod attaches again.</param>
internal sealed record ModAttachmentRecord(
        string         AgentId,
        string         SessionId,
        string         ProcessKey,
        string?        ReplacesAgentId,
        DateTimeOffset AttachedAt,
        bool           Interrupts = false
    );
