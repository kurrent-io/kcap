namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>How <see cref="FakeCodexAppServer"/> answers <c>turn/interrupt</c>.</summary>
public enum InterruptReply { CompleteTurn, Unanswered, Error }
