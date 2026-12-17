using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// <summary>An agent's commands, compared by what they hold: an agent row is republished only when it differs, and every
/// fetch reads a new list.</summary>
[JsonConverter(typeof(AgentSlashCommandsJsonConverter))]
public sealed class AgentSlashCommands(IReadOnlyList<AgentSlashCommandDto> items) : IEquatable<AgentSlashCommands> {
    public IReadOnlyList<AgentSlashCommandDto> Items { get; } = items;

    public bool Equals(AgentSlashCommands? other) => other is not null && Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => Equals(obj as AgentSlashCommands);

    public override int GetHashCode() => Items.Count;
}
