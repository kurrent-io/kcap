namespace Capacitor.Cli.Commands;

/// <summary>Why an import stopped short and left its session open, for the next one to start where it stopped.</summary>
internal enum ImportHold {
    /// <summary>A line, the session's own or an agent's, could not be redacted in time.</summary>
    Redaction,

    /// <summary>The server failed to say how much of a subagent it holds.</summary>
    AgentWatermark,
}
