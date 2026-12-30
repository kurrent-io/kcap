namespace Capacitor.Cli.Core.Tests.Unit;

public class EnvelopeJournalProjectionTests {
    static readonly IChatTranscriptProjection Sut = TranscriptChat.Journal;

    [Test]
    [Arguments(AcpEventKind.UserMessage)]
    [Arguments(AcpEventKind.AssistantText)]
    [Arguments(AcpEventKind.SystemNote)]
    [Arguments(AcpEventKind.ToolCall)]
    [Arguments(AcpEventKind.Usage)]
    [Arguments("future_kind")]
    public async Task Every_kind_passes_through_as_one_envelope(string kind) {
        var line = EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: kind, Text: "t", ToolCallId: "c1"));
        var context = Sut.CreateContext("s", "a1");
        var result = Sut.Project(line, 1, DateTimeOffset.UnixEpoch, context);
        await Assert.That(result).Count().IsEqualTo(1);
        await Assert.That(result[0].Kind).IsEqualTo(kind);
    }

    [Test]
    public async Task Malformed_line_throws_so_the_tab_logs_it_once() {
        var context = Sut.CreateContext("s", null);
        await Assert.That(() => Sut.Project("{}", 1, DateTimeOffset.UnixEpoch, context)).Throws<FormatException>();
    }

    [Test]
    public async Task One_context_reads_every_line_of_a_journal() {
        var context = Sut.CreateContext("s", null);
        context.BeginBatch();
        var line = EnvelopeJournalFormat.Write(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "x"));
        await Assert.That(Sut.Project(line, 1, DateTimeOffset.UnixEpoch, context)).Count().IsEqualTo(1);
        await Assert.That(Sut.Project(line, 2, DateTimeOffset.UnixEpoch, context)).Count().IsEqualTo(1);
    }

    /// A hosted ACP agent's subagents reach the local lane only through these journal records.
    [Test]
    public async Task A_journaled_subagent_start_and_end_start_and_finish_its_row() {
        var context = Sut.CreateContext("s", null);
        var start = Sut.ProjectWithInputs(EnvelopeJournalFormat.Write(new AcpEventEnvelope(
            Kind: AcpEventKind.SubagentStarted, AgentId: "a1", AgentType: "explorer", TimestampIso: "2026-10-21T09:00:00Z")), 1, DateTimeOffset.UnixEpoch, context);
        var end = Sut.ProjectWithInputs(EnvelopeJournalFormat.Write(new AcpEventEnvelope(
            Kind: AcpEventKind.SubagentCompleted, AgentId: "a1", TimestampIso: "2026-10-21T09:05:00Z")), 2, DateTimeOffset.UnixEpoch, context);

        var started  = (RunSignal.Started)start.Runs[0];
        var finished = (RunSignal.Finished)end.Runs.Single();
        await Assert.That(started.Name).IsEqualTo("explorer");
        await Assert.That(started.At).IsEqualTo(new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero));
        await Assert.That(((RunSignal.Identified)start.Runs[1]).AgentId).IsEqualTo("a1");
        await Assert.That(finished.AgentId).IsEqualTo("a1");
        await Assert.That(finished.At).IsEqualTo(new DateTimeOffset(2026, 10, 21, 9, 5, 0, TimeSpan.Zero));
    }

    static ChatProjectionResult Read(IChatTranscriptProjection projection, AcpEventEnvelope envelope) =>
        projection.ProjectWithInputs(EnvelopeJournalFormat.Write(envelope), 1, DateTimeOffset.UnixEpoch, projection.CreateContext("s", null));

    /// Every agent of a session shares its journal, and a subagent's prompt is not something the person sent.
    [Test]
    [Arguments(AcpEventKind.UserMessage)]
    [Arguments(AcpEventKind.AssistantText)]
    [Arguments(AcpEventKind.ToolCall)]
    [Arguments(AcpEventKind.ToolResult)]
    public async Task What_a_subagent_did_stays_out_of_the_main_agents_chat(string kind) {
        var result = Read(Sut, new AcpEventEnvelope(Kind: kind, Text: "t", ToolCallId: "c1", AgentId: "a1"));

        await Assert.That(result.Envelopes).IsEmpty();
        await Assert.That(result.SubmittedInputs).IsEmpty();
    }

    [Test]
    public async Task A_subagents_own_chat_shows_what_it_did_and_nothing_else() {
        var own = TranscriptChat.SubagentJournal("a1");

        await Assert.That(Read(own, new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "mine", AgentId: "a1")).Envelopes.Single().Text).IsEqualTo("mine");
        await Assert.That(Read(own, new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "the main agent's")).Envelopes).IsEmpty();
        await Assert.That(Read(own, new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "another's", AgentId: "a2")).Envelopes).IsEmpty();
    }

    /// The daemon drops journal lines rather than wait for a slow disk, and what a subagent did is reached only
    /// through its row.
    [Test]
    public async Task A_subagent_whose_start_was_lost_gets_its_row_from_the_first_thing_it_did() {
        var context = Sut.CreateContext("s", null);

        var first = Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "a", AgentId: "a1", TimestampIso: "2026-10-21T09:00:00Z"));
        var second = Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "b", AgentId: "a1", TimestampIso: "2026-10-21T09:00:01Z"));

        await Assert.That(((RunSignal.Started)first[0]).At).IsEqualTo(new DateTimeOffset(2026, 10, 21, 9, 0, 0, TimeSpan.Zero));
        await Assert.That(((RunSignal.Identified)first[1]).AgentId).IsEqualTo("a1");
        await Assert.That(second).IsEmpty();
    }

    /// What it was still doing can arrive after its finish, and does not start it again.
    [Test]
    public async Task A_subagent_whose_start_was_read_gets_no_second_row_from_what_it_did() {
        var context = Sut.CreateContext("s", null);
        foreach (var kind in new[] { AcpEventKind.SubagentStarted, AcpEventKind.SubagentCompleted })
            Runs(context, new AcpEventEnvelope(Kind: kind, AgentId: "a1"));

        var late = Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.ToolResult, ToolCallId: "c1", AgentId: "a1"));

        await Assert.That(late).IsEmpty();
    }

    /// A row opened by what came late would read as running, and nothing would end it.
    [Test]
    public async Task A_subagent_known_only_by_its_finish_has_a_finished_row_that_later_activity_leaves_alone() {
        var context = Sut.CreateContext("s", null);

        var finish = Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.SubagentCompleted, AgentId: "a1"));
        var late   = Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.ToolResult, ToolCallId: "c1", AgentId: "a1"));

        await Assert.That(finish.Select(r => r.GetType())).IsEquivalentTo([typeof(RunSignal.Started), typeof(RunSignal.Identified), typeof(RunSignal.Finished)]);
        await Assert.That(late).IsEmpty();
    }

    /// The only row it could end is an earlier run's, which has its own outcome.
    [Test]
    [Arguments(AcpEventKind.SubagentCompleted)]
    [Arguments(AcpEventKind.SessionStarted)]
    public async Task The_finish_of_a_run_whose_start_was_lost_leaves_the_earlier_runs_row_alone(string earlierRunEndedBy) {
        var context = Sut.CreateContext("s", null);
        Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.SubagentStarted, AgentId: "a1"));
        Runs(context, new AcpEventEnvelope(Kind: earlierRunEndedBy, AgentId: earlierRunEndedBy == AcpEventKind.SubagentCompleted ? "a1" : null));

        var lost = Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.SubagentCompleted, AgentId: "a1", EndReason: SubagentEndReason.Failed));

        await Assert.That(lost).IsEmpty();
    }

    /// An agent has one run at a time, so nothing else would end the row of the first.
    [Test]
    public async Task A_second_start_ends_a_run_whose_finish_was_lost() {
        var context = Sut.CreateContext("s", null);
        Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.SubagentStarted, AgentId: "a1", TimestampIso: "2026-10-21T09:00:00Z"));

        var second = Runs(context, new AcpEventEnvelope(Kind: AcpEventKind.SubagentStarted, AgentId: "a1", TimestampIso: "2026-10-21T09:05:00Z"));

        await Assert.That(second[0]).IsEqualTo(new RunSignal.Finished(null, "a1", null, new DateTimeOffset(2026, 10, 21, 9, 5, 0, TimeSpan.Zero)));
        await Assert.That(second[1]).IsTypeOf<RunSignal.Started>();
    }

    static IReadOnlyList<RunSignal> Runs(TranscriptContext context, AcpEventEnvelope envelope) =>
        Sut.ProjectWithInputs(EnvelopeJournalFormat.Write(envelope), 1, DateTimeOffset.UnixEpoch, context).Runs;

    [Test]
    [Arguments("interrupted", RunOutcome.Stopped)]
    [Arguments("failed", RunOutcome.Failed)]
    [Arguments(null, null)]
    public async Task A_subagents_finish_says_how_its_run_ended(string? reason, RunOutcome? outcome) {
        var finished = Read(Sut, new AcpEventEnvelope(Kind: AcpEventKind.SubagentCompleted, AgentId: "a1", EndReason: reason)).Runs.OfType<RunSignal.Finished>().Single();

        await Assert.That(finished.Outcome).IsEqualTo(outcome);
    }

    /// Its start and finish are its parent's to show: in its own chat they would list it as a subagent of itself.
    [Test]
    [Arguments(AcpEventKind.SubagentStarted)]
    [Arguments(AcpEventKind.SubagentCompleted)]
    public async Task A_subagents_own_chat_does_not_list_it_as_a_run(string kind) =>
        await Assert.That(Read(TranscriptChat.SubagentJournal("a1"), new AcpEventEnvelope(Kind: kind, AgentId: "a1")).Runs).IsEmpty();

    [Test]
    public async Task Vendor_registry_is_unchanged() {
        await Assert.That(TranscriptChat.For("claude")).IsNotNull();
        await Assert.That(TranscriptChat.For("gemini")).IsNull();
        IChatTranscriptProjection asInterface = TranscriptChat.For("codex")!;
        await Assert.That(asInterface).IsNotNull();
    }
}
