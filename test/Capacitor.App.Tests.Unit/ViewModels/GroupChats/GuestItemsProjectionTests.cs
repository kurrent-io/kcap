using Avalonia.Collections;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core;
using Capacitor.Remote.Models;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// A question to a guest and the guest's answer are the group's own items: the ask reads as the user's message to that
/// guest, the answer as the guest's under its own name, and the guest's working rows never show.
public class GuestItemsProjectionTests {
    static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    const string HostSession = "h";
    const string CodexSession = "c";
    static readonly Guid AskId = Guid.NewGuid();
    static readonly Guid AskTurn = Guid.NewGuid();

    [Test]
    public async Task An_ask_and_its_answer_become_their_own_lines_with_the_author() {
        var built = Build([Ask(1, T0.AddSeconds(10), "is this right?"), Answer(2, T0.AddSeconds(20), "No: the loop is off by one.")],
            enforcesReadOnly: vendor => vendor == "codex");

        var ask = built.Single(l => l.Key == "entry:1").Line.Projection;
        await Assert.That(ask.Envelopes.Single().Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(ask.Envelopes.Single().ToolKind).IsEqualTo(ChatDisplayKind.GuestAsk);
        await Assert.That(ask.Envelopes.Single().ToolResult).IsEqualTo("Codex");
        await Assert.That(ask.SubmittedInputs).IsEquivalentTo(new[] { "is this right?" });
        var answer = built.Single(l => l.Key == "entry:2").Line.Projection.Envelopes.Single();
        await Assert.That(answer.Kind).IsEqualTo(AcpEventKind.AssistantText);
        await Assert.That(answer.ToolKind).IsEqualTo(ChatDisplayKind.GuestAnswer);
        await Assert.That(answer.ToolResult).IsEqualTo("Codex");
        await Assert.That(answer.ToolName).IsEqualTo("codex");
        await Assert.That(answer.ToolCallId).IsEqualTo(AskTurn.ToString());
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true, GuestAnswerItem.Enforced)]
    [Arguments(false, null)]
    public Task The_chat_shows_an_ask_to_its_guest_and_the_answer_under_the_guests_name(bool enforced, string? tag) => RunOnUiAsync(async () => {
        await using var h = new ChatPromptHarness("claude");
        await h.ReadyAsync();
        foreach (var line in Build([Ask(1, T0.AddSeconds(10), "is this right?"), Answer(2, T0.AddSeconds(20), "No.")],
                     enforcesReadOnly: _ => enforced))
            h.Feed.Enqueue(line.Line.Projection);
        await h.TickAsync();

        var ask = h.Chat.Items.OfType<GuestAskItem>().Single();
        await Assert.That(ask.Text).IsEqualTo("is this right?");
        await Assert.That(ask.RecipientDisplay).IsEqualTo("Codex");
        await Assert.That(ask.RecipientLabel).IsEqualTo("to Codex");
        var answer = h.Chat.Items.OfType<GuestAnswerItem>().Single();
        await Assert.That(answer.Text).IsEqualTo("No.");
        await Assert.That(answer.AuthorDisplay).IsEqualTo("Codex");
        await Assert.That(answer.Vendor).IsEqualTo("codex");
        await Assert.That(answer.TurnId).IsEqualTo(AskTurn);
        await Assert.That(answer.ReadOnlyTag).IsEqualTo(tag);
        await Assert.That(h.Chat.Items.OfType<UserTurnItem>()).IsEmpty();
        await Assert.That(h.Chat.Items.OfType<AssistantTextItem>()).IsEmpty();
    });

