using System.Runtime.CompilerServices;
using System.Text.Json;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Recording.Capture;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Tests.Unit.Capture;
using TUnit.Assertions.Enums;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class SessionImporterProgressTests : IDisposable {
    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    /// <summary>
    /// Synchronous IProgress&lt;T&gt;: appends to the callback in the calling
    /// thread, unlike <see cref="Progress{T}"/> which marshals via the captured
    /// SynchronizationContext and required a 50ms sleep after each test's
    /// await — flaky on Linux CI where the marshalling sometimes slipped past
    /// the deadline.
    /// </summary>
    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T> {
        public void Report(T value) => onReport(value);
    }

    [Test]
    public async Task SendTranscriptBatches_fires_BatchFlushed_per_100_lines() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        // Write 250 non-blank JSONL lines → expect 3 flushes: 100, 100, 50
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 250).Select(i =>
            $$$"""{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"line-{{{i}}}"}}"""
        ));

        var events = new List<ImportProgress>();
        var progress = new SyncProgress<ImportProgress>(events.Add);

        using var client = new HttpClient();
        var totalSent = await SessionImporter.SendTranscriptBatches(
            client, _server.Url!, sessionId: "test", filePath: path,
            agentId: null, startLine: 0, progress: progress
        , time: TimeProvider.System);

        await Assert.That(totalSent).IsEqualTo(250);

        var flushes = events.OfType<BatchFlushed>().ToList();
        await Assert.That(flushes.Count).IsEqualTo(3);
        await Assert.That(flushes[0].LinesAdded).IsEqualTo(100);
        await Assert.That(flushes[1].LinesAdded).IsEqualTo(100);
        await Assert.That(flushes[2].LinesAdded).IsEqualTo(50);
        await Assert.That(flushes.All(f => f.AgentId == null)).IsTrue();
    }

    // abortDelivery must be re-checked immediately AFTER a
    // POST too, not only before the next one. A transcript small enough to be a SINGLE (final and
    // only) batch never reaches a "next" pre-POST check at all, so before this fix a quarantine
    // marker that appeared while that one-and-only POST was "in flight" was never observed anywhere
    // — the method returned normally with the caller none the wiser.
    [Test]
    public async Task SendTranscriptBatches_observes_quarantine_written_during_the_only_batch_post() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        // 30 non-blank lines — a single batch, well under the 100-line flush threshold.
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 30).Select(i =>
            $$$"""{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"line-{{{i}}}"}}"""
        ));

        using var client = new HttpClient();
        var quarantined = false;

        await Assert.ThrowsAsync<SessionImporter.TranscriptDeliveryAbortedException>(async () => {
            await SessionImporter.SendTranscriptBatches(
                client, _server.Url!, sessionId: "test", filePath: path,
                agentId: null, startLine: 0,
                // Not quarantined for the pre-POST check (nothing has posted yet), but flips
                // true the moment it is consulted a SECOND time — simulating a marker written
                // while the one-and-only POST above was "in flight".
                abortDelivery: () => {
                    var wasQuarantined = quarantined;
                    quarantined = true;
                    return wasQuarantined;
                }, time: TimeProvider.System);
        });
    }

    [Test]
    public async Task CountSendableLines_counts_non_blank_lines_from_start() {
        // The per-session progress denominator: must equal the number of
        // lines SendTranscriptBatches/ImportSessionAsync actually POST — non-blank
        // lines from startLine to EOF.
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, ["a", "", "b", "   ", "c"]);

        // Whole file: 3 non-blank lines (a, b, c); the two blank lines don't count.
        await Assert.That(SessionImporter.CountSendableLines(path)).IsEqualTo(3);

        // From line index 2 onward: "b", "   ", "c" → 2 non-blank (b, c).
        await Assert.That(SessionImporter.CountSendableLines(path, startLine: 2)).IsEqualTo(2);

        // A missing file is best-effort 0 (slot stays indeterminate, never errors).
        await Assert.That(SessionImporter.CountSendableLines(path + ".nope")).IsEqualTo(0);
    }

    [Test]
    public async Task ImportSessionAsync_fires_subagent_events_around_inline_import() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));
        _server.Given(Request.Create().WithPath("/hooks/subagent-start").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));
        _server.Given(Request.Create().WithPath("/hooks/subagent-stop").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        using var tmp = new TempDir();
        var sessionName = Guid.NewGuid().ToString("N");
        var sessionPath = tmp.PathTo($"{sessionName}.jsonl");
        var agentsDir   = tmp.CreateDir(sessionName, "subagents");

        var agentId = Guid.NewGuid().ToString("N");
        var agentPath = agentsDir.PathTo($"agent-{agentId}.jsonl");

        await File.WriteAllLinesAsync(sessionPath, [
            """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu1","name":"Task","input":{"subagent_type":"code-reviewer"}}]}}""",
            $$$"""{"type":"progress","data":{"type":"agent_progress","agentId":"{{{agentId}}}"}}""",
            """{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"after"}}"""
        ]);

        await File.WriteAllLinesAsync(agentPath, [
            """{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"a1"}}""",
            """{"type":"assistant","timestamp":"2026-03-15T10:00:01Z","message":{"content":"a2"}}""",
            """{"type":"user","timestamp":"2026-03-15T10:00:02Z","message":{"content":"a3"}}"""
        ]);

        var events   = new List<ImportProgress>();
        var progress = new SyncProgress<ImportProgress>(events.Add);

        using var client = new HttpClient();
        var result = await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, sessionId: "s1",
            new SessionMetadata { Cwd = "/x" }, encodedCwd: null,
            progress: progress
        , time: TimeProvider.System);

        await Assert.That(result.AgentIds).Contains(agentId);

        var ordered = events.ToList();
        var startIdx  = ordered.FindIndex(e => e is SubagentStarted s && s.AgentId == agentId);
        var finishIdx = ordered.FindIndex(e => e is SubagentFinished f && f.AgentId == agentId);

        await Assert.That(startIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(finishIdx).IsGreaterThan(startIdx);
        await Assert.That(((SubagentFinished)ordered[finishIdx]).LinesSent).IsEqualTo(3);

        // Batch flushes between the subagent boundaries must carry the agent id
        // so UI callers can attribute lines to parent vs subagent.
        var subagentBatches = ordered
            .Skip(startIdx)
            .Take(finishIdx - startIdx)
            .OfType<BatchFlushed>()
            .ToList();
        await Assert.That(subagentBatches.Count).IsGreaterThan(0);
        await Assert.That(subagentBatches.All(b => b.AgentId == agentId)).IsTrue();
    }

    /// <summary>A transcript line whose content field carries <paramref name="contentChars"/> ASCII characters.</summary>
    static string LineOf(int contentChars) =>
        $$$"""{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"{{{new string('x', contentChars)}}}"}}""";

    [Test]
    public async Task SendTranscriptBatches_closes_a_batch_on_the_byte_budget_before_the_line_count() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        // Three 1.5 MiB lines: the third would take the batch past 4 MiB, so it opens a second one.
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 3).Select(_ => LineOf(1_572_864)));

        var events   = new List<ImportProgress>();
        var progress = new SyncProgress<ImportProgress>(events.Add);

        using var client = new HttpClient();
        var totalSent = await SessionImporter.SendTranscriptBatches(
            client, _server.Url!, sessionId: "s1", filePath: path,
            agentId: null, startLine: 0, progress: progress
        , time: TimeProvider.System);

        await Assert.That(totalSent).IsEqualTo(3);

        var flushes = events.OfType<BatchFlushed>().ToList();
        await Assert.That(flushes.Count).IsEqualTo(2);
        await Assert.That(flushes[0].LinesAdded).IsEqualTo(2);
        await Assert.That(flushes[1].LinesAdded).IsEqualTo(1);
        await Assert.That(_server.LogEntries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task SendTranscriptBatches_marks_capture_loss_and_preserves_source_numbers() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        // The middle line's content alone fills the budget; with its envelope it is over.
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, [LineOf(10), LineOf(TranscriptBatchBuffer.MaxBytes), LineOf(10)]);

        var events   = new List<ImportProgress>();
        var progress = new SyncProgress<ImportProgress>(events.Add);

        using var client = new HttpClient();
        var totalSent = await SessionImporter.SendTranscriptBatches(
            client, _server.Url!, sessionId: "s1", filePath: path,
            agentId: null, startLine: 0, progress: progress
        , time: TimeProvider.System);

        await Assert.That(totalSent).IsEqualTo(3);

        var loss = events.OfType<CaptureLineLost>().Single();
        await Assert.That(loss.SessionId).IsEqualTo("s1");
        await Assert.That(loss.AgentId).IsNull();
        await Assert.That(loss.LineNumber).IsEqualTo(1);
        await Assert.That(loss.Reason).IsEqualTo(RedactionLossReason.InputLimit);
        await Assert.That(loss.Message).Contains("line 2 could not be captured");

        var body = _server.LogEntries.Single().RequestMessage.Body;
        await Assert.That(body).Contains("\"line_numbers\":[0,1,2]");

        // The progress denominator counts what will actually be posted.
        await Assert.That(SessionImporter.CountSendableLines(path)).IsEqualTo(3);
    }

    /// <summary>The server would keep a marker sent under the held line's number however a later import redacts the line,
    /// so the send ends there and says where the next one starts.</summary>
    [Test]
    public async Task SendTranscriptBatches_sends_the_lines_before_one_it_cannot_redact_in_time_and_stops_there() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        using var tmp = TempDir.WithPathTo("transcript.jsonl", out var path);
        await File.WriteAllLinesAsync(path, [ClaudeLine(0), ClaudeLine(1), ClaudeLine(2)]);
        var events   = new List<ImportProgress>();
        var complete = new StrongBox<int>();

        using var client = new HttpClient();
        await Assert.That(async () => await SessionImporter.SendTranscriptBatches(
                client, _server.Url!, "s1", path, agentId: "a1", startLine: 0, TimeProvider.System,
                progress: new SyncProgress<ImportProgress>(events.Add), completeLines: complete, redactionClock: RecordingBudgetStall.After(ClaudeLine(0))))
            .Throws<CaptureLineHeldException>();

        await Assert.That(complete.Value).IsEqualTo(1);
        await Assert.That(events.OfType<CaptureLineHeld>().Single()).IsEqualTo(new CaptureLineHeld("s1", "a1", 1));
        await Assert.That(events.OfType<CaptureLineLost>()).IsEmpty();
        await Assert.That(_server.LogEntries.Single().RequestMessage.Body).Contains("\"line_numbers\":[0]");
    }

    [Test]
    public async Task An_import_sends_the_lines_before_one_it_cannot_redact_in_time_and_resumes_there() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        using var tmp = TempDir.WithPathTo("transcript.jsonl", out var path);
        await File.WriteAllLinesAsync(path, [ClaudeLine(0), ClaudeLine(1), ClaudeLine(2)]);
        var events = new List<ImportProgress>();

        using var client = new HttpClient();
        var result = await SessionImporter.ImportSessionAsync(
            client, _server.Url!, path, "s1", new SessionMetadata { Cwd = "/x" }, encodedCwd: null, TimeProvider.System,
            new SyncProgress<ImportProgress>(events.Add), redactionClock: RecordingBudgetStall.After(ClaudeLine(0)));

        await Assert.That(result.Held).IsTrue();
        await Assert.That(result.CompleteLines).IsEqualTo(1);
        await Assert.That(events.OfType<CaptureLineHeld>().Single()).IsEqualTo(new CaptureLineHeld("s1", null, 1));
        await Assert.That(_server.LogEntries.Single().RequestMessage.Body).Contains("\"line_numbers\":[0]");
    }

    /// <summary>An agent goes out ahead of the parent line that refers to it, so a line of the agent's held there stops the
    /// parent before that line, where the next import starts and sends the agent again.</summary>
    [Test]
    public async Task An_import_stopped_inside_a_subagent_resumes_at_the_parent_line_that_refers_to_it() {
        foreach (var route in new[] { "/hooks/transcript", "/hooks/subagent-start", "/hooks/subagent-stop" })
            _server.Given(Request.Create().WithPath(route).UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        var agentId = Guid.NewGuid().ToString("N");
        using var tmp = new TempDir();
        var sessionName = Guid.NewGuid().ToString("N");
        var sessionPath = tmp.PathTo($"{sessionName}.jsonl");
        string[] parent = [ClaudeLine(0), $$$"""{"type":"progress","data":{"type":"agent_progress","agentId":"{{{agentId}}}"}}""", ClaudeLine(2)];
        await File.WriteAllLinesAsync(sessionPath, parent);
        await File.WriteAllLinesAsync(tmp.CreateDir(sessionName, "subagents").PathTo($"agent-{agentId}.jsonl"), [ClaudeLine(10), ClaudeLine(11)]);

        using var client = new HttpClient();
        var result = await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata { Cwd = "/x" }, encodedCwd: null, TimeProvider.System,
            redactionClock: RecordingBudgetStall.After(parent[0], ClaudeLine(10)));

        await Assert.That(result.Held).IsTrue();
        await Assert.That(result.CompleteLines).IsEqualTo(1);
        await Assert.That(_server.LogEntries.Where(e => e.RequestMessage.Path == "/hooks/transcript").Select(e => e.RequestMessage.Body!.Contains(agentId)))
            .IsEquivalentTo([false, true], CollectionOrdering.Matching);
        await Assert.That(_server.LogEntries.Any(e => e.RequestMessage.Path == "/hooks/subagent-stop")).IsFalse();
    }

    [Test]
    public async Task SendTranscriptBatches_reports_a_batch_the_server_refuses_and_keeps_going() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(413));

        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 150).Select(_ => LineOf(10)));

        var events   = new List<ImportProgress>();
        var progress = new SyncProgress<ImportProgress>(events.Add);

        using var client = new HttpClient();
        await SessionImporter.SendTranscriptBatches(
            client, _server.Url!, sessionId: "s1", filePath: path,
            agentId: "agent-1", startLine: 0, progress: progress
        , time: TimeProvider.System);

        var dropped = events.OfType<BatchDropped>().ToList();
        await Assert.That(dropped.Count).IsEqualTo(2);
        await Assert.That(dropped[0]).IsEqualTo(new BatchDropped("s1", "agent-1", 0, 99, "HTTP 413"));
        await Assert.That(dropped[1]).IsEqualTo(new BatchDropped("s1", "agent-1", 100, 149, "HTTP 413"));
        await Assert.That(dropped[0].Message).IsEqualTo("subagent agent-1 lines 1-100 dropped: HTTP 413");
        await Assert.That(dropped[1].Message).IsEqualTo("subagent agent-1 lines 101-150 dropped: HTTP 413");
    }

    /// <summary>A one-session Claude or Codex import stops at the first batch the server refuses, so no later batch moves
    /// its watermark past the lost lines; an unfiltered one keeps going.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ImportSessionAsync_stops_at_a_refused_batch_only_when_asked(bool stopAtLoss) {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(413));

        using var tmp = TempDir.WithPathTo("s1.jsonl", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 150).Select(_ => LineOf(10)));

        var events   = new List<ImportProgress>();
        using var client = new HttpClient();
        Task Import() => SessionImporter.ImportSessionAsync(
            client, _server.Url!, path, sessionId: "s1", new SessionMetadata { Cwd = "/x" }, encodedCwd: null,
            TimeProvider.System, new SyncProgress<ImportProgress>(events.Add), stopAtLoss: stopAtLoss);

        if (stopAtLoss) await Assert.That(Import).Throws<SessionImporter.TranscriptDeliveryAbortedException>();
        else await Import();

        await Assert.That(events.OfType<BatchDropped>().Count()).IsEqualTo(stopAtLoss ? 1 : 2);
    }

    /// <summary>A one-session import stops at a refused subagent batch too: no later agent batch moves its watermark past
    /// the lost lines, and no subagent-stop marks the agent finished.</summary>
    [Test]
    public async Task ImportSessionAsync_stops_at_a_refused_subagent_batch_when_asked() {
        var agentId = Guid.NewGuid().ToString("N");
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .AtPriority(10)
            .RespondWith(Response.Create().WithStatusCode(200));
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost().WithBody(b => b is not null && b.Contains($"\"agent_id\":\"{agentId}\"")))
            .AtPriority(1)
            .RespondWith(Response.Create().WithStatusCode(413));
        _server.Given(Request.Create().WithPath("/hooks/subagent-start").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));
        _server.Given(Request.Create().WithPath("/hooks/subagent-stop").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        using var tmp = new TempDir();
        var sessionName = Guid.NewGuid().ToString("N");
        var sessionPath = tmp.PathTo($"{sessionName}.jsonl");
        var agentPath   = tmp.CreateDir(sessionName, "subagents").PathTo($"agent-{agentId}.jsonl");

        await File.WriteAllLinesAsync(sessionPath, [
            """{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"before"}}""",
            $$$"""{"type":"progress","data":{"type":"agent_progress","agentId":"{{{agentId}}}"}}""",
        ]);
        await File.WriteAllLinesAsync(agentPath, Enumerable.Range(0, 150).Select(_ => LineOf(10)));

        var events = new List<ImportProgress>();
        using var client = new HttpClient();
        Task Import() => SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, sessionId: "s1", new SessionMetadata { Cwd = "/x" }, encodedCwd: null,
            TimeProvider.System, new SyncProgress<ImportProgress>(events.Add), stopAtLoss: true);

        await Assert.That(Import).Throws<SessionImporter.TranscriptDeliveryAbortedException>();

        await Assert.That(events.OfType<BatchDropped>().Count(d => d.AgentId == agentId)).IsEqualTo(1);
        await Assert.That(_server.LogEntries.Count(e => e.RequestMessage.Path == "/hooks/subagent-stop")).IsEqualTo(0);
    }

    /// <summary>A skipped line is named as an editor counts it, like the other import warnings, while the record keeps
    /// the wire index.</summary>
    [Test]
    public async Task A_skipped_line_is_named_1_based() {
        var skipped = new LineSkipped("s1", null, LineNumber: 0, Bytes: 42);

        await Assert.That(skipped.Message).StartsWith("line 1 skipped: 42 bytes");
    }

    /// A Cursor 409 frontier can name a blank source line, which was never posted: the drop starts at
    /// the next line that was, and the accepted prefix counts as flushed.
    [Test]
    public async Task SendTranscriptBatches_starts_a_blocked_drop_at_a_line_that_was_sent() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(409).WithBody("""{"processed":40,"next_line_number":40,"blocked":"RetryBlocked"}"""));

        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 60).Select(i => i == 40 ? "" : LineOf(10)));

        var events   = new List<ImportProgress>();
        var progress = new SyncProgress<ImportProgress>(events.Add);

        using var client = new HttpClient();
        await Assert.ThrowsAsync<SessionImporter.TranscriptDeliveryAbortedException>(async () =>
            await SessionImporter.SendTranscriptBatches(
                client, _server.Url!, sessionId: "s1", filePath: path,
                agentId: null, startLine: 0, progress: progress, vendor: HarnessId.Cursor, time: TimeProvider.System));

        await Assert.That(events.OfType<BatchFlushed>().Sum(e => e.LinesAdded)).IsEqualTo(40);
        var dropped = events.OfType<BatchDropped>().Single();
        await Assert.That(dropped.FirstLineNumber).IsEqualTo(41);
        await Assert.That(dropped.LastLineNumber).IsEqualTo(59);
    }

    [Test]
    public async Task SendTranscriptBatches_names_the_refused_lines_for_a_strict_caller() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(413));

        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 5).Select(_ => LineOf(10)));

        using var client = new HttpClient();
        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () => {
            await SessionImporter.SendTranscriptBatches(
                client, _server.Url!, sessionId: "s1", filePath: path,
                agentId: null, startLine: 0, failOnError: true
            , time: TimeProvider.System);
        });

        await Assert.That(ex.Message).Contains("lines 1-5");
        await Assert.That(ex.Message).Contains("HTTP 413");
    }

    [Test]
    public async Task ImportSessionAsync_closes_a_main_transcript_batch_on_the_byte_budget() {
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        using var tmp = TempDir.WithPathTo("session.jsonl", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 3).Select(_ => LineOf(1_572_864)));

        var events   = new List<ImportProgress>();
        var progress = new SyncProgress<ImportProgress>(events.Add);

        using var client = new HttpClient();
        var result = await SessionImporter.ImportSessionAsync(
            client, _server.Url!, path, sessionId: "s1",
            new SessionMetadata { Cwd = "/x" }, encodedCwd: null,
            progress: progress
        , time: TimeProvider.System);

        await Assert.That(result.LinesSent).IsEqualTo(3);

        var flushes = events.OfType<BatchFlushed>().ToList();
        await Assert.That(flushes.Count).IsEqualTo(2);
        await Assert.That(flushes[0].LinesAdded).IsEqualTo(2);
        await Assert.That(flushes[1].LinesAdded).IsEqualTo(1);
        await Assert.That(flushes.All(f => f.AgentId == null)).IsTrue();
    }

    void ServeCanonical() {
        _server.Given(Request.Create().WithPath("/api/ingest/capabilities").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"canonical_format":1}"""));
        foreach (var path in new[] { "/hooks/transcript", CanonicalRoute.HttpPath, "/hooks/subagent-start", "/hooks/subagent-stop" })
            _server.Given(Request.Create().WithPath(path).UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
    }

    List<string> TranscriptPosts() =>
        [.. _server.LogEntries.Select(e => e.RequestMessage.Path).Where(p => p is "/hooks/transcript" or CanonicalRoute.HttpPath)];

    static string ClaudeLine(int n) =>
        $$$"""{"type":"user","uuid":"10000000-0000-4000-8000-{{{n:D12}}}","timestamp":"2026-11-16T08:00:{{{n:D2}}}Z","message":{"role":"user","content":"line {{{n}}}"}}""";

    [Test]
    public async Task A_claude_import_sends_the_session_and_its_subagents_canonical() {
        ServeCanonical();

        using var tmp = new TempDir();
        var sessionName = Guid.NewGuid().ToString("N");
        var agentId     = Guid.NewGuid().ToString("N");
        var sessionPath = tmp.PathTo($"{sessionName}.jsonl");
        var agentPath   = tmp.CreateDir(sessionName, "subagents").PathTo($"agent-{agentId}.jsonl");

        await File.WriteAllLinesAsync(sessionPath, [
            ClaudeLine(0),
            $$$"""{"type":"progress","data":{"type":"agent_progress","agentId":"{{{agentId}}}"}}""",
            ClaudeLine(2),
        ]);
        await File.WriteAllLinesAsync(agentPath, [ClaudeLine(10), ClaudeLine(11)]);

        using var client = new HttpClient();
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, sessionId: "s1", new SessionMetadata { Cwd = "/x" }, encodedCwd: null,
            TimeProvider.System, canonical: new IngestCapability(client, _server.Url!, TimeProvider.System));

        await Assert.That(TranscriptPosts().Distinct()).IsEquivalentTo([CanonicalRoute.HttpPath]);

        var agents = _server.LogEntries.Where(e => e.RequestMessage.Path == CanonicalRoute.HttpPath)
            .Select(e => JsonElement.Parse(e.RequestMessage.Body!).TryGetProperty("agent_id", out var a) ? a.GetString() : null);
        await Assert.That(agents.Distinct()).IsEquivalentTo([null, agentId]);
    }

    static string ClaudeReply(int n) =>
        $$$$"""{"type":"assistant","uuid":"10000000-0000-4000-8000-{{{{n:D12}}}}","parentUuid":"10000000-0000-4000-8000-{{{{n - 1:D12}}}}","timestamp":"2026-11-16T08:00:{{{{n:D2}}}}Z","message":{"model":"claude-x","content":[{"type":"text","text":"reply {{{{n}}}}"}],"usage":{"input_tokens":10,"output_tokens":5}}}""";

    /// <summary>Line 3 repeats line 2's usage, so only an import that projected the lines it resumes after knows the
    /// usage is not new.</summary>
    [Test]
    public async Task A_resumed_claude_import_sends_the_events_an_uninterrupted_one_sends() {
        ServeCanonical();

        string[] lines = [ClaudeLine(0), ClaudeReply(1), ClaudeReply(2), ClaudeReply(3)];
        using var tmp = TempDir.WithPathTo("session.jsonl", out var path);
        await File.WriteAllLinesAsync(path, lines);

        using var client = new HttpClient();
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, path, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System,
            canonical: new IngestCapability(client, _server.Url!, TimeProvider.System), startLine: 3, strict: true);

        var uninterrupted = CanonicalRoute.For("claude", "s1", null, true)!;
        uninterrupted.Encode(new() { SessionId = "s1", Lines = lines[..3], LineNumbers = [0, 1, 2] }, null, DateTimeOffset.UnixEpoch);
        uninterrupted.Acknowledged();
        var expected = uninterrupted.Encode(new() { SessionId = "s1", Lines = [lines[3]], LineNumbers = [3] }, null, DateTimeOffset.UnixEpoch);

        await Assert.That(TranscriptPosts()).IsEquivalentTo([CanonicalRoute.HttpPath]);
        var sent = JsonDocument.Parse(_server.LogEntries.Single(e => e.RequestMessage.Path == CanonicalRoute.HttpPath).RequestMessage.Body!);
        await Assert.That(sent.RootElement.GetProperty("events").GetRawText())
            .IsEqualTo(JsonSerializer.Serialize(expected.Events, CapacitorJsonContext.Default.CanonicalBatchEventArray));
    }

    /// <summary>A batch the server refused is not stored, so the route's projection has run past what the server holds:
    /// the batches after it go raw.</summary>
    [Test]
    public async Task A_lenient_import_sends_raw_after_a_canonical_batch_the_server_refused() {
        _server.Given(Request.Create().WithPath("/api/ingest/capabilities").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody("""{"canonical_format":1}"""));
        _server.Given(Request.Create().WithPath(CanonicalRoute.HttpPath).UsingPost()).RespondWith(Response.Create().WithStatusCode(500));
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost()).RespondWith(Response.Create().WithStatusCode(200));

        using var tmp = TempDir.WithPathTo("session.jsonl", out var path);
        await File.WriteAllLinesAsync(path, Enumerable.Range(0, 250).Select(n => ClaudeLine(n % 60)));

        var events = new List<ImportProgress>();
        using var client = new HttpClient();
        await SessionImporter.SendTranscriptBatches(
            client, _server.Url!, "s1", path, agentId: null, startLine: 0, TimeProvider.System,
            progress: new SyncProgress<ImportProgress>(events.Add),
            canonical: new IngestCapability(client, _server.Url!, TimeProvider.System));

        await Assert.That(string.Join(" ", TranscriptPosts())).IsEqualTo($"{CanonicalRoute.HttpPath} /hooks/transcript /hooks/transcript");
        await Assert.That(events.OfType<BatchDropped>().Count()).IsEqualTo(1);
    }

    static readonly string[] Rollout = [
        """{"timestamp":"2026-05-07T15:50:21.989Z","type":"session_meta","payload":{"id":"0199a000-0000-7000-8000-000000000001","cwd":"/x"}}""",
        """{"timestamp":"2026-05-07T15:50:22.989Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"go"}]}}""",
    ];

    async Task ImportRolloutAsync() {
        using var tmp = TempDir.WithPathTo("rollout.jsonl", out var path);
        await File.WriteAllLinesAsync(path, Rollout);

        using var client = new HttpClient();
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, path, sessionId: "s1", new SessionMetadata { Cwd = "/x" }, encodedCwd: null,
            TimeProvider.System, vendor: HarnessId.Codex, canonical: new IngestCapability(client, _server.Url!, TimeProvider.System));
    }

    [Test]
    public async Task A_codex_import_sends_canonical_batches_under_line_hash_ids() {
        ServeCanonical();

        await ImportRolloutAsync();

        await Assert.That(TranscriptPosts()).IsEquivalentTo([CanonicalRoute.HttpPath]);
        var sent = JsonElement.Parse(_server.LogEntries.Single(e => e.RequestMessage.Path == CanonicalRoute.HttpPath).RequestMessage.Body!);
        await Assert.That(sent.GetProperty("vendor").GetString()).IsEqualTo("codex");
        await Assert.That(sent.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("event_id").GetGuid())).IsEquivalentTo(
            [TranscriptIds.CodexRecord(Rollout[0]), TranscriptIds.CodexRecord(Rollout[1])], CollectionOrdering.Matching);
    }

    const string ParentId = "0199a000-0000-7000-8000-000000000001";
    const string ChildId  = "0199a000-0000-7000-8000-000000000003";

    static readonly string[] Child = [
        $$$"""{"timestamp":"2026-05-07T15:51:00.000Z","type":"session_meta","payload":{"id":"{{{ChildId}}}","parent_thread_id":"{{{ParentId}}}","thread_source":"subagent","agent_path":"/root/helper","cwd":"/x"}}""",
        """{"timestamp":"2026-05-07T15:51:01.000Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"help"}]}}""",
        """{"timestamp":"2026-05-07T15:51:02.000Z","type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"done"}]}}""",
        """{"timestamp":"2026-05-07T15:51:03.000Z","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":7,"reasoning_output_tokens":3},"model_context_window":258400}}}""",
    ];

    /// <returns>The one canonical batch the import sent for the child.</returns>
    async Task<JsonElement> ImportWithChildAsync() => (await ImportWithChildBatchesAsync()).Single();

    async Task<ImportResult> ImportParentAndChildAsync(
            TranscriptImportLedger? ledger = null, TimeProvider? redactionClock = null, string[]? parentLines = null, int startLine = 0,
            string[]? childLines = null, bool strict = false) {
        using var tmp = new TempDir();
        var day    = tmp.CreateDir("2026", "05", "07");
        var parent = day.PathTo($"rollout-2026-05-07T15-50-21-{ParentId}.jsonl");
        await File.WriteAllLinesAsync(parent, parentLines ?? Rollout);
        await File.WriteAllLinesAsync(day.PathTo($"rollout-2026-05-07T15-51-00-{ChildId}.jsonl"), childLines ?? Child);

        using var client = new HttpClient();

        return await SessionImporter.ImportSessionAsync(
            client, _server.Url!, parent, SessionIds.Canonical(ParentId)!, new SessionMetadata { Cwd = "/x" }, encodedCwd: null,
            TimeProvider.System, vendor: HarnessId.Codex, canonical: new IngestCapability(client, _server.Url!, TimeProvider.System),
            startLine: startLine, ledger: ledger, redactionClock: redactionClock, strict: strict);
    }

    /// <returns>Every canonical batch the imports so far sent for the child.</returns>
    async Task<JsonElement[]> ImportWithChildBatchesAsync(TranscriptImportLedger? ledger = null, string[]? childLines = null) {
        await ImportParentAndChildAsync(ledger, childLines: childLines);
        await Assert.That(TranscriptPosts().Distinct()).IsEquivalentTo([CanonicalRoute.HttpPath]);

        return CanonicalBatches(agent: true);
    }

    JsonElement[] CanonicalBatches(bool agent) => [
        .. _server.LogEntries.Where(e => e.RequestMessage.Path == CanonicalRoute.HttpPath)
            .Select(e => JsonElement.Parse(e.RequestMessage.Body!))
            .Where(b => (b.TryGetProperty("agent_id", out var a) && a.ValueKind == JsonValueKind.String) == agent),
    ];

    /// <summary>A collab child's rollout goes canonical as its parent's does, filed under the parent's session and the
    /// child's dashless id.</summary>
    [Test]
    public async Task A_codex_import_sends_its_subagents_rollout_canonical() {
        ServeCanonical();

        var sent = await ImportWithChildAsync();

        await Assert.That(sent.GetProperty("session_id").GetString()).IsEqualTo(SessionIds.Canonical(ParentId));
        await Assert.That(sent.GetProperty("agent_id").GetString()).IsEqualTo(SessionIds.Canonical(ChildId));
        await Assert.That(sent.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("event_id").GetGuid()).Take(2))
            .IsEquivalentTo([TranscriptIds.CodexRecord(Child[1]), TranscriptIds.CodexRecord(Child[2])], CollectionOrdering.Matching);
    }

    /// <summary>Serves <paramref name="line"/> as the child's watermark, or no content for <see cref="TranscriptImportLedger.NoLines"/>.</summary>
    void ServeChildWatermark(int line) =>
        _server.Given(Request.Create().WithPath($"/api/sessions/{SessionIds.Canonical(ParentId)}/last-line")
                .WithParam("agentId", SessionIds.Canonical(ChildId)!).UsingGet())
            .RespondWith(line == TranscriptImportLedger.NoLines
                ? Response.Create().WithStatusCode(204)
                : Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody($$"""{"last_line_number":{{line}}}"""));

    /// <summary>The server holds the child's first three lines, its last message among them. A child its last import marked
    /// delivered there resumes after them, and the usage on its next line restates nothing for the message, which its
    /// delivery may have stamped already. The watermark alone does not move an unmarked child, which starts over.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_codex_import_resumes_a_subagent_only_at_the_mark_its_last_import_left(bool marked) {
        ServeCanonical();
        ServeChildWatermark(2);
        using var config = new TempDir();
        var root = new ConfigRoot(config.Path, ManagedSource.None);
        if (marked) {
            var earlier = TranscriptImportLedger.Load(root);
            earlier.Record(_server.Url!, SessionIds.Canonical(ParentId)!, new TranscriptImportMark(3, 2, null), SessionIds.Canonical(ChildId));
            earlier.Save();
        }

        var sent = (await ImportWithChildBatchesAsync(TranscriptImportLedger.Load(root))).Single();

        CanonicalBatchEvent[] expected = marked ? [] : CanonicalRoute.For("codex", SessionIds.Canonical(ParentId)!, SessionIds.Canonical(ChildId), true)!
            .Encode(new() { SessionId = "s", Lines = Child, LineNumbers = [.. Enumerable.Range(0, Child.Length)] }, null, DateTimeOffset.UnixEpoch).Events;

        await Assert.That(sent.GetProperty("lines").GetArrayLength()).IsEqualTo(marked ? 1 : Child.Length);
        await Assert.That(sent.GetProperty("events").GetRawText())
            .IsEqualTo(JsonSerializer.Serialize(expected, CapacitorJsonContext.Default.CanonicalBatchEventArray));
    }

    /// <summary>The child's last message closes one batch and its usage opens the next. A live watcher that delivered the
    /// two together stamped the usage on the message, so the server's watermark is the message's line. Sent whole again,
    /// the child restates no usage for the message; nor does it when the server answers no line, since the child's mark
    /// says what it held.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_codex_subagent_sent_whole_again_restates_no_usage_for_a_message_the_server_held(bool answered) {
        ServeCanonical();
        using var config = new TempDir();
        var root = new ConfigRoot(config.Path, ManagedSource.None);
        if (answered) ServeChildWatermark(CodexBatchBoundary.MessageLine);
        else MarkChild(root, CodexBatchBoundary.MessageLine);

        var sent = await ImportWithChildBatchesAsync(TranscriptImportLedger.Load(root), CodexBatchBoundary.Rollout(Child[..2]));

        await Assert.That(sent.Select(b => b.GetProperty("lines").GetArrayLength())).IsEquivalentTo([100, 1], CollectionOrdering.Matching);
        await Assert.That(sent[1].GetProperty("events").GetArrayLength()).IsEqualTo(0);
    }

    /// <summary>A server that answers a lower watermark than the child's mark recorded, or a stream without a line, as after
    /// a restore, holds only that: the message this import stored past it gets its usage from the next batch as a backfill.</summary>
    [Test]
    [Arguments(50)]
    [Arguments(TranscriptImportLedger.NoLines)]
    public async Task A_codex_subagent_backfills_a_message_stored_past_a_lower_watermark_than_its_mark(int watermark) {
        ServeCanonical();
        using var config = new TempDir();
        var root = new ConfigRoot(config.Path, ManagedSource.None);
        ServeChildWatermark(watermark);
        MarkChild(root, CodexBatchBoundary.MessageLine);

        var sent = await ImportWithChildBatchesAsync(TranscriptImportLedger.Load(root), CodexBatchBoundary.Rollout(Child[..2]));

        await Assert.That(sent[1].GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()!))
            .IsEquivalentTo([CanonicalEventTypes.CodexUsageBackfilled], CollectionOrdering.Matching);
    }

    /// <summary>A child whose watermark the server fails to read is not started, so no start hook is left without its stop: a
    /// lenient import skips it and finishes the parent, a strict one fails.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_codex_subagent_whose_watermark_read_fails_is_not_started(bool strict) {
        ServeCanonical();
        _server.Given(Request.Create().WithPath($"/api/sessions/{SessionIds.Canonical(ParentId)}/last-line")
                .WithParam("agentId", SessionIds.Canonical(ChildId)!).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(503));
        using var config = new TempDir();
        var ledger = TranscriptImportLedger.Load(new ConfigRoot(config.Path, ManagedSource.None));

        if (strict) {
            await Assert.That(async () => await ImportParentAndChildAsync(ledger, strict: true)).Throws<HttpRequestException>();
        } else {
            var result = await ImportParentAndChildAsync(ledger);

            await Assert.That(result.AgentIds).IsEmpty();
            await Assert.That(result.CompleteLines).IsEqualTo(Rollout.Length);
        }

        await Assert.That(_server.LogEntries.Count(e => e.RequestMessage.Path == "/hooks/subagent-start")).IsEqualTo(0);
        await Assert.That(CanonicalBatches(agent: true)).IsEmpty();
    }

    void MarkChild(ConfigRoot root, int watermark) {
        var earlier = TranscriptImportLedger.Load(root);
        earlier.Record(_server.Url!, SessionIds.Canonical(ParentId)!, new TranscriptImportMark(watermark + 1, watermark, null), SessionIds.Canonical(ChildId));
        earlier.Save();
    }

    /// <summary>A resumed parent whose only lines left are blank, with a child stopped at a line it cannot redact in time:
    /// the next import starts the parent where this one did, so it comes back for the child.</summary>
    [Test]
    public async Task A_codex_import_stopped_inside_a_subagent_after_a_blank_parent_tail_resumes_the_parent_there() {
        ServeCanonical();

        var result = await ImportParentAndChildAsync(
            redactionClock: RecordingBudgetStall.After([.. Child[..2]]), parentLines: [.. Rollout, ""], startLine: Rollout.Length);

        await Assert.That(result.Held).IsTrue();
        await Assert.That(result.CompleteLines).IsEqualTo(Rollout.Length);
    }

    /// <summary>A server that takes canonical batches but not Codex's refuses the first, and the rollout goes raw.</summary>
    [Test]
    public async Task A_codex_import_goes_raw_when_the_server_refuses_codex_batches() {
        _server.Given(Request.Create().WithPath("/api/ingest/capabilities").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody("""{"canonical_format":1,"canonical_vendors":["claude","opencode"]}"""));
        _server.Given(Request.Create().WithPath(CanonicalRoute.HttpPath).UsingPost())
            .RespondWith(Response.Create().WithStatusCode(422).WithHeader("Content-Type", "application/json")
                .WithBody("""{"error":"canonical_unsupported","reason":"vendor"}"""));
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost()).RespondWith(Response.Create().WithStatusCode(200));

        await ImportRolloutAsync();

        await Assert.That(string.Join(" ", TranscriptPosts())).IsEqualTo($"{CanonicalRoute.HttpPath} /hooks/transcript");
        var raw = JsonElement.Parse(_server.LogEntries.Single(e => e.RequestMessage.Path == "/hooks/transcript").RequestMessage.Body!);
        await Assert.That(raw.GetProperty("lines").EnumerateArray().Select(l => l.GetString()!)).IsEquivalentTo(Rollout, CollectionOrdering.Matching);
    }
}
