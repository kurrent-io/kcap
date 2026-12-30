namespace Capacitor.Cli.Core.Harness;

/// <summary>
/// One product as a user sees it: the harnesses that share a label are listed, switched and filtered
/// together. Members are in registry order and the first is the one to launch when several are found.
/// Recorded sessions keep their member's own vendor token, so a member is never renamed into another.
/// </summary>
public sealed record HarnessEntry(string Label, IReadOnlyList<HarnessId> Members) {
    public HarnessId Preferred => Members[0];

    public bool Contains(HarnessId id) => Members.Contains(id);
}
