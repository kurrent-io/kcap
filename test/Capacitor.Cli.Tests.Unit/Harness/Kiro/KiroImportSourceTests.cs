using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Harness.Kiro;
using Capacitor.Cli.Recording.PrDetection;

using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
namespace Capacitor.Cli.Tests.Unit.Harness.Kiro;

/// <summary>
/// Covers <see cref="KiroImportSource"/> discovery from <c>~/.kiro/sessions/cli</c>
/// (the <c>{id}.jsonl</c> + sibling <c>{id}.json</c> pair) and the import-relevance
/// line filter that keeps the watermark in sync with the server normalizer.
/// </summary>
public class KiroImportSourceTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempDir] public required TempDir Tmp { get; init; }

    const string Dashed = "5f6c2b1a-9e3d-4a7c-bb12-1c2d3e4f5a6b";

    [Test]
    public async Task discovery_reads_jsonl_and_sibling_json_metadata() {
        Tmp.CreateFile($"{Dashed}.jsonl",
            """{"version":"v1","kind":"Prompt","data":{"message_id":"m1","content":[{"kind":"text","data":"hi"}]}}""" + "\n");
        Tmp.CreateFile($"{Dashed}.json",
            """{"cwd":"/work","title":"Hi there","created_at":"2026-06-17T10:30:00Z","session_state":{"rts_model_state":{"model_info":{"model_id":"auto"}}}}""");

        var src = new KiroImportSource(Config.Root, Tmp.Path, new KiroCrewPaths(Tmp.Path, null), router: new GitProviderRouter(), time: TimeProvider.System);
        await Assert.That(src.IsAvailable).IsTrue();

        var found = await src.DiscoverAsync(new DiscoveryFilters(null, null, null, 1), CancellationToken.None);

        await Assert.That(found.Count).IsEqualTo(1);
        var s = found[0];
        await Assert.That(s.SessionId).IsEqualTo(Dashed.Replace("-", ""));
        await Assert.That(s.Vendor).IsEqualTo(HarnessId.Kiro);
        await Assert.That(s.Cwd).IsEqualTo("/work");
        await Assert.That(s.SourceMeta["DashedSessionId"]).IsEqualTo(Dashed);
        await Assert.That(s.SourceMeta["Model"]).IsEqualTo("auto");
        await Assert.That(s.SourceMeta["Title"]).IsEqualTo("Hi there");
    }

    [Test]
    public async Task discovery_session_filter_matches_dashless_id() {
        Tmp.CreateFile($"{Dashed}.jsonl", "{}\n");

        var src = new KiroImportSource(Config.Root, Tmp.Path, new KiroCrewPaths(Tmp.Path, null), router: new GitProviderRouter(), time: TimeProvider.System);

        var match = await src.DiscoverAsync(new DiscoveryFilters(null, Dashed.Replace("-", ""), null, 1), CancellationToken.None);
        await Assert.That(match.Count).IsEqualTo(1);

        var miss = await src.DiscoverAsync(new DiscoveryFilters(null, "ffffffffffffffffffffffffffffffff", null, 1), CancellationToken.None);
        await Assert.That(miss.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"version":"v1","kind":"Prompt","data":{}}""", true)]
    [Arguments("""{"version":"v1","kind":"AssistantMessage","data":{}}""", true)]
    [Arguments("""{"version":"v1","kind":"ToolResults","data":{}}""", true)]
    [Arguments("""{"version":"v1","kind":"Thinking","data":{}}""", false)]
    [Arguments("""{"id":"u1","payload":{"type":"user","content":"hi"}}""", true)]
    [Arguments("""{"id":"a1","payload":{"type":"assistant","content":"hello","operationType":"Say"}}""", true)]
    [Arguments("""{"id":"c1","payload":{"type":"tool_call","toolCallId":"call_1","toolName":"read_file"}}""", true)]
    [Arguments("""{"id":"r1","payload":{"type":"tool_result","toolCallId":"call_1","content":"x"}}""", true)]
    [Arguments("""{"id":"a0","payload":{"type":"assistant","content":"...","operationType":"Reasoning"}}""", false)]
    [Arguments("""{"id":"t1","payload":{"type":"turn_end","turnId":"t1"}}""", false)]
    [Arguments("""{"id":"t1-usage","payload":{"type":"usage_summary","turnId":"t1","promptTurnSummaries":[{"unit":"credit","usage":0.5}]}}""", true)]
    [Arguments("""{"id":"t1-usage","payload":{"type":"usage_summary","turnId":"t1","promptTurnSummaries":[]}}""", false)]
    [Arguments("not json", false)]
    public async Task is_import_relevant_line(string line, bool expected) {
        await Assert.That(KiroImportSource.IsImportRelevantLine(line)).IsEqualTo(expected);
    }

    /// <summary>The usage sidecar is Kiro's own file; the read must not deny it write access (mandatory on Windows).</summary>
    [Test]
    public async Task Usage_sidecar_reads_while_a_writer_holds_it() {
        var path = Tmp.CreateFile($"{Dashed}.json", """{"title":"live"}""");

        await using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        await Assert.That(KiroImportSource.SafeReadText(path)).IsEqualTo("""{"title":"live"}""");
    }

    /// <summary>The lifecycle bodies go to the server as written, so their bytes, property order included, are pinned.</summary>
    [Test]
    public async Task import_posts_lifecycle_payloads_byte_for_byte() {
        Tmp.CreateFile($"{Dashed}.jsonl",
            """{"version":"v1","kind":"Prompt","data":{"message_id":"m1","content":[{"kind":"text","data":"hi"}]}}""" + "\n");
        Tmp.CreateFile($"{Dashed}.json",
            """{"cwd":"/work","created_at":"2026-06-17T10:30:00Z","updated_at":"2026-06-17T10:45:00Z","session_state":{"rts_model_state":{"model_info":{"model_id":"auto"}}}}""");

        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).RespondWith(Response.Create().WithStatusCode(404));
        server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        using var client = new HttpClient();

        var source     = new KiroImportSource(Config.Root, Tmp.Path, new KiroCrewPaths(Tmp.Path, null), router: new GitProviderRouter(), time: TimeProvider.System);
        var discovered = await source.DiscoverAsync(new DiscoveryFilters(null, null, null, 0), CancellationToken.None);
        var classified = await source.ClassifyAsync(discovered, new ClassifyContext(client, server.Url!, MinLines: 1, Home: new(Tmp.Path)), CancellationToken.None);
        await source.ImportSessionAsync(classified[0], new ImportContext(client, server.Url!, false), CancellationToken.None);

        string Body(string path) => server.LogEntries.Single(e => e.RequestMessage.Path == path).RequestMessage.Body!;

        await Assert.That(Body("/hooks/session-start/kiro")).IsEqualTo(
            """{"hook_event_name":"agentSpawn","session_id":"5f6c2b1a-9e3d-4a7c-bb12-1c2d3e4f5a6b","cwd":"/work","model":"auto","started_at":"2026-06-17T10:30:00.0000000\u002B00:00","origin":"historical-import"}""");
        await Assert.That(Body("/hooks/session-end/kiro")).IsEqualTo(
            """{"hook_event_name":"sessionEnd","session_id":"5f6c2b1a-9e3d-4a7c-bb12-1c2d3e4f5a6b","reason":"historical-import","cwd":"/work","ended_at":"2026-06-17T10:45:00.0000000\u002B00:00","origin":"historical-import"}""");
    }

    const string KasChat  = "5f76193c-b84c-4a21-b059-444bf6baf0da";
    const string KasChild = "e4124f9f-f0ed-4563-85cc-3811ca3b1972";
    const string CliChat  = "b25e53e4-ad33-413d-b74f-d212165b1dfb";

    void SeedKas(string hash, string id, string createdAt, string agentMode, string cwd) {
        Tmp.CreateFile(["sessions", hash, $"sess_{id}", "session.json"],
            $$$"""{"id":"sess_{{{id}}}","title":"[SESSION CONTEXT -- background reference only, NOT a task to act on","agentMode":"{{{agentMode}}}","workspacePaths":["{{{cwd}}}"],"createdAt":"{{{createdAt}}}","lastModifiedAt":"{{{createdAt}}}","modelId":"gpt-5.6-terra"}""");
        Tmp.CreateFile(["sessions", hash, $"sess_{id}", "messages.jsonl"],
            $$$"""{"id":"u-{{{id}}}","timestamp":"{{{createdAt}}}","payload":{"type":"user","content":"hi"}}""" + "\n");
    }

    /// <summary>A Crew chat on KAS that replaced a Kiro CLI session, and one worker it spawned.</summary>
    void SeedKasCrewRun() {
        SeedKas("3cf6183eec465fec", KasChat, "2026-12-14T19:51:46.812Z", "kirocrew", "/Users/tony/dev/kcap-server");
        SeedKas("972de524ba7a2713", KasChild, "2026-12-14T19:52:03.061Z", "kirocrew-worker", "/work/subagent_415ecab417135b3a");
        Tmp.CreateFile(["crew", "session_map.json"],
            $$$"""{"dashboard:chat-3-1797268161":{"sid":"sess_{{{KasChat}}}","provider":"kas","discarded_sid":"{{{CliChat}}}","head_sid":"sess_{{{KasChat}}}"}}""");
        Tmp.CreateFile(["crew", "subagents", "415ecab417135b3a", "state.json"],
            $$$"""{"id":"415ecab417135b3a","parent_session":"dashboard:chat-3-1797268161","started":1797277921.322103,"session_id":"sess_{{{KasChild}}}","provider":"kas"}""");
    }

    KiroImportSource KasSource() =>
        new(Config.Root, Tmp.PathTo("sessions", "cli"), new KiroCrewPaths(Tmp.Path, null), new GitProviderRouter(), TimeProvider.System, Tmp.PathTo("sessions"));

    [Test]
    public async Task discovery_finds_kas_sessions_by_their_uuid() {
        SeedKasCrewRun();

        var found = (await KasSource().DiscoverAsync(new DiscoveryFilters(null, null, null, 0), CancellationToken.None))
            .ToDictionary(s => s.SessionId);

        await Assert.That(found.Keys).IsEquivalentTo([KasChat.Replace("-", ""), KasChild.Replace("-", "")]);
        var chat = found[KasChat.Replace("-", "")];
        await Assert.That(chat.Cwd).IsEqualTo("/Users/tony/dev/kcap-server");
        await Assert.That(chat.SourceMeta["DashedSessionId"]).IsEqualTo(KasChat);
        await Assert.That(chat.SourceMeta["Model"]).IsEqualTo("gpt-5.6-terra");
        await Assert.That(chat.SourceMeta["Title"]).IsNull();
        await Assert.That(chat.SourceMeta["TranscriptPath"]).IsEqualTo(Tmp.PathTo("sessions", "3cf6183eec465fec", $"sess_{KasChat}", "messages.jsonl"));
    }

    /// <summary>An import links a KAS chat to the Kiro CLI session it replaced and a worker to the chat.</summary>
    [Test]
    public async Task import_links_kas_sessions_to_their_parent_and_previous_session() {
        SeedKasCrewRun();

        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).RespondWith(Response.Create().WithStatusCode(404));
        server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        using var client = new HttpClient();

        var source     = KasSource();
        var discovered = await source.DiscoverAsync(new DiscoveryFilters(null, null, null, 0), CancellationToken.None);
        var classified = await source.ClassifyAsync(discovered, new ClassifyContext(client, server.Url!, MinLines: 1, Home: new(Tmp.Path)), CancellationToken.None);
        foreach (var c in classified) await source.ImportSessionAsync(c, new ImportContext(client, server.Url!, false), CancellationToken.None);

        var starts = server.LogEntries.Where(e => e.RequestMessage.Path == "/hooks/session-start/kiro")
            .Select(e => System.Text.Json.Nodes.JsonNode.Parse(e.RequestMessage.Body!)!)
            .ToDictionary(n => n["session_id"]!.GetValue<string>());

        await Assert.That(starts.Keys).IsEquivalentTo([KasChat, KasChild]);
        await Assert.That(starts[KasChat]["previous_session_id"]?.GetValue<string>()).IsEqualTo(CliChat);
        await Assert.That(starts[KasChild]["parent_session_id"]?.GetValue<string>()).IsEqualTo(KasChat);
        await Assert.That(server.LogEntries.Count(e => e.RequestMessage.Path?.StartsWith("/hooks/transcript", StringComparison.Ordinal) == true)).IsGreaterThan(0);
    }

    /// <summary>The daemon records a hosted KAS session under the server's token of <c>sess_{uuid}</c>; an import that
    /// looked for the UUID alone would store it a second time.</summary>
    [Test]
    [Arguments(204, nameof(ImportCommand.ClassificationStatus.AlreadyLoaded))]
    [Arguments(200, nameof(ImportCommand.ClassificationStatus.AlreadyLoaded))]
    [Arguments(410, nameof(ImportCommand.ClassificationStatus.Deleted))]
    public async Task a_kas_session_the_daemon_recorded_is_not_sent(int hostedStatus, string expected) {
        SeedKas("3cf6183eec465fec", KasChat, "2026-12-14T19:51:46.812Z", "kirocrew", "/work");
        var token = SessionIds.ServerToken($"sess_{KasChat}");

        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).AtPriority(10).RespondWith(Response.Create().WithStatusCode(404));
        server.Given(Request.Create().WithPath($"/api/sessions/{token}/last-line").UsingGet()).AtPriority(1)
            .RespondWith(Response.Create().WithStatusCode(hostedStatus).WithBody(hostedStatus == 410 ? """{"error":"session_deleted"}""" : """{"last_line_number":3}"""));
        server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200));
        using var client = new HttpClient();

        var source     = KasSource();
        var discovered = await source.DiscoverAsync(new DiscoveryFilters(null, null, null, 0), CancellationToken.None);
        var classified = (await source.ClassifyAsync(discovered, new ClassifyContext(client, server.Url!, MinLines: 1, Home: new(Tmp.Path)), CancellationToken.None)).Single();

        await Assert.That(classified.Status.ToString()).IsEqualTo(expected);
        if (classified.Status is not ImportCommand.ClassificationStatus.AlreadyLoaded) return;

        await Assert.That(classified.SessionId).IsEqualTo(token);
        var result = await source.ImportSessionAsync(classified, new ImportContext(client, server.Url!, false), CancellationToken.None);

        await Assert.That(result.Outcome).IsEqualTo(ImportOutcome.Skipped);
        await Assert.That(server.LogEntries.Count(e => e.RequestMessage.Method == "POST")).IsEqualTo(0);
    }

    /// <summary>A copy an older import stored under the UUID is classified beside the hosted session, so a visibility
    /// choice reaches both before anything is sent, and both replace the row of an excluded session the user approved.
    /// The copy is already loaded however few lines it holds: one classified new is narrowed only after its upload.</summary>
    [Test]
    [Arguments(204, 200)]
    [Arguments(410, 200)]
    [Arguments(204, 204)]
    public async Task a_hosted_kas_sessions_older_copy_is_classified_too(int hostedStatus, int copyStatus) {
        SeedKas("3cf6183eec465fec", KasChat, "2026-12-14T19:51:46.812Z", "kirocrew", "/work");
        var token = SessionIds.ServerToken($"sess_{KasChat}");

        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).AtPriority(10)
            .RespondWith(Response.Create().WithStatusCode(copyStatus).WithBody(copyStatus == 200 ? """{"last_line_number":0}""" : ""));
        server.Given(Request.Create().WithPath($"/api/sessions/{token}/last-line").UsingGet()).AtPriority(1)
            .RespondWith(Response.Create().WithStatusCode(hostedStatus).WithBody(hostedStatus == 410 ? """{"error":"session_deleted"}""" : ""));
        using var client = new HttpClient();

        var source     = KasSource();
        var discovered = await source.DiscoverAsync(new DiscoveryFilters(null, null, null, 0), CancellationToken.None);
        var classified = await source.ClassifyAsync(discovered, new ClassifyContext(client, server.Url!, MinLines: 1, Home: new(Tmp.Path)), CancellationToken.None);
        var uuid       = discovered.Single().SessionId;

        await Assert.That(classified.Select(c => c.SessionId)).IsEquivalentTo([token, uuid]);

        var copy = classified.Single(c => c.SessionId == uuid);
        await Assert.That(copy.Status).IsEqualTo(ImportCommand.ClassificationStatus.AlreadyLoaded);
        var sent = await source.ImportSessionAsync(copy, new ImportContext(client, server.Url!, false), CancellationToken.None);
        await Assert.That(sent.Outcome).IsEqualTo(ImportOutcome.Skipped);
        await Assert.That(server.LogEntries.Count(e => e.RequestMessage.Method == "POST")).IsEqualTo(0);

        var excluded = classified[0] with { SessionId = uuid, DiscoveredSessionId = null, Status = ImportCommand.ClassificationStatus.Excluded };
        var other    = excluded with { SessionId = "other" };
        var replaced = ImportCommand.ReplaceOptedIn([excluded, other], classified);

        await Assert.That(replaced.Select(c => c.SessionId)).IsEquivalentTo([token, uuid, "other"]);
        await Assert.That(replaced.Count(c => c.Status == ImportCommand.ClassificationStatus.Excluded)).IsEqualTo(1);
    }
}
