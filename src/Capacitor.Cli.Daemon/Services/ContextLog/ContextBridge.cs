namespace Capacitor.Cli.Daemon.Services.ContextLog;

/// <summary>A launch's context bridge: <see cref="Url"/> is the token's URL and revoke handle, <see cref="File"/> the
/// one-shot file that carries it to <c>kcap mcp context</c>.</summary>
internal sealed record ContextBridge(string Url, string File);
