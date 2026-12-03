namespace Capacitor.Client;

/// `Key` is display text only, which issues from two repositories can share; `Kind`, `Provider` and
/// `Value` are the server's key for the issue. `State` is the server's word for the issue's lifecycle.
public sealed record WorkContextIssue(string Key, string Title, string? Url, string? State, string Kind, string Provider, string Value) {
    public string Identity => WorkContextCards.IssueIdentity(Kind, Provider, Value);
}
