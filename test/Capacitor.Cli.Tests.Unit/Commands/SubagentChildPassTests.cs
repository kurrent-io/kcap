using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// Claude subagents resume where their last delivery was marked, on a Partial resume and in the child-only pass over
/// sessions the server holds in full, which is what retries a subagent a first import failed to deliver. A subagent
/// the server holds to its last line sends no lines; an unmarked one it holds less of starts over.
/// </summary>
public class SubagentChildPassTests : IDisposable {
    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    [TempDir] public required TempDir Tmp { get; init; }

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    const string Held    = "aaaaaaaaaaaaaaaa";
    const string Partial = "bbbbbbbbbbbbbbbb";
    const string Lost    = "cccccccccccccccc";

    static readonly DateTime LongAgo = DateTime.UtcNow.AddHours(-1);

    /// <summary>A parent whose line 1 references every agent, each with a three-line transcript written an hour ago.</summary>
    async Task<string> WriteSessionAsync(params string[] agents) {
        var name        = Guid.NewGuid().ToString("N");
        var sessionPath = Tmp.PathTo($"{name}.jsonl");
        var agentsDir   = Tmp.CreateDir(name, "subagents");

        await File.WriteAllLinesAsync(sessionPath, [
            """{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"p0"}}""",
            .. agents.Select(a => $$$"""{"type":"progress","data":{"type":"agent_progress","agentId":"{{{a}}}"}}"""),
            """{"type":"user","timestamp":"2026-03-15T10:00:02Z","message":{"content":"p2"}}""",
        ]);

        foreach (var agent in agents) {
            var path = agentsDir.PathTo($"agent-{agent}.jsonl");
            await File.WriteAllLinesAsync(path, Enumerable.Range(0, 3).Select(i =>
                $$$"""{"type":"user","timestamp":"2026-03-15T10:00:0{{{i}}}Z","message":{"content":"a{{{i}}}"}}"""));
            File.SetLastWriteTimeUtc(path, LongAgo);
        }

        return sessionPath;
    }

