using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core.Transcripts;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Core.Tests.Unit.Transcripts;

public class CanonicalRouteTests {
    const string Session = "5cdc4fcc-ff9e-4fdc-8d93-cf47ff5a140a";

    static readonly DateTimeOffset Received = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    [TempDir] public required TempDir Tmp { get; init; }

    static string Id(int n) => $"10000000-0000-4000-8000-{n:D12}";

    static string User(int n, int? parent = null) =>
        $$$"""{"type":"user","uuid":"{{{Id(n)}}}","parentUuid":{{{Parent(parent)}}},"timestamp":"2026-11-16T08:00:{{{n:D2}}}Z","message":{"role":"user","content":"line {{{n}}}"}}""";

    static string Parent(int? parent) => parent is { } p ? $"\"{Id(p)}\"" : "null";

    static string Assistant(int n, int parent) =>
        $$$$"""{"type":"assistant","uuid":"{{{{Id(n)}}}}","parentUuid":"{{{{Id(parent)}}}}","timestamp":"2026-11-16T08:00:{{{{n:D2}}}}Z","message":{"model":"claude-x","content":[{"type":"text","text":"reply"}],"usage":{"input_tokens":10,"output_tokens":5}}}""";

    static TranscriptBatch Raw(int first, params string[] lines) =>
        new() { SessionId = Session, Lines = lines, LineNumbers = [.. Enumerable.Range(first, lines.Length)] };

    /// A capture that sent every line as written: the test lines hold no secret.
    static readonly LineCaptureDecider AsWritten = (line, _) => CapturedLine.Kept(line);

    static CanonicalRoute Route() => CanonicalRoute.For("claude", Session, null, true, AsWritten)!;

    static string[] Events(CanonicalTranscriptBatch batch) =>
        [.. batch.Events.Select(e => JsonSerializer.Serialize(e, CapacitorJsonContext.Default.CanonicalBatchEvent))];

    [Test]
    public async Task Only_a_supported_canonical_vendor_gets_a_route() {
        await Assert.That(CanonicalRoute.For("cursor", Session, null, true)).IsNull();
        await Assert.That(CanonicalRoute.For("claude", Session, null, false)).IsNull();
        await Assert.That(CanonicalRoute.For("claude", Session, null, true)).IsNotNull();
        await Assert.That(CanonicalRoute.For(null, Session, null, true)).IsNotNull();
        await Assert.That(CanonicalRoute.For("opencode", Session, null, true)).IsNotNull();
        await Assert.That(CanonicalRoute.For("codex", Session, null, true)).IsNotNull();
    }

    /// <summary>A Codex rollout goes canonical under its line-hash ids: a user message carries its turn facts as the
    /// metadata the server reads, a token count lands on the empty final answer it counts, each line keeps its record
    /// type and timestamp, and nothing rides as a title or a turn end.</summary>
    [Test]
    public async Task A_codex_batch_carries_turn_facts_usage_and_line_records() {
        const string meta   = """{"timestamp":"2026-11-16T08:00:00Z","type":"session_meta","payload":{"id":"5cdc4fcc-ff9e-4fdc-8d93-cf47ff5a140a","cwd":"/w"}}""";
        const string user   = """{"timestamp":"2026-11-16T08:00:01Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"go"}],"internal_chat_message_metadata_passthrough":{"turn_id":"t1","content_item_kinds":["user.text"]}}}""";
        const string answer = """{"timestamp":"2026-11-16T08:00:02Z","type":"response_item","payload":{"type":"message","role":"assistant","phase":"final_answer","content":[{"type":"output_text","text":""}]}}""";
        const string tokens = """{"timestamp":"2026-11-16T08:00:03Z","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":5,"reasoning_output_tokens":0,"total_tokens":15}}}}""";

        var batch = CanonicalRoute.For("codex", Session, null, true)!.Encode(Raw(0, meta, user, answer, tokens) with { Vendor = "codex" }, null, Received);

        await Assert.That(batch.Vendor).IsEqualTo("codex");
        await Assert.That(batch.Events.Select(e => (e.Line, e.EventId))).IsEquivalentTo(
            [(0, TranscriptIds.CodexRecord(meta)), (1, TranscriptIds.CodexRecord(user)), (2, TranscriptIds.CodexRecord(answer))], CollectionOrdering.Matching);

        var metadata = batch.Events[1].VendorMetadata!.ToDictionary(m => m.Key, m => m.Value.GetString());
        await Assert.That(metadata).IsEquivalentTo(new Dictionary<string, string?> { ["$codexTurnId"] = "t1", ["$codexContentItemKinds"] = "user.text" });
        await Assert.That(batch.Events[2].Usage).IsNotNull();
        await Assert.That(batch.Events[2].UsageIsEcho).IsFalse();

        await Assert.That(batch.Lines.Select(l => $"{l.Number} {l.RecordType} {l.Timestamp}")).IsEquivalentTo(
            ["0 session_meta 2026-11-16T08:00:00Z", "1 response_item 2026-11-16T08:00:01Z",
             "2 response_item 2026-11-16T08:00:02Z", "3 event_msg 2026-11-16T08:00:03Z"], CollectionOrdering.Matching);
        await Assert.That(batch.Titles ?? []).IsEmpty();
        await Assert.That(batch.TurnEndLine).IsNull();
    }

