namespace Capacitor.Cli.Commands;

/// <summary>What the "About to import" summary counts: the scoped sessions the run will consider, split by whether a
/// repository holds them, and the scoped sessions it leaves out before classifying.</summary>
/// <param name="Repos">The distinct <c>owner/name</c> of the sessions in a repository, first seen first.</param>
/// <param name="BeforeSince">Sessions dated before <paramref name="Since"/>; an undated one is kept, as
/// <c>--since</c> keeps it.</param>
public sealed record ImportConfirmationCounts(
        int                   InRepos,
        IReadOnlyList<string> Repos,
        int                   OutsideRepo,
        int                   ExcludedBySettings,
        int                   BeforeSince,
        DateOnly?             Since
    ) {
    public int Matched => InRepos + OutsideRepo;
}
