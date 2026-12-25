namespace Capacitor.Cli.Daemon.Services;

/// <summary>The slash commands only an agent's own terminal can send: a composer's copy is refused, not pasted.</summary>
internal interface ITerminalOnlyCommands {
    /// <summary>What the sender is told, as a sentence the surfaces show as it stands.</summary>
    const string Refusal = "switch to the terminal to send this command";

    /// <summary>Told when the coding tool could not list its commands, so none can be told apart.</summary>
    const string Unlisted = "the agent's commands could not be listed; try again shortly";

    /// <summary>Null to paste <paramref name="text"/>; otherwise <see cref="Refusal"/> or <see cref="Unlisted"/>.</summary>
    Task<string?> RefusalAsync(string text, CancellationToken ct);
}
