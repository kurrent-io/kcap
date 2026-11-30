using System.Text.Json;

namespace Capacitor.Cli.Core.ContextLog;

/// <summary>One page of seed history. <see cref="Items"/> are log items read with <c>LogItemJsonContext</c>;
/// <see cref="Through"/> is the decimal log position the seed covers and <see cref="Outcome"/> a <see cref="ContextLogReadOutcomes"/> token.</summary>
public readonly record struct ContextSeedPage(IReadOnlyList<JsonElement> Items, string? NextCursor, string Through, string Outcome);
