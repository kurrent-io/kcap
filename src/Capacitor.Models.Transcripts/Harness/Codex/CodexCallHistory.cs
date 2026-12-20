namespace Capacitor.Models.Transcripts.Harness.Codex;

/// Everything recorded under one call id. The id alone does not say which call a record is of: Codex can use it again in a
/// later turn, and an item that is another call can have it.
public sealed class CodexCallHistory {
    const int MaxCalls = 16;

    /// In the order they were first seen, by a request or by an output.
    public List<CodexCall> Calls { get; init; } = [];

    /// How calls ended of which nothing else was seen yet, one for each turn.
    public List<CodexEvidence> Endings { get; init; } = [];

    internal bool IsOpen => Calls.Exists(c => c.IsOpen);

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

    /// The call a record of how one ended is of, or null when it is of none that is known or nothing says which. The last
    /// one is it among calls of one turn, and never between turns.
    /// <param name="turn">The turn the record names.</param>
    /// <param name="current">The turn the source is in.</param>
    internal CodexCall? Find(string itemType, string? turn, string? current) {
        var calls = Among(Calls.FindAll(c => c.Covers(itemType)), c => c.Turn, turn, current);
        if (calls.Count == 0 || calls.Exists(c => c.Turn != calls[0].Turn) || calls.Count > 1 && turn is not null && calls[0].Turn is null) return null;

        var call = calls.FindLast(c => c.IsAsked) ?? calls[^1];
        call.Turn ??= turn;
        return call;
    }

    /// A new call takes the output and the ending that came before it only when nothing else can tell whose they are: they
    /// name its turn, and its tool can end so.
    internal void Request(CodexCall call) {
        if (Calls.FindLast(call.MayHave) is { } earlier) {
            Calls.Remove(earlier);
            call.Early = earlier.Result;
        }

        call.Ended = Endings.FindLast(e => e.Turn is not null && e.Turn == call.Turn && call.Covers(e.ItemType));
        // One that names no turn ended something before this call, and nothing after it.
        Endings.RemoveAll(e => e == call.Ended || e.Turn is null);
        Add(call);
    }

    /// The call an output answers, which is one of its own when none is waiting; null when several are and nothing says
    /// which.
    /// <param name="turn">The turn the output names.</param>
    /// <param name="current">The turn the source is in.</param>
    internal CodexCall? Output(string? turn, string? current) {
        switch (Among(Calls.FindAll(c => c.IsOpen), c => c.Turn, turn, current)) {
            case [var call]:
                call.Turn ??= turn;
                return call;
            case [_, ..]:
                return null;
        }

        var ended = Among(Endings, e => e.Turn, turn, current) is [var only] ? only : null;
        Endings.RemoveAll(e => e == ended);
        var output = new CodexCall { Turn = turn ?? ended?.Turn ?? current, ItemType = ended?.ItemType, Ended = ended };
        Add(output);
        return output;
    }

    /// Keeps how a call ended that is not known, for when its request or its output comes. One that names no turn and can be
    /// of a call that is known is of none that comes.
    internal void Hold(CodexEvidence ending) {
        if (ending.Turn is null && Calls.Exists(c => c.Covers(ending.ItemType))) return;

        var same = Endings.FindLastIndex(e => e.Turn is null || ending.Turn is null || e.Turn == ending.Turn);
        if (same >= 0) {
            Endings[same] = Endings[same].With(ending);
            return;
        }

        if (Endings.Count == MaxCalls) Endings.RemoveAt(0);
        Endings.Add(ending);
    }

    internal void Add(CodexCall call) {
        if (Calls.Count == MaxCalls) Calls.RemoveAt(0);
        Calls.Add(call);
    }
}
