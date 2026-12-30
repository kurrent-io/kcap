namespace Capacitor.Models.Transcripts.Harness.Codex;

/// Everything recorded under one call id. The id alone does not say which call a record is of: Codex can use it again in a
/// later turn, and an item that is another call can have it.
public sealed class CodexCallHistory {
    const int MaxWhole     = 16;
    const int MaxEndingIds = 64;

    /// In the order they were first seen, by a request or by an output.
    public List<CodexCall> Calls { get; init; } = [];

    /// How calls ended of which nothing else was seen yet, one for each turn.
    public List<CodexEvidence> Endings { get; init; } = [];

    /// The last records of how a call ended, whatever became of them: a copy of one can look like the ending of another call.
    public List<Guid> EndingIds { get; init; } = [];

    /// Whether a record is still to come that only this can tell what it goes with.
    internal bool Waits => Endings.Count > 0 || Calls.Exists(c => !c.IsWhole);

    internal bool Has(Guid record) => EndingIds.Contains(record) || Calls.Exists(c => c.EventId == record || c.Early?.EventId == record || c.Result?.EventId == record);

    internal void Remember(CodexEvidence ending) {
        if (EndingIds.Count == MaxEndingIds) EndingIds.RemoveAt(0);
        EndingIds.Add(ending.RecordId);
    }

    internal IEnumerable<CodexCall> OpenIn(string? turn) => Calls.Where(c => c.IsOpen && c.Turn == turn);

    /// What a result says of its call. Nothing when no other has had the id, because the id says it then, and that there is
    /// none when no request was seen.
    internal string? NameOf(CodexCall call) => call.EventId is not { } id ? "" : Calls.Count == 1 ? null : id.ToString();

    /// Those a record can be of: the ones of the turn it names, or else of no known turn. One that names none is of the
    /// current turn, or else of any.
    static List<T> Among<T>(List<T> known, Func<T, string?> turnOf, string? turn, string? current) {
        var same = (turn ?? current) is { } wanted ? known.FindAll(k => turnOf(k) == wanted) : [];
        return same.Count > 0 ? same : turn is null ? known : known.FindAll(k => turnOf(k) is null);
    }

    /// The calls a record can be of. A record that names no turn is of none of another turn while an ending of the current
    /// one waits, or one that came in it: the current turn has a call with this id that was not seen yet.
    List<CodexCall> CallsOf(Predicate<CodexCall> kind, string? turn, string? current) {
        var calls = Among(Calls.FindAll(kind), c => c.Turn, turn, current);
        return turn is null && current is not null && calls.TrueForAll(c => c.Turn != current) && Endings.Exists(e => (e.Turn ?? e.HeldIn) == current) ? [] : calls;
    }

    /// The call a record of how one ended is of, or null when it is of none that is known or nothing says which. The last
    /// one is it among calls of one turn, and never between turns.
    /// <param name="turn">The turn the record names.</param>
    /// <param name="current">The turn the source is in.</param>
    internal CodexCall? Find(string itemType, string? turn, string? current) {
        var calls = CallsOf(c => c.Covers(itemType), turn, current);
        if (calls.Count == 0 || calls.Exists(c => c.Turn != calls[0].Turn) || calls.Count > 1 && turn is not null && calls[0].Turn is null) return null;

        var call = calls.FindLast(c => c.IsAsked) ?? calls[^1];
        call.Turn ??= turn;
        return call;
    }

    /// A new call takes the output that came before it only when it is the one that can be its own: they are of one turn,
    /// and its tool can end as the output did.
    /// <returns>As <see cref="Enter"/>.</returns>
    internal IReadOnlyList<CodexEvidence> Request(CodexCall call) {
        if (Calls.FindAll(call.MayHave) is [var earlier]) {
            Calls.Remove(earlier);
            call.Early = earlier.Result;
        }

        return Enter(call);
    }

    /// A new call takes the ending that came before it and names its turn, when its tool can end so.
    /// <returns>The endings that can be of nothing any more. One that names no turn ended something before this call, and
    /// nothing after it.</returns>
    internal IReadOnlyList<CodexEvidence> Enter(CodexCall call) {
        call.Ended = Endings.FindLast(e => e.Turn is not null && e.Turn == call.Turn && call.Covers(e.ItemType));
        var lone = Endings.FindAll(e => e.Turn is null);
        Endings.RemoveAll(e => e == call.Ended || e.Turn is null);
        Calls.Add(call);
        return lone;
    }

    /// The call an output answers, which is one of its own when none is waiting; null when several are and nothing says
    /// which. One of its own takes a held ending only of its turn, which is the current one when it names none, or of no
    /// known turn.
    /// <param name="turn">The turn the output names.</param>
    /// <param name="current">The turn the source is in.</param>
    internal CodexCall? Output(string? turn, string? current) {
        switch (CallsOf(c => c.IsOpen, turn, current)) {
            case [var call]:
                call.Turn ??= turn;
                return call;
            case [_, ..]:
                return null;
        }

        var ended = Among(Endings, e => e.Turn ?? e.HeldIn, turn ?? current, current) is [var only] ? only : null;
        Endings.RemoveAll(e => e == ended);
        var output = new CodexCall { Turn = turn ?? ended?.Turn ?? current, ItemType = ended?.ItemType, Ended = ended };
        Calls.Add(output);
        return output;
    }

    /// Keeps how a call ended that is not known, for when its request or its output comes.
    /// <param name="current">The turn the source is in.</param>
    /// <returns>False when it is of none that comes: it names no turn, and can be of a call that is known or of more than one
    /// that is not.</returns>
    internal bool Hold(CodexEvidence ending, string? current) {
        if (ending.Turn is null && CallsOf(c => c.Covers(ending.ItemType), null, current).Count > 0) return false;

        // Two endings are one only when they are of the same turn, which one that names none is of when the source is in it.
        var same = (ending.Turn ?? current) is { } turn ? Endings.FindAll(e => (e.Turn ?? e.HeldIn) is { } held ? held == turn : ending.Turn is null) : Endings;
        switch (same) {
            case [var one]:
                Endings[Endings.IndexOf(one)] = one.With(ending);
                return true;
            case [_, ..]:
                return false;
        }

        Endings.Add(ending.Turn is null ? ending with { HeldIn = current } : ending);
        return true;
    }

    /// Forgets the calls that have been whole for longest past the bound, as a late ending comes soon after its output. None
    /// that waits for its request or its output goes.
    internal void Trim() {
        var whole = Calls.FindAll(c => c.IsWhole);
        foreach (var call in whole) call.Place ??= 1 + (whole.Max(c => c.Place) ?? 0);
        foreach (var call in whole.OrderBy(c => c.Place).SkipLast(MaxWhole)) Calls.Remove(call);
    }
}
