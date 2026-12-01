namespace Capacitor.App.ViewModels.Inbox;

/// <summary>A context line: styled runs, or, when it holds only unlinked code, a column of path pills. A typed line holds text a
/// person wrote, which the card folds to its first three lines.</summary>
public sealed record InboxLine(IReadOnlyList<InboxRun> Runs, IReadOnlyList<string> Pills, bool IsTyped = false) {
    public bool IsEvidence => Pills.Count > 0;
    public bool IsProse    => !IsEvidence && !IsTyped;
}
