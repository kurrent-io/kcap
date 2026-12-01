using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core;
using Capacitor.Remote.Models;

using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// What a group's chat shows, from its linked sessions and its own log.
public class GroupTimelineTests {
    static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    const string HostSession = "h";
    const string CodexSession = "c";

    [Test]
    public async Task The_opening_ends_at_the_host_cutoff() {
        var built = Build(host: [
            Prompt(1, T0.AddSeconds(-60), "fix it"), Text(2, T0.AddSeconds(-59), "done"),
            Prompt(3, T0.AddSeconds(-10), "and this"), Text(4, T0.AddSeconds(-9), "this too"),
        ]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "fix it", "done", "this too" }, CollectionOrdering.Matching);
        await Assert.That(built[2].Key).IsEqualTo("h:4");
        await Assert.That(built[2].Line.Offset).IsGreaterThan(int.MaxValue);
    }

    [Test]
    public async Task The_opening_keeps_the_hosts_history_verbatim() {
        var built = Build(host: [Prompt(1, T0.AddSeconds(-60), "fix it"), Text(2, T0.AddSeconds(-59), "done")]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "fix it", "done" }, CollectionOrdering.Matching);
        await Assert.That(built.Select(l => l.Line.Offset)).IsEquivalentTo(new[] { 1L, 2L }, CollectionOrdering.Matching);
        await Assert.That(built[0].Line.Projection.Envelopes[0].Kind).IsEqualTo(AcpEventKind.UserMessage);
    }

    [Test]
    public async Task Lines_before_a_participants_first_prompt_are_dropped() {
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")],
            codex: CodexTurn());

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex is now the main agent", "go on", "on it" }, CollectionOrdering.Matching);
        var divider = built[0].Line.Projection.Envelopes.Single();
        await Assert.That(divider.Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(divider.ToolKind).IsEqualTo(ChatDisplayKind.MainSwitch);
        await Assert.That(divider.ToolName).IsEqualTo("codex");
    }

    [Test]
    public async Task A_group_prompt_shows_the_posted_text_not_the_native_row() {
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")],
            codex: CodexTurn());

        await Assert.That(Texts(built)).DoesNotContain("<envelope>…go on");
        await Assert.That(Texts(built).Count(t => t == "go on")).IsEqualTo(1);
        var prompt = built.Single(l => l.Key == "entry:2").Line.Projection;
        await Assert.That(prompt.Envelopes.Single().Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(prompt.SubmittedInputs).IsEquivalentTo(new[] { "go on" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_terminal_message_renders_like_a_posted_one() {
        var typed = Message(1, T0.AddSeconds(4), "typed here") with { SourceSessionId = HostSession };
        var built = Build(entries: [typed], host: [Prompt(3, T0.AddSeconds(4), "typed here"), Text(4, T0.AddSeconds(5), "ok")]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "typed here", "ok" }, CollectionOrdering.Matching);
        await Assert.That(built[0].Key).IsEqualTo("entry:1");
    }

    [Test]
    public async Task A_dropped_prompt_is_not_restored() {
        var native = new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: "<envelope>…go on", TimestampIso: T0.AddSeconds(8).ToString("O"));
        var ack = new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "reading", TimestampIso: T0.AddSeconds(8).ToString("O"));
        var prompt = new ProjectedLine(new ChatProjectionResult([native, ack], ["<envelope>…go on"], []) {
            OriginalInput = native, LiteralInputs = ["go on"],
        }, 1);
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")],
            codex: [prompt]);

        var run = built.Single(l => l.Key == "c:1").Line.Projection;
        await Assert.That(run.Envelopes.Select(e => e.Kind)).IsEquivalentTo(new[] { AcpEventKind.AssistantText }, CollectionOrdering.Matching);
        await Assert.That(run.SubmittedInputs).IsEmpty();
        await Assert.That(run.RestoreSubmittedInputs(_ => true).Envelopes.Any(e => e.Kind == AcpEventKind.UserMessage)).IsFalse();
    }

    [Test]
    public async Task Switching_back_continues_the_hosts_session_under_a_new_divider() {
        var built = Build(
            entries: [
                MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"),
                MainChanged(3, T0.AddSeconds(30), "host"), Message(4, T0.AddSeconds(31), "back to you"),
            ],
            host: [
                Prompt(1, T0.AddSeconds(-60), "fix it"), Text(2, T0.AddSeconds(-59), "done"),
                Prompt(5, T0.AddSeconds(31), "<envelope>…back to you"), Text(6, T0.AddSeconds(32), "ok"),
            ],
            codex: CodexTurn());

        var texts = Texts(built);
        await Assert.That(texts).IsEquivalentTo(new[] {
            "fix it", "done", "Codex is now the main agent", "go on", "on it", "Claude is now the main agent", "back to you", "ok",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_run_queued_for_the_old_main_reads_as_a_late_answer() {
        var built = Build(
            entries: [Message(1, T0.AddSeconds(4), "one more"), MainChanged(2, T0.AddSeconds(5), "codex")],
            host: [Prompt(3, T0.AddSeconds(6), "<envelope>…one more"), Text(4, T0.AddSeconds(7), "answered")]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] {
            "one more", "Codex is now the main agent", "Claude answered a message sent before the switch", "answered",
        }, CollectionOrdering.Matching);
        await Assert.That(built[2].Key).IsEqualTo("late:h:3");
    }

    /// The guest's introduction runs before the switch that makes it main; dropping it first means no late-answer note survives it.
    [Test]
    public async Task An_introduced_guest_made_main_shows_nothing_of_its_introduction() {
        var detail = Detail() with { Participants = [Detail().Participants[0], Detail().Participants[1] with { IntroducedSessionId = CodexSession, IntroducedThrough = 2 }] };
        var built = GroupTimeline.Build(new(detail, [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                [HostSession] = [],
                [CodexSession] = [
                    Prompt(1, T0.AddSeconds(3), "<intro>"), Text(2, T0.AddSeconds(4), "understood"),
                    Prompt(3, T0.AddSeconds(8), "<envelope>…go on"), Text(4, T0.AddSeconds(9), "on it"),
                ],
            }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex is now the main agent", "go on", "on it" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_introduction_drops_only_the_session_it_names() {
        var detail = Detail() with {
            Participants = [Detail().Participants[0], Detail().Participants[1] with { IntroducedSessionId = "c0", IntroducedThrough = 2, EarlierSessionIds = ["c0"] }],
        };
        var built = GroupTimeline.Build(new(detail, [MainChanged(1, T0.AddSeconds(5), "codex")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                ["c0"] = [Prompt(1, T0.AddSeconds(3), "<intro>"), Text(2, T0.AddSeconds(4), "understood"), Prompt(3, T0.AddSeconds(6), "<envelope>…a"), Text(4, T0.AddSeconds(7), "in c0")],
                [CodexSession] = [Prompt(1, T0.AddSeconds(8), "<envelope>…b"), Text(2, T0.AddSeconds(9), "in c")],
            }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex is now the main agent", "in c0", "in c" }, CollectionOrdering.Matching);
    }

    /// Whatever the introduction's state and whether the server named its end, neither its prompt (as a session row or as
    /// a terminal message the server recorded from the guest's session) nor its acknowledgement shows; an open one hides the
    /// guest's whole session, and a closed one leaves the guest's first group-dispatched turn and what follows.
    [Test]
    [Arguments(GroupChatStates.Waiting, false, false)]
    [Arguments(GroupChatStates.Running, false, false)]
    [Arguments(GroupChatStates.Held, false, false)]
    [Arguments(GroupChatStates.Settled, true, true)]
    [Arguments(GroupChatStates.Settled, false, true)]
    [Arguments(GroupChatStates.Cancelled, false, true)]
    [Arguments(GroupChatStates.Failed, false, true)]
    [Arguments(GroupChatStates.Unclear, false, true)]
    public async Task A_guests_introduction_never_shows(string state, bool named, bool answerShown) {
        var codex = Detail().Participants[1];
        var detail = Detail() with {
            Participants = [Detail().Participants[0], named ? codex with { IntroducedSessionId = CodexSession, IntroducedThrough = 2 } : codex],
            Turns = [
                new() { TurnId = Guid.NewGuid(), ParticipantId = "codex", Kind = GroupChatTurnKinds.Introduce, MessageId = Guid.Empty, State = state, RequestedAt = T0 },
                new() { TurnId = Guid.NewGuid(), ParticipantId = "codex", Kind = GroupChatTurnKinds.Handoff, MessageId = Guid.NewGuid(),
                    State = GroupChatStates.Waiting, RequestedAt = T0.AddSeconds(6) },
            ],
        };
        var recorded = Message(1, T0.AddSeconds(3), "<intro>") with { SourceSessionId = CodexSession };
        var built = GroupTimeline.Build(new(detail, [recorded, MainChanged(2, T0.AddSeconds(5), "codex"), Message(3, T0.AddSeconds(6), "go on")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                [HostSession] = [],
                [CodexSession] = [
                    Prompt(1, T0.AddSeconds(3), "<intro>"), Text(2, T0.AddSeconds(4), "understood"), Text(3, T0.AddSeconds(5), "still introducing"),
                    Prompt(4, T0.AddSeconds(8), "<envelope>…go on"), Text(5, T0.AddSeconds(9), "on it"),
                ],
            }), Label);

        var expected = answerShown
            ? new[] { "Codex is now the main agent", "go on", "on it" }
            : new[] { "Codex is now the main agent", "go on" };
        await Assert.That(Texts(built)).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// A message typed into a guest's terminal after its first group turn is the person's, and shows.
    [Test]
    public async Task A_terminal_message_after_a_guests_first_turn_shows() {
        var detail = Detail() with {
            Turns = [
                new() { TurnId = Guid.NewGuid(), ParticipantId = "codex", Kind = GroupChatTurnKinds.Introduce, MessageId = Guid.Empty,
                    State = GroupChatStates.Cancelled, RequestedAt = T0 },
                new() { TurnId = Guid.NewGuid(), ParticipantId = "codex", Kind = GroupChatTurnKinds.Main, MessageId = Guid.NewGuid(),
                    State = GroupChatStates.Settled, RequestedAt = T0.AddSeconds(6) },
            ],
        };
        var typed = Message(2, T0.AddSeconds(20), "typed into codex") with { SourceSessionId = CodexSession };
        var built = GroupTimeline.Build(new(detail, [Message(1, T0.AddSeconds(6), "go on"), typed],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = [] }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "go on", "typed into codex" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_run_at_the_switch_instant_belongs_to_the_new_main() {
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(5), "codex")],
            codex: [Prompt(1, T0.AddSeconds(5), "<envelope>…go"), Text(2, T0.AddSeconds(5), "going")]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex is now the main agent", "going" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Runs_at_the_same_instant_order_by_session_id() {
        var built = Build(
            host: [Prompt(3, T0.AddSeconds(10), "<envelope>…a"), Text(4, T0.AddSeconds(10), "from host")],
            codex: [Prompt(1, T0.AddSeconds(10), "<envelope>…b"), Text(2, T0.AddSeconds(10), "from codex")]);

        await Assert.That(built.Select(l => l.Key).Where(k => !k.StartsWith("late:", StringComparison.Ordinal)))
            .IsEquivalentTo(new[] { "c:2", "h:4" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_run_in_a_participants_earlier_session_is_that_participants() {
        var detail = Detail() with { Participants = [Detail().Participants[0], Detail().Participants[1] with { EarlierSessionIds = ["c0"] }] };
        var built = GroupTimeline.Build(new(detail, [MainChanged(1, T0.AddSeconds(5), "codex"), MainChanged(2, T0.AddSeconds(20), "host")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                ["c0"] = [
                    Prompt(1, T0.AddSeconds(6), "<envelope>…go"), Text(2, T0.AddSeconds(7), "earlier session"),
                    Prompt(3, T0.AddSeconds(25), "<envelope>…more"), Text(4, T0.AddSeconds(26), "after the switch back"),
                ],
            }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] {
            "Codex is now the main agent", "earlier session", "Claude is now the main agent",
            "Codex answered a message sent before the switch", "after the switch back",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_join_reads_as_one_line() {
        var built = Build(entries: [Joined(1, T0.AddSeconds(3), "codex"), MainChanged(2, T0.AddSeconds(3), "codex")]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex joined", "Codex is now the main agent" }, CollectionOrdering.Matching);
        await Assert.That(built[0].Line.Projection.Envelopes.Single().Kind).IsEqualTo(AcpEventKind.SystemNote);
    }

    [Test]
    public async Task Offsets_rise_in_delivery_order() {
        var built = Build(
            entries: [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"), MainChanged(3, T0.AddSeconds(6), "host")],
            host: [Prompt(1, T0.AddSeconds(-60), "fix it"), Text(2, T0.AddSeconds(-59), "done")],
            codex: CodexTurn());

        var timed = built.Skip(2).Select(l => l.Line.Offset).ToList();
        for (var i = 1; i < timed.Count; i++) await Assert.That(timed[i]).IsGreaterThan(timed[i - 1]);
        await Assert.That(timed[0]).IsGreaterThan(int.MaxValue);
    }

    [Test]
    public async Task Keys_are_stable_across_rebuilds() {
        IReadOnlyList<GroupChatEntryDto> entries = [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")];
        var first = Build(entries: entries, codex: CodexTurn());
        var second = Build(entries: entries, codex: [.. CodexTurn(), Text(3, T0.AddSeconds(10), "and done")]);

        await Assert.That(second.Take(first.Count).Select(l => l.Key)).IsEquivalentTo(first.Select(l => l.Key), CollectionOrdering.Matching);
        await Assert.That(second.Take(first.Count).Select(l => l.Line.Offset)).IsEquivalentTo(first.Select(l => l.Line.Offset), CollectionOrdering.Matching);
        await Assert.That(second[^1].Key).IsEqualTo("c:3");
    }

    [Test]
    public async Task A_failed_turn_shows_its_reason_under_its_agent() {
        var turnId = Guid.NewGuid();
        var detail = Detail() with {
            Turns = [new() {
                TurnId = turnId, ParticipantId = "codex", Kind = GroupChatTurnKinds.Main, MessageId = Guid.NewGuid(),
                State = GroupChatStates.Failed, Reason = GroupChatTurnFailureCodes.TurnFailed, RequestedAt = T0,
            }],
        };
        var failed = new GroupChatEntryDto {
            Cursor = "3", Kind = GroupChatEntryKinds.TurnFailed, At = T0.AddSeconds(10), TurnId = turnId, Text = "usage limit reached",
        };
        var built = GroupTimeline.Build(new(detail, [Message(2, T0.AddSeconds(6), "go on"), failed],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = [] }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "go on", "Codex couldn't finish: usage limit reached" }, CollectionOrdering.Matching);
        await Assert.That(built[1].Key).IsEqualTo("entry:3");
        await Assert.That(built[1].Line.Projection.Envelopes.Single().Kind).IsEqualTo(AcpEventKind.SystemNote);
    }

    [Test]
    public async Task Segments_follow_main_changes() {
        var segments = GroupTimeline.Segments(Detail(),
            [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"), MainChanged(3, T0.AddSeconds(30), "host")]);

        await Assert.That(segments).IsEquivalentTo(new[] {
            new GroupSegment("host", HostSession, "claude", null),
            new GroupSegment("codex", CodexSession, "codex", T0.AddSeconds(5)),
            new GroupSegment("host", HostSession, "claude", T0.AddSeconds(30)),
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_deleted_host_session_has_no_opening() {
        var detail = Detail() with { HostSessionId = null, HostCutoffEventNumber = null };
        var built = GroupTimeline.Build(new(detail, [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [CodexSession] = CodexTurn() }), Label);

        await Assert.That(GroupTimeline.Segments(detail, [])[0].SessionId).IsNull();
        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex is now the main agent", "go on", "on it" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Feed_offsets_bump_past_their_neighbour() {
        var at = T0;
        var timed = at.ToUnixTimeMilliseconds() * 1024;

        await Assert.That(GroupFeedOffsets.After(5, at)).IsEqualTo(timed);
        await Assert.That(GroupFeedOffsets.After(timed, at)).IsEqualTo(timed + 1);
        await Assert.That(GroupFeedOffsets.Before(timed + 10, at)).IsEqualTo(timed);
        await Assert.That(GroupFeedOffsets.Before(timed, at)).IsEqualTo(timed - 1);
    }

    static IReadOnlyList<ProjectedLine> CodexTurn() => [
        Text(0, T0.AddSeconds(7), "INJECTED fix it"),
        Prompt(1, T0.AddSeconds(8), "<envelope>…go on"),
        Text(2, T0.AddSeconds(9), "on it"),
    ];

    static IReadOnlyList<TimelineLine> Build(
            IReadOnlyList<GroupChatEntryDto>? entries = null, IReadOnlyList<ProjectedLine>? host = null,
            IReadOnlyList<ProjectedLine>? codex = null) =>
        GroupTimeline.Build(new(Detail(), entries ?? [], new Dictionary<string, IReadOnlyList<ProjectedLine>> {
            [HostSession] = host ?? [],
            [CodexSession] = codex ?? [],
        }), Label);

    static string Label(string vendor) => vendor switch { "claude" => "Claude", "codex" => "Codex", _ => vendor };

    static List<string> Texts(IReadOnlyList<TimelineLine> built) =>
        [.. built.Select(l => l.Line.Projection.Envelopes[0].Text ?? "")];

    static ProjectedLine Line(long offset, DateTimeOffset at, string kind, string text) =>
        new(new ChatProjectionResult([new AcpEventEnvelope(Kind: kind, Text: text, TimestampIso: at.ToString("O"))],
            kind == AcpEventKind.UserMessage ? [text] : [], []), offset);

    static ProjectedLine Prompt(long offset, DateTimeOffset at, string text) => Line(offset, at, AcpEventKind.UserMessage, text);

    static ProjectedLine Text(long offset, DateTimeOffset at, string text) => Line(offset, at, AcpEventKind.AssistantText, text);

    static GroupChatDetailDto Detail() => new() {
        GroupId = "g1", HostSessionId = HostSession, HostCutoffEventNumber = 2, State = GroupChatStates.Open,
        MainParticipantId = "host", DaemonName = "mac", CreatedAt = T0, Turns = [],
        Participants = [
            new() { ParticipantId = "host", Vendor = "claude", Model = "", IsHost = true, State = "live", SessionId = HostSession },
            new() { ParticipantId = "codex", Vendor = "codex", Model = "", State = "live", SessionId = CodexSession },
        ],
    };

    static GroupChatEntryDto Message(long cursor, DateTimeOffset at, string text) => new() {
        Cursor = cursor.ToString(System.Globalization.CultureInfo.InvariantCulture), Kind = GroupChatEntryKinds.Message, At = at, Text = text,
        Author = new() { Kind = "user", Id = "u1", Display = "Roman" }, MessageId = Guid.NewGuid(),
    };

    static GroupChatEntryDto MainChanged(long cursor, DateTimeOffset at, string participantId) => Note(cursor, at, GroupChatEntryKinds.MainChanged, participantId);

    static GroupChatEntryDto Joined(long cursor, DateTimeOffset at, string participantId) => Note(cursor, at, GroupChatEntryKinds.ParticipantJoined, participantId);

    static GroupChatEntryDto Note(long cursor, DateTimeOffset at, string kind, string participantId) => new() {
        Cursor = cursor.ToString(System.Globalization.CultureInfo.InvariantCulture), Kind = kind, At = at, ParticipantId = participantId,
    };
}
