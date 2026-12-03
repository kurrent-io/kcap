namespace Capacitor.Cli.Ide;

/// <param name="State"><c>dormant</c>, <c>connecting</c>, <c>connected</c>, <c>retrying</c> or <c>signed_out</c>.</param>
/// <param name="Url">The server kcap is configured for; absent when none is.</param>
/// <param name="UserId">The signed-in user, present only while <paramref name="State"/> is <c>connected</c>.</param>
internal sealed record ServerConnection(string State, string? Detail = null, string? Url = null, string? UserId = null);
