namespace Capacitor.Models.Transcripts.Harness.Codex;

/// Everything recorded under one call id. The id alone does not say which call a record is of: Codex can use it again in a
/// later turn, and an item that is another call can have it.
public sealed class CodexCallHistory {
    const int MaxCalls = 16;

    /// In the order they were first seen, by a request or by an output.
    public List<CodexCall> Calls { get; init; } = [];

    /// How calls ended of which nothing else was seen yet, one for each turn.
    public List<CodexEvidence> Endings { get; init; } = [];

    /// Whether a call was made, an item included, and the turn the first one was made in.
    public bool HasCall { get; set; }

    public string? FirstTurn { get; set; }

    internal bool IsOpen => Calls.Exists(c => c.IsOpen);

    internal IEnumerable<CodexCall> OpenIn(string? turn) => Calls.Where(c => c.IsOpen && c.Turn == turn);

    /// The call a record of <paramref name="turn"/> is about. One known to be of that turn takes it, and then one that
    /// nothing is known against: the last, or the last of no known turn.
    internal CodexCall? Find(string? turn, Func<CodexCall, bool> fits) =>
        (turn is null ? null : Calls.FindLast(c => c.Turn == turn && c.IsAsked && fits(c)) ?? Calls.FindLast(c => c.Turn == turn && fits(c)))
     ?? (Last is { } last && (turn is null || last.Turn is null) && fits(last) ? last : null)
     ?? Calls.FindLast(c => c.Turn is null && fits(c));

    /// An output that came after it does not take the place of a call that still waits for its own.
    CodexCall? Last => Calls.FindLast(c => c.IsAsked) is { IsOpen: true } open ? open : Calls.LastOrDefault();

    /// A new call takes the output and the ending that came before it only when nothing else can tell whose they are: they
    /// name its turn, and its tool can end so.
    internal CodexCall Request(string tool, string? itemType, string? turn) {
        var call = new CodexCall { Tool = tool, ItemType = itemType, Turn = turn };
        if (Calls.FindLast(call.MayHave) is { } earlier) {
            Calls.Remove(earlier);
            call.Early = earlier.Result;
        }

        call.Ended = Endings.FindLast(e => e.Turn is not null && e.Turn == turn && call.Covers(e.ItemType));
        // One that names no turn ended something before this call, and nothing after it.
        Endings.RemoveAll(e => e == call.Ended || e.Turn is null);
        Enter(call);
        return Add(call);
    }

    /// Decides whether a new call names its turn: when it takes an output that came before it, because that one does, and
    /// when the first call with the id was made in another turn.
    internal CodexCall Enter(CodexCall call) {
        if (!HasCall) (HasCall, FirstTurn) = (true, call.Turn);
        call.NamesTurn = call.Early is not null || FirstTurn != call.Turn;
        return call;
    }

    /// The call an output answers, which is one of its own when none is waiting.
    /// <param name="turn">The turn the output names.</param>
    internal CodexCall Output(string? turn, string? current) {
        if (Find(turn, c => c.IsOpen) is { } call) return call;

        var ended = Endings.FindLast(e => turn is null || e.Turn is null || e.Turn == turn);
        Endings.RemoveAll(e => e == ended);
        return Add(new() { Turn = turn ?? ended?.Turn ?? current, NamesTurn = true, ItemType = ended?.ItemType, Ended = ended });
    }

    internal void Hold(CodexEvidence ending) {
        var same = Endings.FindLastIndex(e => e.Turn is null || ending.Turn is null || e.Turn == ending.Turn);
        if (same >= 0) {
            Endings[same] = Endings[same].With(ending);
            return;
        }

        if (Endings.Count == MaxCalls) Endings.RemoveAt(0);
        Endings.Add(ending);
    }

    CodexCall Add(CodexCall call) {
        if (Calls.Count == MaxCalls) Calls.RemoveAt(0);
        Calls.Add(call);
        return call;
    }
}