    /// <summary>An OpenCode stream goes canonical whichever OpenCode wrote it: a v1 and a v2 message are both projected,
    /// and the plugin's title line rides as the batch's title, on the line that carried it.</summary>
    [Test]
    public async Task An_opencode_batch_carries_v1_and_v2_messages_and_the_title() {
        const string v1    = """{"info":{"role":"user","id":"msg_1","time":{"created":1795148345014}},"parts":[{"id":"prt_1","type":"text","text":"from v1"}]}""";
        const string title = """{"type":"session_title","title":"Fix the build","time":1795148348000}""";
        const string v2    = """{"id":"msg_2","type":"user","time":{"created":1795148349000},"text":"from v2"}""";

        var batch = CanonicalRoute.For("opencode", "ses_1", null, true)!.Encode(Raw(0, v1, title, v2) with { SessionId = "ses_1", Vendor = "opencode" }, null, Received);

        await Assert.That(batch.Vendor).IsEqualTo("opencode");
        await Assert.That(batch.Events.Select(e => (e.Line, e.EventId))).IsEquivalentTo(
            [(0, TranscriptIds.OpenCode("msg_1")), (2, TranscriptIds.OpenCode("msg_2"))], CollectionOrdering.Matching);
        await Assert.That(batch.Titles!.Single()).IsEqualTo(
            new CanonicalBatchTitle("rename", "Fix the build", DateTimeOffset.FromUnixTimeMilliseconds(1795148348000), false, 1));
        await Assert.That(batch.TurnEndLine).IsNull();
    }

    /// <summary>The server files a stream under its canonical ids, and derives an image's id from the session's alone,
    /// on a subagent's stream too: a batch carrying any other id is refused.</summary>
    [Test]
    [Arguments(null, null)]
    [Arguments("a4f2c1e9b7d3", "a4f2c1e9b7d3")]
    [Arguments("0b0c0d0e-1111-4222-8333-444455556666", "0b0c0d0e111142228333444455556666")]
    public async Task A_route_sends_the_servers_ids_for_a_dashed_session(string? agentId, string? canonicalAgentId) {
        const string image = """{"type":"user","uuid":"10000000-0000-4000-8000-000000000001","timestamp":"2026-11-16T08:00:01Z","message":{"content":[{"type":"text","text":"look"},{"type":"image","source":{"type":"base64","media_type":"image/png","data":"iVBORw0KGgo="}}]}}""";

        var batch = CanonicalRoute.For("claude", Session, agentId, true)!.Encode(Raw(0, image) with { AgentId = agentId }, null, Received);

        await Assert.That(batch.SessionId).IsEqualTo("5cdc4fccff9e4fdc8d93cf47ff5a140a");
        await Assert.That(batch.AgentId).IsEqualTo(canonicalAgentId);
        var message = batch.Events.Single();
        await Assert.That(message.Attachments!.Single().Id)
            .IsEqualTo(ServerAttachmentId("5cdc4fccff9e4fdc8d93cf47ff5a140a", message.EventId, 0));
    }

