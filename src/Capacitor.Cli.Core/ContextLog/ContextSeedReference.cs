namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The grant a launched agent reads its seed history through, and how the daemon delivers it.</summary>
/// <param name="Tier">A server-issued delivery tier token.</param>
public readonly record struct ContextSeedReference(string GrantId, string Tier);
