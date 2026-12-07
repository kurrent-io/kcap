namespace Capacitor.Client;

/// `Key` is display text only, which issues from two repositories can share; `Kind`, `Provider` and
/// `Value` are the server's key for the issue. `State` is the server's word for the issue's lifecycle. `IsSeed` is the
/// server's mark on the issue the work item is keyed on.
public sealed record WorkContextIssue(string Key, string Title, string? Url, string? State, string Kind, string Provider, string Value, bool IsSeed) {
    public string Identity => WorkContextCards.IssueIdentity(Kind, Provider, Value);
}
