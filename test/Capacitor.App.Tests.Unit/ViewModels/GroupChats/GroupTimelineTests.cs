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
        await Assert.That(built[^1].Key).IsEqualTo("h:4");
        await Assert.That(built[^1].Line.Offset).IsGreaterThan(int.MaxValue);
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
        await Assert.That(built.Skip(2).Take(2).Select(l => l.Key)).IsEquivalentTo(new[] { "author:h:3", "late:h:3" }, CollectionOrdering.Matching);
    }

    /// The guest is made main and handed "go on". The server's boundary hides its introduction however that ended: through
    /// names the last introduction row, and an unnamed one hides the whole introduced session until the server bounds it.
    /// An introduction cancelled before delivery leaves no rows; the server bounds it just before the hand-off's row.
    [Test]
    [Arguments("answered", true, 2L, true)]
    [Arguments("failed, bounded by the hand-off", true, 2L, true)]
    [Arguments("unclear, bounded by the hand-off", true, 2L, true)]
    [Arguments("failed or unclear, not yet bounded", true, null, false)]
    [Arguments("cancelled before delivery, bounded by the hand-off", false, 0L, true)]
    [Arguments("cancelled before delivery, not yet bounded", false, null, false)]
    public async Task A_guests_introduction_is_hidden_by_the_servers_boundary(string ending, bool delivered, long? through, bool workShown) {
        var detail = Detail() with {
            Participants = [Detail().Participants[0], Detail().Participants[1] with { IntroducedSessionId = CodexSession, IntroducedThrough = through }],
        };
        IReadOnlyList<ProjectedLine> rows = delivered
            ? [Prompt(1, T0.AddSeconds(3), "<intro>"), Text(2, T0.AddSeconds(4), "understood"), Prompt(3, T0.AddSeconds(8), "<envelope>…go on"), Text(4, T0.AddSeconds(9), "on it")]
            : [Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it")];
        var built = GroupTimeline.Build(new(detail, [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = rows }), Label);

        var expected = workShown
            ? new[] { "Codex is now the main agent", "go on", "on it" }
            : new[] { "Codex is now the main agent", "go on" };
        await Assert.That(Texts(built)).IsEquivalentTo(expected, CollectionOrdering.Matching);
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

    /// A relaunched guest's unbounded introduction hides only the session it names, and its terminal messages only there.
    [Test]
    [Arguments("c0", new[] { "Codex is now the main agent", "typed into c", "in c" })]
    [Arguments(CodexSession, new[] { "Codex is now the main agent", "typed into c0", "in c0" })]
    public async Task An_unbounded_introduction_hides_only_the_session_it_names(string introduced, string[] expected) {
        var detail = Detail() with {
            Participants = [Detail().Participants[0], Detail().Participants[1] with { IntroducedSessionId = introduced, EarlierSessionIds = ["c0"] }],
        };
        var built = GroupTimeline.Build(new(detail, [
                MainChanged(1, T0.AddSeconds(5), "codex"),
                Message(2, T0.AddSeconds(6), "typed into c0") with { SourceSessionId = "c0" },
                Message(3, T0.AddSeconds(8), "typed into c") with { SourceSessionId = CodexSession },
            ],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                ["c0"] = [Prompt(1, T0.AddSeconds(6), "typed into c0"), Text(2, T0.AddSeconds(7), "in c0")],
                [CodexSession] = [Prompt(1, T0.AddSeconds(8), "typed into c"), Text(2, T0.AddSeconds(9), "in c")],
            }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// A message the server recorded from the introduced session waits for the boundary: the server records nothing of the
    /// introduction once it is bounded, so after that it is the person's own.
    [Test]
    [Arguments(null, false)]
    [Arguments(2L, true)]
    public async Task A_terminal_message_from_the_introduced_session_shows_once_bounded(long? through, bool shown) {
        var detail = Detail() with {
            Participants = [Detail().Participants[0], Detail().Participants[1] with { IntroducedSessionId = CodexSession, IntroducedThrough = through }],
        };
        var typed = Message(2, T0.AddSeconds(20), "typed into codex") with { SourceSessionId = CodexSession };
        var built = GroupTimeline.Build(new(detail, [Message(1, T0.AddSeconds(6), "go on"), typed],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = [] }), Label);

        var expected = shown ? new[] { "go on", "typed into codex" } : new[] { "go on" };
        await Assert.That(Texts(built)).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// The agent's clock runs behind the server's: its answer still follows the message it answers, linked by the
    /// message's turn or by the session it was typed into, not by the two clocks.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_answer_follows_its_message_when_the_agents_clock_is_behind(bool byTurn) {
        var message = Message(2, T0.AddSeconds(10), "go on");
        if (!byTurn) message = message with { SourceSessionId = CodexSession };
        var detail = Detail() with {
            Turns = byTurn ? [new() {
                TurnId = Guid.NewGuid(), ParticipantId = "codex", Kind = GroupChatTurnKinds.Main, MessageId = message.MessageId!.Value,
                State = GroupChatStates.Settled, RequestedAt = T0.AddSeconds(10),
            }] : [],
        };
        var built = GroupTimeline.Build(new(detail, [MainChanged(1, T0.AddSeconds(5), "codex"), message],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                [HostSession] = [],
                [CodexSession] = [Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it")],
            }), Label);

        await Assert.That(Shown(built)).IsEquivalentTo(new[] { "Codex is now the main agent", "go on", "Codex", "on it" }, CollectionOrdering.Matching);
    }

    /// A guest answered asks from its session, then became main there: its main turn's reply stays once the turn settles
    /// and leaves the detail, though an ask to it was posted within the clock skew of that turn.
    [Test]
    [Arguments("codex", true)]
    [Arguments("codex", false)]
    [Arguments("host", true)]
    [Arguments("host", false)]
    public async Task A_main_turn_in_a_session_that_answered_asks_stays_once_settled(string main, bool turnListed) {
        var session = main == "codex" ? CodexSession : HostSession;
        var askTurn = Guid.NewGuid();
        var ask = Message(2, T0.AddSeconds(10), "review it") with { RecipientParticipantId = main, TurnId = askTurn };
        var answer = Message(3, T0.AddSeconds(15), "findings") with { AnswersTurnId = askTurn, ParticipantId = main, SourceSessionId = session };
        var handed = Message(5, T0.AddSeconds(40), "fix your findings and commit");
        var detail = Detail() with {
            Participants = [Detail().Participants[0], Detail().Participants[1] with { IntroducedSessionId = CodexSession, IntroducedThrough = 2 }],
            Turns = turnListed ? [new() {
                TurnId = Guid.NewGuid(), ParticipantId = main, Kind = main == "codex" ? GroupChatTurnKinds.Handoff : GroupChatTurnKinds.Main,
                MessageId = handed.MessageId!.Value, State = GroupChatStates.Running, RequestedAt = handed.At,
            }] : [],
        };
        var entries = main == "codex"
            ? new[] { ask, answer, MainChanged(4, T0.AddSeconds(30), "codex"), handed }
            : [MainChanged(1, T0.AddSeconds(5), "codex"), ask, answer, MainChanged(4, T0.AddSeconds(30), "host"), handed];
        var rows = new[] {
            Prompt(3, T0.AddSeconds(11), "<ask>…review it"), Text(4, T0.AddSeconds(14), "posted"),
            Prompt(5, T0.AddSeconds(42), "<handoff>…fix your findings and commit"), Text(6, T0.AddSeconds(50), "Fixed and committed"),
        };
        var built = GroupTimeline.Build(new(detail, entries, new Dictionary<string, IReadOnlyList<ProjectedLine>> {
            [HostSession] = session == HostSession ? rows : [],
            [CodexSession] = session == CodexSession ? [Prompt(1, T0.AddSeconds(1), "<intro>"), Text(2, T0.AddSeconds(2), "understood"), .. rows] : [],
        }), Label);

        await Assert.That(Texts(built)).Contains("Fixed and committed");
        await Assert.That(Texts(built)).DoesNotContain("posted");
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

        await Assert.That(built.Where(l => !IsAuthor(l)).Select(l => l.Key).Where(k => !k.StartsWith("late:", StringComparison.Ordinal)))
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
    public async Task A_run_opens_with_its_authors_header() {
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on")],
            codex: CodexTurn());

        var keys = built.Select(l => l.Key).ToList();
        await Assert.That(keys.IndexOf("author:c:1")).IsEqualTo(keys.IndexOf("c:2") - 1);
        var envelope = built.Single(l => l.Key == "author:c:1").Line.Projection.Envelopes.Single();
        await Assert.That(envelope.Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(envelope.ToolKind).IsEqualTo(ChatDisplayKind.ReplyAuthor);
        await Assert.That(envelope.ToolName).IsEqualTo("codex");
        await Assert.That(envelope.Text).IsEqualTo("Codex");
    }

    [Test]
    public async Task A_run_right_after_the_same_agents_run_repeats_no_header() {
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(5), "codex")],
            codex: [Prompt(1, T0.AddSeconds(8), "<envelope>…a"), Text(2, T0.AddSeconds(9), "first"),
                Prompt(3, T0.AddSeconds(10), "<envelope>…b"), Text(4, T0.AddSeconds(11), "second")]);

        await Assert.That(Shown(built)).IsEquivalentTo(new[] {
            "Codex is now the main agent", "Codex", "first", "second",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_message_between_runs_brings_the_header_back() {
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(10), "and b")],
            codex: [Prompt(1, T0.AddSeconds(8), "<envelope>…a"), Text(2, T0.AddSeconds(9), "first"),
                Prompt(3, T0.AddSeconds(10), "<envelope>…and b"), Text(4, T0.AddSeconds(11), "second")]);

        await Assert.That(Shown(built)).IsEquivalentTo(new[] {
            "Codex is now the main agent", "Codex", "first", "and b", "Codex", "second",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Another_agents_run_shows_its_own_author() {
        var built = Build(
            host: [Prompt(3, T0.AddSeconds(10), "<envelope>…a"), Text(4, T0.AddSeconds(11), "from host")],
            codex: [Prompt(1, T0.AddSeconds(12), "<envelope>…b"), Text(2, T0.AddSeconds(13), "from codex")]);

        await Assert.That(Shown(built)).IsEquivalentTo(new[] {
            "Claude", "from host", "Codex", "Codex answered a message sent before the switch", "from codex",
        }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(GroupChatEntryKinds.ParticipantJoined, "Codex joined")]
    [Arguments(GroupChatEntryKinds.ParticipantLeft, "Codex left")]
    public async Task Joined_and_left_entries_read_as_notes(string kind, string expected) {
        var built = Build(entries: [Note(1, T0.AddSeconds(3), kind, "codex"), Note(2, T0.AddSeconds(4), kind, "host")]);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { expected }, CollectionOrdering.Matching);
        await Assert.That(built[0].Line.Projection.Envelopes.Single().Kind).IsEqualTo(AcpEventKind.SystemNote);
    }

    /// A host leaves only once another agent is main, which is how continuing the work with another agent ends.
    [Test]
    public async Task The_hosts_leave_reads_as_the_main_continuing_the_work() {
        var built = Build(entries: [Note(1, T0.AddSeconds(3), GroupChatEntryKinds.ParticipantLeft, "host")], main: "codex");

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex continued the work · Claude left" }, CollectionOrdering.Matching);
    }

    /// The line names the agent that was main when the host left; a later switch does not rename it.
    [Test]
    public async Task The_hosts_leave_names_the_main_as_of_the_leave() {
        var built = Build(entries: [MainChanged(1, T0.AddSeconds(2), "codex"), Note(2, T0.AddSeconds(3), GroupChatEntryKinds.ParticipantLeft, "host")],
            main: "other");

        await Assert.That(Texts(built)).Contains("Codex continued the work · Claude left");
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
    public async Task A_turn_that_could_not_be_resumed_reads_as_its_copy_not_the_servers_detail() {
        var turnId = Guid.NewGuid();
        var detail = Detail() with {
            Turns = [new() {
                TurnId = turnId, ParticipantId = "codex", Kind = GroupChatTurnKinds.Main, MessageId = Guid.NewGuid(),
                State = GroupChatStates.Failed, Reason = GroupChatTurnFailureCodes.HostNotResumable, RequestedAt = T0,
            }],
        };
        var failed = new GroupChatEntryDto {
            Cursor = "3", Kind = GroupChatEntryKinds.TurnFailed, At = T0.AddSeconds(10), TurnId = turnId, Text = "resume refused by the daemon",
        };
        var built = GroupTimeline.Build(new(detail, [failed],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = [] }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { "Codex couldn't be resumed with the conversation's tools, so it kept its own session. Send again to use it as it is." }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(GroupChatTurnFailureCodes.AgentStopped, "Codex stopped before answering")]
    [Arguments(GroupChatTurnFailureCodes.GroupClosed, "The conversation closed before Codex answered")]
    [Arguments(GroupChatTurnFailureCodes.MessageTooLargeForTransport, "Your message is too large to send to Codex. Shorten it and try again.")]
    public async Task A_failure_entry_that_is_a_bare_code_reads_as_its_copy(string code, string expected) {
        var turnId = Guid.NewGuid();
        var detail = Detail() with {
            Turns = [new() {
                TurnId = turnId, ParticipantId = "codex", Kind = GroupChatTurnKinds.Main, MessageId = Guid.NewGuid(),
                State = GroupChatStates.Failed, Reason = code, RequestedAt = T0,
            }],
        };
        var failed = new GroupChatEntryDto {
            Cursor = "3", Kind = GroupChatEntryKinds.TurnFailed, At = T0.AddSeconds(10), TurnId = turnId, Text = code,
        };
        var built = GroupTimeline.Build(new(detail, [failed],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = [] }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { expected }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(GroupChatTurnFailureCodes.AgentStopped, "the agent stopped before it answered", "Codex stopped before answering")]
    [Arguments(GroupChatTurnFailureCodes.GroupClosed, "the conversation closed", "The conversation closed before Codex answered")]
    [Arguments(GroupChatTurnFailureCodes.TurnFailed, "usage limit reached", "Codex couldn't finish: usage limit reached")]
    [Arguments(GroupChatTurnFailureCodes.LaunchFailed, "codex: command not found", "Codex couldn't start: codex: command not found")]
    [Arguments("some_future_code", "a sentence the server wrote", "Codex couldn't finish")]
    public async Task A_failure_entry_with_a_code_reads_as_the_codes_copy(string code, string text, string expected) {
        var turnId = Guid.NewGuid();
        var failed = new GroupChatEntryDto {
            Cursor = "3", Kind = GroupChatEntryKinds.TurnFailed, At = T0.AddSeconds(10), TurnId = turnId, Text = text, Code = code,
            ParticipantId = "codex", SourceSessionId = CodexSession,
        };
        var built = GroupTimeline.Build(new(Detail(), [failed],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = [] }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { expected }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(true, "codex: command not found", "Codex couldn't start: codex: command not found")]
    [Arguments(true, GroupChatTurnFailureCodes.LaunchFailed, "Codex couldn't start")]
    [Arguments(false, "codex: command not found", "An agent couldn't start: codex: command not found")]
    public async Task A_launch_failure_with_no_source_session_reads_as_a_failed_start(bool turnListed, string text, string expected) {
        var turnId = Guid.NewGuid();
        var detail = Detail() with {
            Turns = turnListed ? [new() {
                TurnId = turnId, ParticipantId = "codex", Kind = GroupChatTurnKinds.Main, MessageId = Guid.NewGuid(),
                State = GroupChatStates.Failed, Reason = GroupChatTurnFailureCodes.LaunchFailed, RequestedAt = T0,
            }] : [],
        };
        var failed = new GroupChatEntryDto {
            Cursor = "3", Kind = GroupChatEntryKinds.TurnFailed, At = T0.AddSeconds(10), TurnId = turnId, Text = text,
        };
        var built = GroupTimeline.Build(new(detail, [failed],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> { [HostSession] = [], [CodexSession] = [] }), Label);

        await Assert.That(Texts(built)).IsEquivalentTo(new[] { expected }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_participant_goes_by_the_name_the_group_gives_it() {
        var detail = Detail() with {
            Participants = [.. Detail().Participants,
                new() { ParticipantId = "claude2", Vendor = "claude", Model = "", State = "live", SessionId = "s-claude2" }],
        };
        var asked = Guid.NewGuid();
        var answer = new GroupChatEntryDto {
            Cursor = "3", Kind = GroupChatEntryKinds.Message, At = T0.AddSeconds(5), MessageId = Guid.NewGuid(), Text = "Yes.",
            Author = new() { Kind = "agent", Id = "claude2", Display = "Claude 2", Vendor = "claude" }, ParticipantId = "claude2", AnswersTurnId = asked,
        };
        var built = GroupTimeline.Build(new(detail, [answer, MainChanged(4, T0.AddSeconds(6), "claude2")],
            new Dictionary<string, IReadOnlyList<ProjectedLine>> {
                [HostSession] = [], [CodexSession] = [],
                ["s-claude2"] = [Prompt(1, T0.AddSeconds(8), "go on"), Text(2, T0.AddSeconds(9), "on it")],
            }), Label);

        var envelopes = built.Select(l => l.Line.Projection.Envelopes[0]).ToList();
        await Assert.That(envelopes.Single(e => e.ToolKind == ChatDisplayKind.GuestAnswer).ToolResult).IsEqualTo("Claude 2");
        await Assert.That(envelopes.Single(e => e.ToolKind == ChatDisplayKind.MainSwitch).Text).IsEqualTo("Claude 2 is now the main agent");
        await Assert.That(envelopes.Single(e => e.ToolKind == ChatDisplayKind.ReplyAuthor).Text).IsEqualTo("Claude 2");
    }

    [Test]
    [Arguments("Codex 2", null, "Codex 2")]
    [Arguments(null, "Codex 3", "Codex 3")]
    [Arguments("Codex 2", "Codex 3", "Codex 2")]
    [Arguments(null, "codex", "Codex")]
    [Arguments(null, null, "Codex")]
    public async Task A_participant_name_prefers_its_listed_display_and_never_shows_a_raw_id(string? listed, string? authored, string expected) {
        var detail = Detail() with {
            Participants = [.. Detail().Participants.Select(p => p.ParticipantId == "codex" ? p with { Display = listed } : p)],
        };
        IReadOnlyList<GroupChatEntryDto> entries = authored is null ? [] : [new() {
            Cursor = "1", Kind = GroupChatEntryKinds.Message, At = T0, MessageId = Guid.NewGuid(), Text = "hi",
            Author = new() { Kind = "agent", Id = "codex", Display = authored, Vendor = "codex" }, ParticipantId = "codex",
        }];

        await Assert.That(GroupTimeline.Names(entries, Label)(detail.Participants[1])).IsEqualTo(expected);
    }

    /// <summary>A main that answers, settles its turn, then wakes on its own (a background task finishing) writes a reply no
    /// message prompted. The group log already gives it to whoever was main there; the chat shows it after the settled
    /// turn, under that main's name, never dropped and never as the reply of a later turn.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_mains_reply_after_its_turn_settled_shows_as_its_message(bool askedMeanwhile) {
        var wake = new AcpEventEnvelope(Kind: AcpEventKind.SystemNote, Text: "Background command finished", ToolKind: ChatDisplayKind.Trigger,
            TimestampIso: T0.AddSeconds(40).ToString("O"));
        List<GroupChatEntryDto> entries = [Message(1, T0.AddSeconds(10), "wait 30s then say 5")];
        if (askedMeanwhile) entries.Add(Ask(2, T0.AddSeconds(20), "quick question", "codex"));
        entries.Add(Message(3, T0.AddSeconds(60), "next"));
        var built = Build(entries: entries,
            host: [
                Prompt(1, T0.AddSeconds(-60), "fix it"), Text(2, T0.AddSeconds(-59), "done"),
                Prompt(3, T0.AddSeconds(11), "<envelope>…wait 30s then say 5"), Text(4, T0.AddSeconds(12), "started the wait"),
                new ProjectedLine(new ChatProjectionResult([wake], [], []), 5), Text(6, T0.AddSeconds(41), "5"),
                Prompt(7, T0.AddSeconds(61), "<envelope>…next"), Text(8, T0.AddSeconds(62), "on next"),
            ]);

        var texts = Shown(built);
        var woke = texts.IndexOf("Background command finished");
        await Assert.That(woke).IsGreaterThan(texts.IndexOf("started the wait"));
        await Assert.That(texts.IndexOf("5")).IsEqualTo(woke + 1);
        await Assert.That(texts.IndexOf("5")).IsLessThan(texts.IndexOf("next"));
        await Assert.That(built[woke - 1].Key).IsEqualTo("author:h:5");
        await Assert.That(texts[woke - 1]).IsEqualTo("Claude");
    }

    /// <summary>A guest that wakes after answering an ask is still working on that ask: its answer speaks for it, so its
    /// own rows stay out of the chat.</summary>
    [Test]
    public async Task A_guest_waking_after_its_ask_stays_out_of_the_chat() {
        var wake = new AcpEventEnvelope(Kind: AcpEventKind.SystemNote, Text: "Background command finished", ToolKind: ChatDisplayKind.Trigger,
            TimestampIso: T0.AddSeconds(40).ToString("O"));
        var built = Build(entries: [Ask(1, T0.AddSeconds(10), "look into it", "codex")],
            codex: [
                Prompt(1, T0.AddSeconds(11), "<envelope>…look into it"), Text(2, T0.AddSeconds(12), "looking"),
                new ProjectedLine(new ChatProjectionResult([wake], [], []), 3), Text(4, T0.AddSeconds(41), "found it"),
            ]);

        await Assert.That(Shown(built)).DoesNotContain("found it");
        await Assert.That(Shown(built)).DoesNotContain("Background command finished");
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
            IReadOnlyList<ProjectedLine>? codex = null, string main = "host") =>
        GroupTimeline.Build(new(Detail() with { MainParticipantId = main }, entries ?? [], new Dictionary<string, IReadOnlyList<ProjectedLine>> {
            [HostSession] = host ?? [],
            [CodexSession] = codex ?? [],
        }), Label);

    static string Label(string vendor) => vendor switch { "claude" => "Claude", "codex" => "Codex", _ => vendor };

    /// Every line's text, author headers left out.
    static List<string> Texts(IReadOnlyList<TimelineLine> built) =>
        [.. built.Where(l => !IsAuthor(l)).Select(l => l.Line.Projection.Envelopes[0].Text ?? "")];

    static List<string> Shown(IReadOnlyList<TimelineLine> built) =>
        [.. built.Select(l => l.Line.Projection.Envelopes[0].Text ?? "")];

    static bool IsAuthor(TimelineLine line) => line.Line.Projection.Envelopes[0].ToolKind == ChatDisplayKind.ReplyAuthor;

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

    static GroupChatEntryDto Ask(long cursor, DateTimeOffset at, string text, string recipient) =>
        Message(cursor, at, text) with { RecipientParticipantId = recipient };

    static GroupChatEntryDto MainChanged(long cursor, DateTimeOffset at, string participantId) => Note(cursor, at, GroupChatEntryKinds.MainChanged, participantId);

    static GroupChatEntryDto Note(long cursor, DateTimeOffset at, string kind, string participantId) => new() {
        Cursor = cursor.ToString(System.Globalization.CultureInfo.InvariantCulture), Kind = kind, At = at, ParticipantId = participantId,
    };
}
