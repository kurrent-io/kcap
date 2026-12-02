namespace Capacitor.Cli.Core.WakeUps;

/// <see cref="Refused"/> is the server's coded answer for this session, which a later read may change;
/// <see cref="Unsupported"/> is a server with wake-ups switched off; <see cref="Unreachable"/> is no usable
/// answer at all, so a reader may keep what it had.
public enum SessionWakeUpsReadKind { Ready, Refused, Unsupported, SignedOut, Unreachable }
