using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Harness.MistralVibe;
using TUnit.Assertions.Enums;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Harness.MistralVibe;

public class MistralVibeImportSourceTests : IDisposable {
    const string ParentId = "44444444-4444-4444-4444-444444444444";
    const string AgentId  = "0da92dcabc898d04a061bd60";

    [TempDir]  public required TempDir  Tmp  { get; init; }
    [TempHome] public required TempHome Home { get; init; }

    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    static readonly Func<string, Task<RepositoryPayload?>> NoRepository = _ => Task.FromResult<RepositoryPayload?>(null);

    static readonly Func<string, Task<RepositoryPayload?>> DemoRepository =
        _ => Task.FromResult<RepositoryPayload?>(new RepositoryPayload { Owner = "kurrent-io", RepoName = "demo", Branch = "main" });

    MistralVibeImportSource Source(Func<string, Task<RepositoryPayload?>>? detectRepository = null) =>
        new(new MistralVibePaths(new UserHome(Tmp.PathTo("home")), Tmp.Path), detectRepository ?? NoRepository, TimeProvider.System);

    static DiscoveryFilters NoFilters => new(FilterCwd: null, FilterSession: null, Since: null, MinLines: 1);

    [Test]
    public async Task Discovers_both_unified_and_legacy_sessions() {
        const string unifiedId = "11111111-1111-1111-1111-111111111111";
        Tmp.CreateFile($"logs/session/unified/{unifiedId}/meta.json", """{"cwd":"/w"}""");
        Tmp.CreateFile($"logs/session/unified/{unifiedId}/chunks/a.json",
            """[{"type":"message","role":"user","content":"hi","createdAt":"2026-10-07T00:00:01Z"}]""");

        const string legacyId = "22222222-2222-2222-2222-222222222222";
        Tmp.CreateFile("logs/session/session_20261007/meta.json", $$"""{"session_id":"{{legacyId}}","cwd":"/w2"}""");
        Tmp.CreateFile("logs/session/session_20261007/messages.jsonl", """{"role":"user","content":"hey"}""");

        var found = await Source().DiscoverAsync(NoFilters, CancellationToken.None);
        var ids   = found.Select(f => f.SessionId).ToHashSet();

        await Assert.That(found.Count).IsEqualTo(2);
        await Assert.That(ids).Contains(unifiedId.Replace("-", ""));
        await Assert.That(ids).Contains(legacyId.Replace("-", ""));
        await Assert.That(found.All(f => f.Vendor == HarnessId.MistralVibe)).IsTrue();
    }

    [Test]
    public async Task A_session_filter_narrows_discovery() {
        const string unifiedId = "33333333-3333-3333-3333-333333333333";
        Tmp.CreateFile($"logs/session/unified/{unifiedId}/meta.json", "{}");
        Tmp.CreateFile($"logs/session/unified/{unifiedId}/chunks/a.json",
            """[{"type":"message","role":"user","content":"hi"}]""");

        var filters = NoFilters with { FilterSession = unifiedId.Replace("-", "") };
        var found   = await Source().DiscoverAsync(filters, CancellationToken.None);

        await Assert.That(found.Count).IsEqualTo(1);
        await Assert.That(found[0].SessionId).IsEqualTo(unifiedId.Replace("-", ""));
    }

    [Test]
    public async Task Is_available_only_when_the_log_dir_exists() {
        await Assert.That(Source().IsAvailable).IsFalse();
        Tmp.CreateFile("logs/session/unified/x/meta.json", "{}");
        await Assert.That(Source().IsAvailable).IsTrue();
    }

    static string Entry(string entry) =>
        $$$"""{"type":"projection_delta","payload":{"delta":[{"op":"append_entry","entry":{{{entry}}} }]}}""";

    static string Message(string id, string role, string text) =>
        Entry($$"""{"id":"{{id}}","type":"message","role":"{{role}}","content":"{{text}}","generationStatus":"completed"}""");