    /// The server's derivation: the session's UTF-8, the message id's bytes, the image's index little-endian.
    static Guid ServerAttachmentId(string canonicalSession, Guid messageId, int index) {
        var session = Encoding.UTF8.GetBytes(canonicalSession);
        var input   = new byte[session.Length + 20];
        session.CopyTo(input, 0);
        messageId.TryWriteBytes(input.AsSpan(session.Length));
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(session.Length + 16), index);

        return new Guid(XxHash128.Hash(input));
    }

    [Test]
    public async Task Replay_of_a_missing_file_says_it_lacked_lines() {
        var route = Route();

        await Assert.That(await route.ReplayAsync(Tmp.PathTo("none.jsonl"), 5, CancellationToken.None)).IsFalse();
        await Assert.That(route.Active).IsTrue();
    }

    [Test]
    public async Task Replay_of_a_file_shorter_than_the_bound_says_it_lacked_lines() {
        var path  = Tmp.CreateFile("short.jsonl", $"{User(1)}\n");
        var route = Route();

        await Assert.That(await route.ReplayAsync(path, 10, CancellationToken.None)).IsFalse();
        await Assert.That(route.Active).IsTrue();
    }

    [Test]
    public async Task Replay_to_no_line_needs_no_file() {
        await Assert.That(await Route().ReplayAsync(Tmp.PathTo("none.jsonl"), 0, CancellationToken.None)).IsTrue();
    }

    [Test]
    public async Task Replay_leaves_the_batches_after_it_as_an_uninterrupted_run_has_them() {
        var lines = new[] { User(1), Assistant(2, 1), User(3, 2) };

        var whole = Route();
        whole.Encode(Raw(0, lines[0], lines[1]), null, Received);
        whole.Acknowledged();
        var expected = Events(whole.Encode(Raw(2, lines[2]), null, Received));

        var path     = Tmp.CreateFile("t.jsonl", string.Join('\n', lines) + "\n");
        var replayed = Route();

        await Assert.That(await replayed.ReplayAsync(path, 2, CancellationToken.None)).IsTrue();
        await Assert.That(Events(replayed.Encode(Raw(2, lines[2]), null, Received))).IsEquivalentTo(expected);
    }

    static string AssistantUsing(int n, int parent, int inputTokens, string text) =>
        $$$$"""{"type":"assistant","uuid":"{{{{Id(n)}}}}","parentUuid":"{{{{Id(parent)}}}}","timestamp":"2026-11-16T08:00:{{{{n:D2}}}}Z","message":{"model":"claude-x","content":[{"type":"text","text":"{{{{text}}}}"}],"usage":{"input_tokens":{{{{inputTokens}}}},"output_tokens":1}}}""";

    /// What the capture sends in place of a line over the record limit.
    const string CaptureLoss = $$"""{"type":"{{CaptureLossLine.Type}}","reason":"input_limit"}""";

    /// <summary>The oversized record went out as a capture-loss line, which projects nothing. Projected from the raw file,
    /// its usage would make the next record's, the same usage, an echo that stores nothing.</summary>
    [Test]
    public async Task Replay_skips_a_line_its_capture_replaced_as_the_route_that_sent_it_did() {
        var oversized = AssistantUsing(2, parent: 1, inputTokens: 7, new string('x', CaptureRule.MaxRecordBytes));
        var next      = AssistantUsing(3, parent: 2, inputTokens: 7, "short");

        var live = Route();
        live.Encode(Raw(0, User(1), CaptureLoss), null, Received);
        live.Acknowledged();
        var sent = live.Encode(Raw(2, next), null, Received);

        var path     = Tmp.CreateFile("t.jsonl", $"{User(1)}\n{oversized}\n{next}\n");
        var replayed = Route();

        await Assert.That(await replayed.ReplayAsync(path, 2, CancellationToken.None)).IsTrue();
        await Assert.That(sent.Events.Single().Usage).IsNotNull();
        await Assert.That(Events(replayed.Encode(Raw(2, next), null, Received))).IsEquivalentTo(Events(sent));
    }

    /// A readable line a rewrite could take past the record limit, carrying a usage of 7 input tokens.
    static string Large(int n, int parent) =>
        AssistantUsing(n, parent, inputTokens: 7, new string('x', CaptureRule.MaxRecordBytes / CaptureRule.MaxRewriteGrowth));

    /// <summary>Only the producer's capture says what it sent for a line, so without it a replay cannot pass one.</summary>
    [Test]
    public async Task Without_the_producers_capture_a_replay_projects_no_line() {
        var path  = Tmp.CreateFile("t.jsonl", $"{User(1)}\n{User(2, 1)}\n");
        var route = CanonicalRoute.For("claude", Session, null, true)!;

        await Assert.That(await route.ReplayAsync(path, 2, CancellationToken.None)).IsFalse();
        await Assert.That(route.Active).IsTrue();
    }

    /// <summary>The capture sent the large line, so the line after it, with the same usage, is an echo.</summary>
    [Test]
    public async Task A_large_line_the_producers_redaction_keeps_is_replayed_as_it_was_sent() {
        var (large, next) = (Large(2, 1), AssistantUsing(3, parent: 2, inputTokens: 7, "short"));
        var asked         = new List<(string Line, CancellationToken Ct)>();
        using var replay  = new CancellationTokenSource();

        var live = Route();
        live.Encode(Raw(0, User(1), large), null, Received);
        live.Acknowledged();
        var sent = live.Encode(Raw(2, next), null, Received);

        var path     = Tmp.CreateFile("t.jsonl", $"{User(1)}\n{large}\n{next}\n");
        var replayed = CanonicalRoute.For("claude", Session, null, true, (line, ct) => {
            asked.Add((line, ct));

            return CapturedLine.Kept(line);
        })!;

        await Assert.That(await replayed.ReplayAsync(path, 2, replay.Token)).IsTrue();
        await Assert.That(sent.Events.Single().Usage).IsNull();
        await Assert.That(Events(replayed.Encode(Raw(2, next), null, Received))).IsEquivalentTo(Events(sent));
        await Assert.That(asked).IsEquivalentTo([(User(1), replay.Token), (large, replay.Token)], CollectionOrdering.Matching);
    }

    /// <summary>The capture sent a capture-loss line, so the line after it carries its usage.</summary>
    [Test]
    public async Task A_large_line_the_producers_redaction_replaces_is_skipped() {
        var (large, next) = (Large(2, 1), AssistantUsing(3, parent: 2, inputTokens: 7, "short"));

        var live = Route();
        live.Encode(Raw(0, User(1), CaptureLoss), null, Received);
        live.Acknowledged();
        var sent = live.Encode(Raw(2, next), null, Received);

        var path     = Tmp.CreateFile("t.jsonl", $"{User(1)}\n{large}\n{next}\n");
        var replayed = CanonicalRoute.For("claude", Session, null, true, (line, _) => line == large ? CapturedLine.Lost : CapturedLine.Kept(line))!;

        await Assert.That(await replayed.ReplayAsync(path, 2, CancellationToken.None)).IsTrue();
        await Assert.That(sent.Events.Single().Usage).IsNotNull();
        await Assert.That(Events(replayed.Encode(Raw(2, next), null, Received))).IsEquivalentTo(Events(sent));
    }

    /// <summary>A replay the caller stops while a large line is being redacted is stopped, as between lines, not
    /// incomplete.</summary>
    [Test]
    public async Task A_replay_stopped_while_a_large_line_is_redacted_is_cancelled() {
        var       large = Large(2, 1);
        var       path  = Tmp.CreateFile("t.jsonl", $"{User(1)}\n{large}\n{User(3, 2)}\n");
        using var stop  = new CancellationTokenSource();
        var       route = CanonicalRoute.For("claude", Session, null, true, (line, _) => {
            if (line != large) return CapturedLine.Kept(line);

            stop.Cancel();

            return CapturedLine.Undecided;
        })!;

        await Assert.That(() => route.ReplayAsync(path, 3, stop.Token)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task A_large_line_the_producers_redaction_cannot_decide_ends_the_replay() {
        var large = Large(2, 1);
        var path  = Tmp.CreateFile("t.jsonl", $"{User(1)}\n{large}\n{User(3, 2)}\n");
        var route = CanonicalRoute.For("claude", Session, null, true, (line, _) => line == large ? CapturedLine.Undecided : CapturedLine.Kept(line))!;

        await Assert.That(await route.ReplayAsync(path, 3, CancellationToken.None)).IsFalse();
    }

    [Test]
    public async Task Encoding_the_same_batch_again_returns_it_and_the_next_batch_is_unaffected() {
        var (first, second) = (Raw(0, User(1), Assistant(2, 1)), Raw(2, User(3, 2)));

        var uninterrupted = Route();
        uninterrupted.Encode(first, null, Received);
        uninterrupted.Acknowledged();
        var expected = Events(uninterrupted.Encode(second, null, Received));

        var route  = Route();
        var once   = route.Encode(first, null, Received);
        var again  = route.Encode(first, null, Received);
        route.Acknowledged();

        await Assert.That(Events(again)).IsEquivalentTo(Events(once));
        await Assert.That(Events(route.Encode(second, null, Received))).IsEquivalentTo(expected);
    }

    /// <summary>Projecting is not repeatable, so the stamps a send asks with again cannot change the batch</summary>
    [Test]
    public async Task A_route_rebuilt_from_its_cache_keeps_its_stamps() {
        var dispatch = Guid.Parse("30000000-0000-4000-8000-000000000001");
        var raw      = Raw(0, User(1), Assistant(2, 1));
        var route    = Route();

        var sent  = route.Encode(raw, new Dictionary<int, LineStamp> { [0] = new(0, dispatch, "a1", IsLocal: false) }, Received);
        var again = route.Encode(raw, null, Received);

        await Assert.That(again).IsSameReferenceAs(sent);
        await Assert.That(again.Events.Select(e => e.Stamp))
            .IsEquivalentTo([new CanonicalBatchStamp(dispatch, "a1", Local: false), null], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_batch_that_cannot_be_projected_falls_the_route_back() {
        var deep  = string.Concat(Enumerable.Repeat("[", 58)) + string.Concat(Enumerable.Repeat("]", 58));
        var line  = $$$"""{"type":"assistant","uuid":"{{{Id(2)}}}","timestamp":"2026-11-16T08:00:02Z","message":{"model":"claude-x","content":[{"type":"tool_use","id":"t1","name":"X","input":{"a":{{{deep}}}}}]}}""";
        var route = Route();

        await Assert.That(() => route.Encode(Raw(0, line), null, Received)).Throws<CanonicalEncodingException>();
        await Assert.That(route.Active).IsFalse();
        await Assert.That(() => route.Encode(Raw(0, User(1)), null, Received)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task A_replay_that_fails_falls_the_route_back() {
        var deep  = string.Concat(Enumerable.Repeat("[", 58)) + string.Concat(Enumerable.Repeat("]", 58));
        var line  = $$$"""{"type":"assistant","uuid":"{{{Id(2)}}}","timestamp":"2026-11-16T08:00:02Z","message":{"model":"claude-x","content":[{"type":"tool_use","id":"t1","name":"X","input":{"a":{{{deep}}}}}]}}""";
        var path  = Tmp.CreateFile("bad.jsonl", $"{User(1)}\n{line}\n");
        var route = Route();

        await Assert.That(() => route.ReplayAsync(path, 2, CancellationToken.None)).Throws<CanonicalEncodingException>();
        await Assert.That(route.Active).IsFalse();
    }
}