    /// The main took the next message while the guest worked: the answer still reads right under its question.
    [Test]
    public async Task An_answer_sits_right_after_the_ask_it_answers() {
        var built = Build(
            [Ask(1, T0.AddSeconds(10), "is this right?"), Message(2, T0.AddSeconds(11), "keep going"), Answer(3, T0.AddSeconds(30), "No.")],
            host: [Prompt(5, T0.AddSeconds(12), "<envelope>…keep going"), Text(6, T0.AddSeconds(13), "going")]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "is this right?", "No.", "keep going", "going" }, CollectionOrdering.Matching);
    }

    /// Only the answer speaks for the guest: what it read and wrote while answering stays in its own session.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_guests_working_rows_for_an_ask_never_show(bool promptQuotesTheQuestion) {
        var built = Build([Ask(1, T0.AddSeconds(10), "is this right?"), Answer(2, T0.AddSeconds(30), "No.")],
            codex: [
                Prompt(1, T0.AddSeconds(11), promptQuotesTheQuestion ? "<note>…Roman's question:\nis this right?" : "<note>…"),
                Text(2, T0.AddSeconds(12), "reading the loop"), Text(3, T0.AddSeconds(13), "it is off by one"),
            ]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "is this right?", "No." }, CollectionOrdering.Matching);
    }

    /// Once the ask settles the group's detail no longer lists its turn: its entry still marks the guest's run as the ask's,
    /// so the answer stays the only thing shown for it, right under the question.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_settled_asks_run_stays_hidden_behind_its_answer(bool promptQuotesTheQuestion) {
        var built = GroupTimeline.Build(new(Detail(),
            [Ask(1, T0.AddSeconds(10), "is this right?"), Message(2, T0.AddSeconds(11), "keep going"), Answer(3, T0.AddSeconds(30), "No.")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                [HostSession] = [Prompt(5, T0.AddSeconds(12), "<envelope>…keep going"), Text(6, T0.AddSeconds(13), "going")],
                [CodexSession] = [
                    Prompt(1, T0.AddSeconds(11), promptQuotesTheQuestion ? "<note>…Roman's question:\nis this right?" : "<note>…"),
                    Text(2, T0.AddSeconds(12), "reading the loop"), Text(3, T0.AddSeconds(34), "No, and I posted that in kcap."),
                ],
            }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "is this right?", "No.", "keep going", "going" }, CollectionOrdering.Matching);
    }

    /// The guest's main-turn work still shows: only an ask's rows are its own.
    [Test]
    public async Task A_guests_main_turn_still_shows() {
        var message = Message(3, T0.AddSeconds(40), "now you take it");
        var detail = Detail() with {
            Turns = [AskTurnDto(), new() {
                TurnId = Guid.NewGuid(), ParticipantId = "codex", Kind = GroupChatTurnKinds.Main, MessageId = message.MessageId!.Value,
                State = GroupChatStates.Settled, RequestedAt = T0.AddSeconds(40),
            }],
        };
        var built = GroupTimeline.Build(new(detail,
            [Ask(1, T0.AddSeconds(10), "is this right?"), MainChanged(2, T0.AddSeconds(39), "codex"), message],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                [HostSession] = [],
                [CodexSession] = [
                    Prompt(1, T0.AddSeconds(11), "<note>…is this right?"), Text(2, T0.AddSeconds(12), "hidden work"),
                    Prompt(3, T0.AddSeconds(41), "<note>…now you take it"), Text(4, T0.AddSeconds(42), "on it"),
                ],
            }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "is this right?", "Codex is now the main agent", "now you take it", "on it" },
            CollectionOrdering.Matching);
    }

    /// Two sessions streaming at once: each rebuild keeps what the chat already shows as its prefix, so every line appends.
    [Test]
    public async Task Two_sessions_streaming_at_once_only_append() {
        ProjectedLine[] host = [Prompt(5, T0.AddSeconds(10), "<envelope>…a"), Text(6, T0.AddSeconds(11), "host 1"),
            Text(7, T0.AddSeconds(13), "host 2"), Text(8, T0.AddSeconds(15), "host 3")];
        ProjectedLine[] codex = [Prompt(1, T0.AddSeconds(12), "<envelope>…b"), Text(2, T0.AddSeconds(14), "codex 1"),
            Text(3, T0.AddSeconds(16), "codex 2")];
        var arrivals = host.Select(l => (Host: true, Line: l)).Concat(codex.Select(l => (Host: false, Line: l)))
            .OrderBy(a => a.Line.Projection.Envelopes[0].TimestampIso, StringComparer.Ordinal).ToList();

        List<string>? previous = null;
        for (var n = 1; n <= arrivals.Count; n++) {
            var seen = arrivals.Take(n).ToList();
            var built = GroupTimeline.Build(new(Detail(), [], new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                [HostSession] = [.. seen.Where(a => a.Host).Select(a => a.Line)],
                [CodexSession] = [.. seen.Where(a => !a.Host).Select(a => a.Line)],
            }), Label).Select(l => l.Key).ToList();
            if (previous is not null) await Assert.That(built.Take(previous.Count)).IsEquivalentTo(previous, CollectionOrdering.Matching);
            previous = built;
        }
        await Assert.That(previous!.Where(k => !k.StartsWith("author:", StringComparison.Ordinal) && !k.StartsWith("late:", StringComparison.Ordinal)))
            .IsEquivalentTo(new[] { "h:6", "h:7", "c:2", "h:8", "c:3" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Find_counts_matches_in_an_ask_and_an_answer() {
        var items = new AvaloniaList<ChatItemViewModel>([
            new GuestAskItem("is the loop right?", null, "Codex", "codex", null),
            new GuestAnswerItem(AskTurn, "the loop is off by one", "Codex", "codex", false, null),
        ]);
        var find = new ChatFindViewModel(items) { Query = "loop" };
        find.Open(0);

        await Assert.That(find.MatchCount).IsEqualTo(2);
    }

    static IReadOnlyList<TimelineLine> Build(IReadOnlyList<GroupChatEntryDto> entries, IReadOnlyList<ProjectedLine>? host = null,
            IReadOnlyList<ProjectedLine>? codex = null, Func<string, bool>? enforcesReadOnly = null) =>
        GroupTimeline.Build(new(Detail() with { Turns = [AskTurnDto()] }, entries, new Dictionary<string, IReadOnlyList<ProjectedLine>> {
            [HostSession] = host ?? [],
            [CodexSession] = codex ?? [],
        }), Label, enforcesReadOnly: enforcesReadOnly);

    static GroupChatTurnDto AskTurnDto() => new() {
        TurnId = AskTurn, ParticipantId = "codex", Kind = GroupChatTurnKinds.Ask, MessageId = AskId,
        State = GroupChatStates.Settled, RequestedAt = T0.AddSeconds(10),
    };

    static string Label(string vendor) => vendor switch { "claude" => "Claude", "codex" => "Codex", _ => vendor };

    static List<string> Texts(IReadOnlyList<TimelineLine> built) =>
        [.. built.Select(l => l.Line.Projection.Envelopes[0]).Where(e => e.ToolKind != ChatDisplayKind.ReplyAuthor).Select(e => e.Text ?? "")];

    static ProjectedLine Line(long offset, DateTimeOffset at, string kind, string text) =>
        new(new ChatProjectionResult([new AcpEventEnvelope(Kind: kind, Text: text, TimestampIso: at.ToString("O"))],
            kind == AcpEventKind.UserMessage ? [text] : [], []), offset);

    static ProjectedLine Prompt(long offset, DateTimeOffset at, string text) => Line(offset, at, AcpEventKind.UserMessage, text);

    static ProjectedLine Text(long offset, DateTimeOffset at, string text) => Line(offset, at, AcpEventKind.AssistantText, text);

    static GroupChatDetailDto Detail() => new() {
        GroupId = "g1", HostSessionId = HostSession, HostCutoffEventNumber = 2, State = GroupChatStates.Open,
        MainParticipantId = "host", DaemonName = "mac", CreatedAt = T0, Turns = [],
        Participants = [
            new() { ParticipantId = "host", Vendor = "claude", Model = "", IsHost = true, IsMain = true, State = "live", SessionId = HostSession },
            new() { ParticipantId = "codex", Vendor = "codex", Model = "", State = "live", SessionId = CodexSession },
        ],
    };

    static string Cursor(long cursor) => cursor.ToString(System.Globalization.CultureInfo.InvariantCulture);

    static GroupChatEntryDto Message(long cursor, DateTimeOffset at, string text) => new() {
        Cursor = Cursor(cursor), Kind = GroupChatEntryKinds.Message, At = at, Text = text,
        Author = new() { Kind = "user", Id = "u1", Display = "Roman" }, MessageId = Guid.NewGuid(),
    };

    static GroupChatEntryDto Ask(long cursor, DateTimeOffset at, string text) =>
        Message(cursor, at, text) with { MessageId = AskId, RecipientParticipantId = "codex", TurnId = AskTurn };

    static GroupChatEntryDto Answer(long cursor, DateTimeOffset at, string text) => new() {
        Cursor = Cursor(cursor), Kind = GroupChatEntryKinds.Message, At = at, Text = text, MessageId = Guid.NewGuid(),
        Author = new() { Kind = "agent", Id = "codex", Display = "Codex", Vendor = "codex" }, ParticipantId = "codex", AnswersTurnId = AskTurn,
    };

    static GroupChatEntryDto MainChanged(long cursor, DateTimeOffset at, string participantId) => new() {
        Cursor = Cursor(cursor), Kind = GroupChatEntryKinds.MainChanged, At = at, ParticipantId = participantId,
    };
}
