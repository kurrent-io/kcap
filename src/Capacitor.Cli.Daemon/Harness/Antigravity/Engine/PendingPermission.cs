namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>A step the engine has paused on, waiting for the host to answer a permission prompt.</summary>
internal sealed record PendingPermission(uint StepIndex, string Action, string Target);