    static string Spawn(string childSessionId) =>
        Entry($$"""{"id":"spawn-{{childSessionId}}","type":"effect","generationStatus":"completed","detail":{"toolName":"agents.spawn","childSessionId":"{{childSessionId}}","agentName":"generic","input":{} },"state":{"status":"completed"} }""");

    void LayOutParent(params string[] spawns) {
        Tmp.CreateFile($"logs/session/unified/{ParentId}/meta.json", """{"environment":{"working_directory":"/repo/demo"}}""");
        Tmp.CreateFile($"logs/session/unified/{ParentId}/journal/1.jsonl",
            string.Join('\n', [Message("m1", "user", "count the tests"), .. spawns, Message("m2", "assistant", "done")]));
    }

    void LayOutChild() =>
        Tmp.CreateFile($"logs/session/unified/child-{AgentId}/journal/1.jsonl",
            string.Join('\n', Message("c1", "user", "count them"), Message("c2", "assistant", "three")));

    /// <param name="parentLastLine">The last line the server holds for the parent; null when it has never seen it.</param>
    /// <param name="childLastLine">The same for the subagent; <see cref="TranscriptImportLedger.NoLines"/> when it was registered and no line followed.</param>
    async Task<ImportSessionResult> ImportAsync(
            Func<string, Task<RepositoryPayload?>>? detectRepository = null, int? parentLastLine = null, int? childLastLine = null, int subagentStartStatus = 200,
            Action? afterClassify = null) {
        static IResponseBuilder LastLine(int? line) => line switch {
            TranscriptImportLedger.NoLines => Response.Create().WithStatusCode(204),
            { } n                          => Response.Create().WithStatusCode(200).WithBody($$"""{"last_line_number":{{n}}}"""),
            null                           => Response.Create().WithStatusCode(404),
        };

        _server.Given(Request.Create().WithPath("/api/sessions/*/last-line").WithParam("agentId", AgentId).UsingGet()).AtPriority(1).RespondWith(LastLine(childLastLine));
        _server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).AtPriority(2).RespondWith(LastLine(parentLastLine));
        _server.Given(Request.Create().WithPath("/hooks/subagent-start").UsingPost()).AtPriority(1).RespondWith(Response.Create().WithStatusCode(subagentStartStatus));
        _server.Given(Request.Create().WithPath("/hooks/*").UsingPost()).AtPriority(2).RespondWith(Response.Create().WithStatusCode(200));
        _server.Given(Request.Create().WithPath("/hooks/*/*").UsingPost()).AtPriority(2).RespondWith(Response.Create().WithStatusCode(200));

        using var client = new HttpClient();

        var source     = Source(detectRepository);
        var discovered = await source.DiscoverAsync(NoFilters, CancellationToken.None);
        var classified = await source.ClassifyAsync(discovered, new ClassifyContext(client, _server.Url!, MinLines: 1, Home: Home), CancellationToken.None);
        afterClassify?.Invoke();

