using Capacitor.Client;

namespace Capacitor.Cli.Ide;

/// <summary>One client subscription: the project it selects, or every row when it names none, and the rows the client holds
/// for it as they were last sent, by id.</summary>
internal sealed class IdeSubscription<TRow>(string id, ProjectScope? scope) {
    public string Id { get; } = id;

    public Dictionary<string, TRow> Sent { get; } = new(StringComparer.Ordinal);

    public bool Selects(AgentRow row) => scope?.Matches(row) ?? true;
}
