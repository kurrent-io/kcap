namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>A launch's place in a shared workspace: the held path it runs in, or a coded launch failure.</summary>
internal readonly record struct SharedWorkspaceJoin(string? Path, string? Refusal);