        return await source.ImportSessionAsync(classified.Single(), new ImportContext(client, _server.Url!, ForcePrivate: false), CancellationToken.None);
    }

    string[] PostedRoutes() => [.. _server.LogEntries.Where(e => e.RequestMessage.Method == "POST").Select(e => e.RequestMessage.Path)];

    JsonNode[] Posted(string path) =>
        [.. _server.LogEntries.Where(e => e.RequestMessage.Path == path).Select(e => JsonNode.Parse(e.RequestMessage.Body!)!)];

    /// <summary>Vibe's session-start route takes no repository, so the server attributes the session from a
    /// batch that carries nothing else, and does so for a session an earlier import left without one.</summary>
    [Test]
    [Arguments(null)]
    [Arguments(1)]
    public async Task An_import_names_the_sessions_repository(int? parentLastLine) {
        LayOutParent();

        await ImportAsync(DemoRepository, parentLastLine);

        var batch = Posted("/hooks/transcript").First();
        await Assert.That(batch["lines"]!.AsArray()).IsEmpty();
        await Assert.That((string?)batch["session_id"]).IsEqualTo(ParentId.Replace("-", ""));
        await Assert.That((string?)batch["vendor"]).IsEqualTo("mistral-vibe");
        await Assert.That((string?)batch["repository"]!["owner"]).IsEqualTo("kurrent-io");
        await Assert.That((string?)batch["repository"]!["repo_name"]).IsEqualTo("demo");
    }

    /// <summary>The server stamps an end it is given no time for with the import's own. The store here names no start, and its
    /// folder is newer than its entries, as a copied one is.</summary>
    [Test]
    public async Task An_imported_session_spans_its_entries() {
        LayOutParent(
            Entry("""{"id":"m0","type":"message","role":"assistant","content":"hi","createdAt":1791384600000,"generationStatus":"completed"}"""),
            Entry("""{"id":"m3","type":"message","role":"assistant","content":"bye","createdAt":1791384615123,"generationStatus":"completed"}"""));

        await ImportAsync();

        var end = Posted("/hooks/session-end/mistral-vibe").Single();
        await Assert.That((DateTimeOffset?)end["ended_at"]).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1791384615123));

        var start = Posted("/hooks/session-start/mistral-vibe").Single();
        await Assert.That((DateTimeOffset?)start["started_at"]).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1791384600000));

        var dayAfter = NoFilters with { Since = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(1791384600000).UtcDateTime).AddDays(1) };
        await Assert.That(await Source().DiscoverAsync(dayAfter, CancellationToken.None)).IsEmpty();
    }

    /// <summary>The import sends what the store holds when it runs, so its end must come from that too, even when the
    /// server already held everything the store had before.</summary>
    [Test]
    [Arguments(null)]
    [Arguments(1)]
    public async Task A_session_that_grows_before_it_is_imported_sends_and_ends_at_the_entry_it_gained(int? parentLastLine) {
        LayOutParent();

        var result = await ImportAsync(parentLastLine: parentLastLine, afterClassify: () => Tmp.CreateFile($"logs/session/unified/{ParentId}/journal/2.jsonl",
            Entry("""{"id":"m3","type":"message","role":"assistant","content":"bye","createdAt":1791384615123,"generationStatus":"completed"}""")));

        var end = Posted("/hooks/session-end/mistral-vibe").Single();
        await Assert.That((DateTimeOffset?)end["ended_at"]).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1791384615123));
        await Assert.That(Posted("/hooks/transcript").Any(b => b["lines"]!.ToJsonString().Contains("bye"))).IsTrue();
        await Assert.That(ImportCommand.ResolveRoutedOutcomeForCounting(
            parentLastLine is null ? ImportCommand.ClassificationStatus.New : ImportCommand.ClassificationStatus.AlreadyLoaded,
            result.Outcome, result.SentChildContent)).IsNotNull().Because("the import summary must count a session that sent something");
    }

    [Test]
    public async Task A_session_outside_any_repository_still_imports() {
        LayOutParent();

        var result = await ImportAsync(NoRepository);

        await Assert.That(result.Outcome).IsEqualTo(ImportOutcome.Loaded);
        await Assert.That(Posted("/hooks/transcript").Any(b => b["repository"] is not null)).IsFalse();
    }

    [Test]
    public async Task An_import_sends_each_subagent_between_its_start_and_stop() {
        LayOutParent(Spawn($"child-{AgentId}"));
        LayOutChild();

        var result = await ImportAsync();

        await Assert.That(result.Outcome).IsEqualTo(ImportOutcome.Loaded);
        await Assert.That(result.SentChildContent).IsTrue();
        await Assert.That(PostedRoutes()).IsEquivalentTo(new[] {
            "/hooks/session-start/mistral-vibe", "/hooks/transcript",
            "/hooks/subagent-start", "/hooks/transcript", "/hooks/subagent-stop",
            "/hooks/session-end/mistral-vibe",
        }, CollectionOrdering.Matching);

        var start = Posted("/hooks/subagent-start").Single();
        await Assert.That((string?)start["session_id"]).IsEqualTo(ParentId.Replace("-", ""));
        await Assert.That((string?)start["agent_id"]).IsEqualTo(AgentId);
        await Assert.That((string?)start["agent_type"]).IsEqualTo("generic");
        await Assert.That((bool?)start["strict"]).IsTrue();

        var child = Posted("/hooks/transcript").Last();
        await Assert.That((string?)child["agent_id"]).IsEqualTo(AgentId);
        await Assert.That(child["lines"]!.AsArray().Count).IsEqualTo(2);
    }

    /// <summary>A child store names its own parent, so a spawn the parent's history does not show still brings its subagent.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_import_sends_a_subagent_the_parent_never_names(bool startedAfterClassify) {
        LayOutParent();
        if (!startedAfterClassify) LayOutNamedChild();

        var result = await ImportAsync(afterClassify: startedAfterClassify ? LayOutNamedChild : null);

        await Assert.That(result.SentChildContent).IsTrue();
        await Assert.That((string?)Posted("/hooks/subagent-start").Single()["agent_id"]).IsEqualTo(AgentId);

        void LayOutNamedChild() {
            LayOutChild();
            Tmp.CreateFile($"logs/session/unified/child-{AgentId}/listing-summary.json",
                $$"""{"entry":{"identity":{"kind":"subagent","root_session_id":"{{ParentId}}","parent_session_id":"{{ParentId}}"} } }""");
        }
    }

    /// <summary>Ending a subagent read only in part would leave it looking complete.</summary>
    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_subagent_whose_store_cannot_be_read_is_not_ended() {
        Skip.Unless(!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess, "needs POSIX permissions and an unprivileged user");
        LayOutParent(Spawn($"child-{AgentId}"));
        LayOutChild();
        File.SetUnixFileMode(Tmp.PathTo($"logs/session/unified/child-{AgentId}/journal/1.jsonl"), UnixFileMode.None);

        await ImportAsync();

        await Assert.That(Posted("/hooks/subagent-stop")).IsEmpty();
    }

    /// <summary>A session imported before kcap read subagents is already loaded, and importing it again is
    /// what adds them. A subagent the server already holds is not registered again, which would start a second
    /// run of it, but is still completed, since live capture never posts its stop.</summary>
    [Test]
    [Arguments(null, true, true)]
    [Arguments(TranscriptImportLedger.NoLines, false, true)]
    [Arguments(1, false, false)]
    public async Task An_already_loaded_session_sends_only_what_the_server_lacks_of_a_subagent(int? childLastLine, bool registers, bool sends) {
        LayOutParent(Spawn($"child-{AgentId}"));
        LayOutChild();

        var result = await ImportAsync(parentLastLine: 2, childLastLine: childLastLine);

        await Assert.That(result.SentChildContent).IsEqualTo(sends);
        await Assert.That(PostedRoutes().Contains("/hooks/subagent-start")).IsEqualTo(registers);
        await Assert.That(PostedRoutes()).Contains("/hooks/subagent-stop");
        await Assert.That(Posted("/hooks/transcript").Select(b => (string?)b["agent_id"])).IsEquivalentTo(sends ? new string?[] { AgentId } : []);
    }

    [Test]
    public async Task A_subagent_whose_store_is_gone_is_left_out() {
        LayOutParent(Spawn($"child-{AgentId}"));

        var result = await ImportAsync();

        await Assert.That(result.Outcome).IsEqualTo(ImportOutcome.Loaded);
        await Assert.That(PostedRoutes()).DoesNotContain("/hooks/subagent-start");
    }

    /// <summary>The end is what marks a session complete, so one missing a subagent must stay open for a retry.</summary>
    [Test]
    public async Task A_refused_subagent_start_fails_the_import_before_its_end() {
        LayOutParent(Spawn($"child-{AgentId}"));
        LayOutChild();

        var result = await ImportAsync(subagentStartStatus: 400);

        await Assert.That(result.Outcome).IsEqualTo(ImportOutcome.Failed);
        await Assert.That(PostedRoutes()).DoesNotContain("/hooks/session-end/mistral-vibe");
    }
}