    void StubHooks(params string[] refusedAgents) {
        foreach (var path in new[] { "/hooks/transcript", "/hooks/subagent-start", "/hooks/subagent-stop" })
            _server.Given(Request.Create().WithPath(path).UsingPost()).AtPriority(5).RespondWith(Response.Create().WithStatusCode(200));
        foreach (var agent in refusedAgents) {
            _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost().WithBody(new JsonPartialMatcher($$"""{"agent_id":"{{agent}}"}""")))
                .AtPriority(1).RespondWith(Response.Create().WithStatusCode(503));
        }
    }

    /// <summary>What the server holds for each agent: a watermark, or nothing (204).</summary>
    void StubWatermarks(string sessionId, IReadOnlyDictionary<string, int?> held) {
        foreach (var (agent, line) in held) {
            var response = line is { } n
                ? Response.Create().WithStatusCode(200).WithBody($$"""{"last_line_number":{{n}}}""")
                : Response.Create().WithStatusCode(204);
            _server.Given(Request.Create().WithPath($"/api/sessions/{sessionId}/last-line").WithParam("agentId", agent).UsingGet())
                .RespondWith(response);
        }
    }

    List<JsonNode> Bodies(string path) =>
        [.. _server.FindLogEntries(Request.Create().WithPath(path).UsingPost()).Select(e => JsonNode.Parse(e.RequestMessage.Body!)!)];

    List<int> AgentLines(string agentId) =>
        [.. Bodies("/hooks/transcript").Where(b => b["agent_id"]?.GetValue<string>() == agentId)
            .SelectMany(b => b["line_numbers"]!.AsArray().Select(n => n!.GetValue<int>()))];

    List<string> Agents(string path) => [.. Bodies(path).Select(b => b["agent_id"]!.GetValue<string>())];

    SubagentWatermarks Watermarks(HttpClient client) => new(client, _server.Url!, TimeProvider.System, TranscriptImportLedger.Load(Config.Root));

    Task<int> ChildPassAsync(HttpClient client, string sessionPath, SubagentWatermarks watermarks, IProgress<ImportProgress>? progress = null) =>
        SessionImporter.ImportChildrenAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System, HarnessId.Claude,
            canonical: null, watermarks, giveUpOnRefusal: null, codexDescendants: null, progress, CancellationToken.None);

    /// <summary>A resume sends a subagent its last import marked from that mark, and starts an unmarked one over, however
    /// much of it the server holds: the server's watermark cannot say whether it took a tail that produced no event.</summary>
    [Test]
    public async Task A_resume_sends_a_marked_subagent_from_its_mark_and_starts_an_unmarked_one_over() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Held, Partial, Lost);
        StubWatermarks("s1", new Dictionary<string, int?> { [Held] = 1, [Partial] = 2, [Lost] = null });
        var ledger = TranscriptImportLedger.Load(Config.Root);
        ledger.Record(_server.Url!, "s1", new TranscriptImportMark(2, 1), Held);
        ledger.Save();

        using var client = new HttpClient();
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System,
            startLine: 1, strict: true, ledger: TranscriptImportLedger.Load(Config.Root));

        await Assert.That(AgentLines(Held)).IsEquivalentTo([2]);
        await Assert.That(AgentLines(Partial)).IsEquivalentTo([0, 1, 2]);
        await Assert.That(AgentLines(Lost)).IsEquivalentTo([0, 1, 2]);
        await Assert.That(Agents("/hooks/subagent-stop")).IsEquivalentTo([Held, Partial, Lost]);
    }

    [Test]
    public async Task The_child_pass_sends_lines_only_of_the_subagents_the_server_lacks_lines_of() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Held, Partial, Lost);
        StubWatermarks("s1", new Dictionary<string, int?> { [Held] = 2, [Partial] = 0, [Lost] = null });

        using var client = new HttpClient();
        var delivered = await ChildPassAsync(client, sessionPath, Watermarks(client));

        await Assert.That(delivered).IsEqualTo(2);
        await Assert.That(AgentLines(Held)).IsEmpty();
        // Unmarked, so it starts over: the server's watermark cannot say whether it took a tail that produced no event.
        await Assert.That(AgentLines(Partial)).IsEquivalentTo([0, 1, 2]);
        await Assert.That(AgentLines(Lost)).IsEquivalentTo([0, 1, 2]);
        await Assert.That(Bodies("/hooks/transcript").All(b => b["agent_id"] is not null)).IsTrue();
        // Nothing marked the held subagent's delivery finished, so its stop goes too, in case that was the post lost.
        await Assert.That(Agents("/hooks/subagent-stop")).IsEquivalentTo([Held, Partial, Lost]);
    }

    /// <summary>A pass over every loaded session's subagents runs on every import, so one whose delivery was marked
    /// costs no request at all the next time.</summary>
    [Test]
    public async Task A_subagent_marked_delivered_is_passed_over_without_asking_the_server() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Held, Lost);
        StubWatermarks("s1", new Dictionary<string, int?> { [Held] = 2, [Lost] = null });

        using var client = new HttpClient();
        var first = TranscriptImportLedger.Load(Config.Root);
        await ChildPassAsync(client, sessionPath, new SubagentWatermarks(client, _server.Url!, TimeProvider.System, first));
        await first.ConfirmAsync(client, TimeProvider.System, CancellationToken.None);
        first.Save();

        _server.ResetLogEntries();
        var delivered = await ChildPassAsync(client, sessionPath, Watermarks(client));

        await Assert.That(delivered).IsEqualTo(0);
        await Assert.That(_server.LogEntries).IsEmpty();
    }

    [Test]
    public async Task A_subagent_that_grew_since_its_mark_sends_only_its_new_lines() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Held);
        StubWatermarks("s1", new Dictionary<string, int?> { [Held] = 2 });

        using var client = new HttpClient();
        var ledger = TranscriptImportLedger.Load(Config.Root);
        await ChildPassAsync(client, sessionPath, new SubagentWatermarks(client, _server.Url!, TimeProvider.System, ledger));
        ledger.Save();

        var child = Path.Combine(Path.ChangeExtension(sessionPath, null), "subagents", $"agent-{Held}.jsonl");
        await File.AppendAllTextAsync(child, """{"type":"user","timestamp":"2026-03-15T10:00:09Z","message":{"content":"a3"}}""" + "\n");
        File.SetLastWriteTimeUtc(child, LongAgo);
        _server.ResetLogEntries();

        await Assert.That(await ChildPassAsync(client, sessionPath, Watermarks(client))).IsEqualTo(1);
        await Assert.That(AgentLines(Held)).IsEquivalentTo([3]);
    }

    /// <summary>A failed subagent is named and left for a later import; the others still go.</summary>
    [Test]
    public async Task A_subagent_the_child_pass_cannot_deliver_is_reported_and_the_rest_still_go() {
        StubHooks(refusedAgents: Partial);
        var sessionPath = await WriteSessionAsync(Partial, Lost);
        StubWatermarks("s1", new Dictionary<string, int?> { [Partial] = null, [Lost] = null });
        var warnings = new List<ImportWarning>();

        using var client = new HttpClient();
        var delivered = await ChildPassAsync(client, sessionPath, Watermarks(client), new OnProgress(p => { if (p is ImportWarning w) warnings.Add(w); }));

        await Assert.That(delivered).IsEqualTo(1);
        await Assert.That(Agents("/hooks/subagent-stop")).IsEquivalentTo([Lost]);
        var warning = (SubagentNotDelivered)warnings.Single();
        await Assert.That(warning.AgentId).IsEqualTo(Partial);
    }

    /// <summary>All of a subagent's lines can land and its stop still fail. The next pass finds the lines held and posts
    /// the stop; once that lands the subagent costs nothing more.</summary>
    [Test]
    public async Task A_stop_the_child_pass_lost_is_posted_by_the_next_pass() {
        StubHooks();
        _server.Given(Request.Create().WithPath("/hooks/subagent-stop").UsingPost()).AtPriority(1).RespondWith(Response.Create().WithStatusCode(400));
        var sessionPath = await WriteSessionAsync(Lost);
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });
        var warnings = new List<ImportWarning>();

        using var client = new HttpClient();
        await ChildPassAsync(client, sessionPath, Watermarks(client), new OnProgress(p => { if (p is ImportWarning w) warnings.Add(w); }));
        await Assert.That(((SubagentNotDelivered)warnings.Single()).AgentId).IsEqualTo(Lost);

        _server.ResetMappings();
        _server.ResetLogEntries();
        StubHooks();
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = 2 });
        var ledger = TranscriptImportLedger.Load(Config.Root);
        await ChildPassAsync(client, sessionPath, new SubagentWatermarks(client, _server.Url!, TimeProvider.System, ledger));
        ledger.Save();

        await Assert.That(AgentLines(Lost)).IsEmpty();
        await Assert.That(Agents("/hooks/subagent-stop")).IsEquivalentTo([Lost]);

        _server.ResetLogEntries();
        await ChildPassAsync(client, sessionPath, Watermarks(client));
        await Assert.That(_server.LogEntries).IsEmpty();
    }

    /// <summary>
    /// A first import goes on past a lost batch, but a later batch of the same subagent would move the server's watermark
    /// past the hole and the child pass would never fill it. A tracked subagent stops at the loss, without its stop, and
    /// the child pass resumes it from there.
    /// </summary>
    [Test]
    public async Task A_new_import_stops_a_subagent_at_its_first_lost_batch_for_the_child_pass_to_resume() {
        StubHooks();
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost().WithBody(new JsonPartialMatcher($$"""{"agent_id":"{{Lost}}","line_numbers":[100]}""")))
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(503));
        var sessionPath = await WriteSessionAsync(Lost);
        var child = Path.Combine(Path.ChangeExtension(sessionPath, null), "subagents", $"agent-{Lost}.jsonl");
        await File.WriteAllLinesAsync(child, Enumerable.Range(0, 250).Select(i =>
            $$$"""{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"a{{{i}}}"}}"""));
        File.SetLastWriteTimeUtc(child, LongAgo);

        using var client = new HttpClient();
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System, ledger: TranscriptImportLedger.Load(Config.Root));

        await Assert.That(AgentLines(Lost).Max()).IsLessThan(200);
        await Assert.That(Agents("/hooks/subagent-stop")).IsEmpty();
        await Assert.That(ParentLines()).IsEquivalentTo([0, 1, 2]);
    }

    /// <summary>A server answers 200 for a batch whose lines it failed to store unless the batch asks it to refuse. A
    /// tracked subagent's batches ask, so a first import stops it at such a batch, unmarked and without its stop, while
    /// the parent still goes.</summary>
    [Test]
    public async Task A_first_import_stops_a_tracked_subagent_at_a_batch_the_server_could_not_store() {
        StubHooks();
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost()
                .WithBody(new JsonPartialMatcher($$"""{"agent_id":"{{Lost}}","strict":true}""")))
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(500).WithBody("""{"processed":2,"failed":1}"""));
        var sessionPath = await WriteSessionAsync(Lost);
        var warnings = new List<ImportWarning>();

        using var client = new HttpClient();
        var ledger = TranscriptImportLedger.Load(Config.Root);
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System,
            new OnProgress(p => { if (p is ImportWarning w) warnings.Add(w); }), ledger: ledger);
        ledger.Save();

        await Assert.That(Agents("/hooks/subagent-stop")).IsEmpty();
        await Assert.That(((SubagentNotDelivered)warnings.Single()).AgentId).IsEqualTo(Lost);
        await Assert.That(ParentLines()).IsEquivalentTo([0, 1, 2]);
        await Assert.That(TranscriptImportLedger.Load(Config.Root).CoversSubagent(_server.Url!, "s1", Lost, 3)).IsFalse();
    }

    /// <summary>A first import carries on past a failed subagent-start, so the subagent is left for the child pass to
    /// start again rather than marked delivered.</summary>
    [Test]
    public async Task A_subagent_whose_start_failed_in_a_new_import_is_left_for_the_child_pass() {
        StubHooks();
        _server.Given(Request.Create().WithPath("/hooks/subagent-start").UsingPost()).AtPriority(1).RespondWith(Response.Create().WithStatusCode(400));
        var sessionPath = await WriteSessionAsync(Lost);

        using var client = new HttpClient();
        var ledger = TranscriptImportLedger.Load(Config.Root);
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System,
            ledger: ledger);
        ledger.Save();

        _server.ResetMappings();
        _server.ResetLogEntries();
        StubHooks();
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = 2 });
        await ChildPassAsync(client, sessionPath, Watermarks(client));

        await Assert.That(Agents("/hooks/subagent-start")).IsEquivalentTo([Lost]);
    }

    /// <summary>Giving up on a subagent's lines is marked only once its stop lands; a stop that failed after giving up
    /// goes again on the next pass, and after that the subagent costs nothing more.</summary>
    [Test]
    public async Task An_abandoned_subagent_keeps_its_stop_retryable_until_it_lands() {
        StubHooks();
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost().WithBody(new JsonPartialMatcher($$"""{"agent_id":"{{Lost}}"}""")))
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(500).WithBody("""{"processed":0,"failed":1}"""));
        _server.Given(Request.Create().WithPath("/hooks/subagent-stop").UsingPost()).AtPriority(1).RespondWith(Response.Create().WithStatusCode(400));
        var sessionPath = await WriteSessionAsync(Lost);
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });

        using var client = new HttpClient();
        Task<int> Pass(SubagentWatermarks watermarks) => SessionImporter.ImportChildrenAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System, HarnessId.Claude,
            canonical: null, watermarks, giveUpOnRefusal: _ => true, codexDescendants: null, progress: null, CancellationToken.None);

        var first = TranscriptImportLedger.Load(Config.Root);
        await Pass(new SubagentWatermarks(client, _server.Url!, TimeProvider.System, first));
        first.Save();

        _server.ResetMappings();
        _server.ResetLogEntries();
        StubHooks();
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });
        var second = TranscriptImportLedger.Load(Config.Root);
        await Pass(new SubagentWatermarks(client, _server.Url!, TimeProvider.System, second));
        second.Save();
        await Assert.That(Agents("/hooks/subagent-stop")).IsEquivalentTo([Lost]);

        _server.ResetLogEntries();
        await Pass(Watermarks(client));
        await Assert.That(_server.LogEntries).IsEmpty();
    }

    List<int> ParentLines() =>
        [.. Bodies("/hooks/transcript").Where(b => b["agent_id"] is null)
            .SelectMany(b => b["line_numbers"]!.AsArray().Select(n => n!.GetValue<int>()))];

    /// <summary>A mark taken before a subagent's stop, at a redaction checkpoint or by an earlier import, does not say its
    /// delivery finished: the pass still posts its hooks once, and passes over it only after that.</summary>
    [Test]
    public async Task A_mark_taken_before_the_stop_does_not_let_the_pass_skip_the_subagent() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Held);
        StubWatermarks("s1", new Dictionary<string, int?> { [Held] = 2 });
        var earlier = TranscriptImportLedger.Load(Config.Root);
        earlier.Record(_server.Url!, "s1", new TranscriptImportMark(3, 2), Held);
        earlier.Save();

        using var client = new HttpClient();
        var ledger = TranscriptImportLedger.Load(Config.Root);
        await ChildPassAsync(client, sessionPath, new SubagentWatermarks(client, _server.Url!, TimeProvider.System, ledger));
        ledger.Save();

        await Assert.That(AgentLines(Held)).IsEmpty();
        await Assert.That(Agents("/hooks/subagent-stop")).IsEquivalentTo([Held]);

        _server.ResetLogEntries();
        await ChildPassAsync(client, sessionPath, Watermarks(client));
        await Assert.That(_server.LogEntries).IsEmpty();
    }

    /// <summary>A subagent that writes again while the pass sends its lines may be running: it gets no stop and no mark,
    /// so a later pass finishes it.</summary>
    [Test]
    public async Task The_child_pass_posts_no_stop_to_a_subagent_that_wrote_while_its_lines_went() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Lost);
        var child = Path.Combine(Path.ChangeExtension(sessionPath, null), "subagents", $"agent-{Lost}.jsonl");
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });

        using var client = new HttpClient();
        await ChildPassAsync(client, sessionPath, Watermarks(client),
            new OnProgress(p => { if (p is SubagentStarted) File.SetLastWriteTimeUtc(child, DateTime.UtcNow); }));

        await Assert.That(AgentLines(Lost)).IsEquivalentTo([0, 1, 2]);
        await Assert.That(Agents("/hooks/subagent-stop")).IsEmpty();
        await Assert.That(TranscriptImportLedger.Load(Config.Root).CoversSubagent(_server.Url!, "s1", Lost, 3)).IsFalse();
    }

    /// <summary>A tracked subagent is marked only once its hooks are recorded, so even a first import asks the server to
    /// refuse a lifecycle write it failed to record rather than answer 200.</summary>
    [Test]
    public async Task A_first_import_asks_the_server_to_refuse_a_tracked_subagent_hook_it_failed_to_record() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Lost);

        using var client = new HttpClient();
        await SessionImporter.ImportSessionAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System,
            ledger: TranscriptImportLedger.Load(Config.Root));

        await Assert.That(Bodies("/hooks/subagent-start").Concat(Bodies("/hooks/subagent-stop"))
            .All(b => b["strict"]?.GetValue<bool>() == true)).IsTrue();
    }

    /// <summary>An unreadable subagent transcript is not an empty one: the pass names it and leaves it for a later
    /// import, and a resume fails rather than finish the parent without its lines.</summary>
    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task An_unreadable_subagent_transcript_is_reported_not_taken_for_empty() {
        Skip.When(OperatingSystem.IsWindows() || Environment.UserName == "root", "file modes are not enforced");
        StubHooks();
        var sessionPath = await WriteSessionAsync(Lost);
        var child = Path.Combine(Path.ChangeExtension(sessionPath, null), "subagents", $"agent-{Lost}.jsonl");
        File.SetUnixFileMode(child, UnixFileMode.None);
        File.SetLastWriteTimeUtc(child, LongAgo);
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });
        var warnings = new List<ImportWarning>();

        try {
            using var client = new HttpClient();
            await ChildPassAsync(client, sessionPath, Watermarks(client), new OnProgress(p => { if (p is ImportWarning w) warnings.Add(w); }));
            await Assert.That(((SubagentNotDelivered)warnings.Single()).AgentId).IsEqualTo(Lost);

            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await SessionImporter.ImportSessionAsync(
                client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System,
                startLine: 1, strict: true, ledger: TranscriptImportLedger.Load(Config.Root)));
            await Assert.That(Bodies("/hooks/subagent-stop")).IsEmpty();
        } finally {
            File.SetUnixFileMode(child, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>Giving up on a subagent covers only the batch the server refused. Its later lines never went, so a later
    /// pass sends them.</summary>
    [Test]
    public async Task Giving_up_on_a_refused_batch_leaves_the_lines_after_it_for_a_later_pass() {
        StubHooks();
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost()
                .WithBody(new JsonPartialMatcher($$"""{"agent_id":"{{Lost}}","line_numbers":[0]}""")))
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(500).WithBody("""{"processed":0,"failed":1}"""));
        var sessionPath = await WriteSessionAsync(Lost);
        var child = Path.Combine(Path.ChangeExtension(sessionPath, null), "subagents", $"agent-{Lost}.jsonl");
        await File.WriteAllLinesAsync(child, Enumerable.Range(0, 250).Select(i =>
            $$$"""{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"a{{{i}}}"}}"""));
        File.SetLastWriteTimeUtc(child, LongAgo);
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });

        using var client = new HttpClient();
        Task<int> Pass(TranscriptImportLedger ledger) => SessionImporter.ImportChildrenAsync(
            client, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System, HarnessId.Claude,
            canonical: null, new SubagentWatermarks(client, _server.Url!, TimeProvider.System, ledger), giveUpOnRefusal: _ => true,
            codexDescendants: null, progress: null, CancellationToken.None);

        var first = TranscriptImportLedger.Load(Config.Root);
        await Pass(first);
        first.Save();
        await Assert.That(AgentLines(Lost).Max()).IsLessThan(100);

        _server.ResetMappings();
        _server.ResetLogEntries();
        StubHooks();
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });
        await Pass(TranscriptImportLedger.Load(Config.Root));

        await Assert.That(AgentLines(Lost)).IsEquivalentTo(Enumerable.Range(100, 150));
    }

    /// <summary>A give-up covers only the lines that were complete before the refused batch was read. A record its writer
    /// finished while that batch was posted is sent by the next pass.</summary>
    [Test]
    public async Task A_record_finished_while_its_refused_batch_was_posted_is_sent_by_the_next_pass() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Lost);
        var child = Path.Combine(Path.ChangeExtension(sessionPath, null), "subagents", $"agent-{Lost}.jsonl");
        await File.WriteAllTextAsync(child, string.Join("\n", Enumerable.Range(0, 3).Select(i =>
            $$$"""{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"a{{{i}}}"}}""")));
        File.SetLastWriteTimeUtc(child, LongAgo);
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost().WithBody(new JsonPartialMatcher($$"""{"agent_id":"{{Lost}}"}""")))
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(500).WithBody("""{"processed":0,"failed":1}"""));
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });

        // The writer finishes the record while the batch holding it is on its way to the server.
        using var finishing = new HttpClient(new FinishOnTranscriptPost(child));
        using var client    = new HttpClient();
        Task<int> Pass(HttpClient http, TranscriptImportLedger ledger) => SessionImporter.ImportChildrenAsync(
            http, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System, HarnessId.Claude,
            canonical: null, new SubagentWatermarks(http, _server.Url!, TimeProvider.System, ledger), giveUpOnRefusal: _ => true,
            codexDescendants: null, progress: null, CancellationToken.None);

        // A resume, which posts the stop whatever the file did; the child-only pass would leave a child that just wrote alone.
        var first = TranscriptImportLedger.Load(Config.Root);
        await SessionImporter.ImportSessionAsync(
            finishing, _server.Url!, sessionPath, "s1", new SessionMetadata(), encodedCwd: null, TimeProvider.System,
            startLine: 1, strict: true, ledger: first, giveUpOnRefusal: _ => true);
        first.Save();
        await Assert.That(Agents("/hooks/subagent-stop")).IsEquivalentTo([Lost]);

        _server.ResetMappings();
        _server.ResetLogEntries();
        StubHooks();
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });
        File.SetLastWriteTimeUtc(child, LongAgo);
        await Pass(client, TranscriptImportLedger.Load(Config.Root));

        await Assert.That(AgentLines(Lost)).IsEquivalentTo([2]);
    }

    sealed class FinishOnTranscriptPost(string path) : DelegatingHandler(new HttpClientHandler()) {
        bool _finished;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            if (!_finished && request.RequestUri?.AbsolutePath == "/hooks/transcript") {
                File.AppendAllText(path, "\n");
                _finished = true;
            }

            return base.SendAsync(request, ct);
        }
    }

    /// <summary>A subagent written moments ago may still be running, and an imported stop would end it early.</summary>
    [Test]
    public async Task The_child_pass_leaves_a_subagent_still_being_written_to_the_live_recorder() {
        StubHooks();
        var sessionPath = await WriteSessionAsync(Lost);
        File.SetLastWriteTimeUtc(Path.Combine(Path.ChangeExtension(sessionPath, null), "subagents", $"agent-{Lost}.jsonl"), DateTime.UtcNow);
        StubWatermarks("s1", new Dictionary<string, int?> { [Lost] = null });

        using var client = new HttpClient();
        await Assert.That(await ChildPassAsync(client, sessionPath, Watermarks(client))).IsEqualTo(0);
        await Assert.That(_server.LogEntries).IsEmpty();
    }

    sealed class OnProgress(Action<ImportProgress> action) : IProgress<ImportProgress> {
        public void Report(ImportProgress progress) => action(progress);
    }
}
