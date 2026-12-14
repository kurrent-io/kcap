namespace Capacitor.Cli.Daemon.Services;

/// <summary>The slash commands only an agent's own terminal can send: a composer's copy is refused, not pasted.</summary>
internal interface ITerminalOnlyCommands {
    /// <summary>What the sender is told, as a sentence the surfaces show as it stands.</summary>
    const string Refusal = "switch to the terminal to send this command";

    Task<bool> IsTerminalOnlyAsync(string text, CancellationToken ct);
}
