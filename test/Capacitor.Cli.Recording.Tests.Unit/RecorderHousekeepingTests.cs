using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Harness.Titles;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.RepoInstructions;
using Capacitor.Cli.Core.Workspace;
using Capacitor.Cli.Recording.Harness.MistralVibe;
using Capacitor.Cli.Recording.PrDetection;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Recording.Tests.Unit;

public class RecorderHousekeepingTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [TempHome] public required TempHome Home { get; init; }

    [TempDir] public required TempDir Tmp { get; init; }

    const string Session = "0199a3b2-1c2d-7e8f-9a0b-1c2d3e4f5a6b";

    const string Child = "1199a3b2-1c2d-7e8f-9a0b-1c2d3e4f5a6b";

    static readonly string ChildAgent = Guid.Parse(Child).ToString("N");

    /// <summary>A child the parent log never announces is held back this many scans, then started on the next.</summary>
    const int ScansUntilAnUnannouncedChildStarts = 4;

    readonly FakeRecorderHost _host = new();

    string CreateParentLog() => Tmp.CreateFile("muse/session.jsonl", "");

    // In segments, as the scan builds the path it starts the child with: a literal "/" stays one on Windows.
    string CreateChildLog() => Tmp.CreateFile(Path.Combine("muse", "subagent", Child, "session.jsonl"), "");

    RecorderHousekeeping MuseHousekeeping(
        string transcript, string serverUrl = "http://127.0.0.1:1", string vendor = "muse", Action<string>? log = null, Action? beat = null,
        Func<Func<Task>, Task>? carry = null, string? agentId = null, TimeProvider? time = null) => new(
        new RecordingSource(Session, agentId, transcript, vendor, null), skipTitle: false, parentPid: null, _host,
        Config.Root, Resolutions.At(serverUrl, Config.Root), TestHarnesses.Under(Home), new FixedCapacitorHttpClient(),
        new GitProviderRouter(), time ?? TimeProvider.System, new AccountStore(Config.PathTo("accounts")), Home, log ?? (_ => { }), beat ?? (() => { })) {
        Carry = carry,
    };

    static readonly RepositoryPayload Pr = new() { Host = "github.com", Owner = "acme", RepoName = "widgets", PrNumber = 7, PrUrl = "https://github.com/acme/widgets/pull/7" };

    sealed class FixedTitleStore(StoreTitle title) : IHarnessTitleStore {
        public bool RecordsChangeTime => false;

        public StoreTitle? Read() => title;
    }

    static WireMockServer Answering(string path, int status) {
        var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath(path).UsingPost()).RespondWith(Response.Create().WithStatusCode(status));

        return server;
    }

    /// <summary>A daemon counts a session's posts with its hub calls, and refuses them once the session is disabled.</summary>
    [Test]
    public async Task A_refused_carry_sends_no_pull_request_link() {
        using var server       = Answering($"/api/sessions/{Session}/pull-requests", 200);
        var       housekeeping = MuseHousekeeping(CreateParentLog(), server.Url!, vendor: "claude", carry: _ => throw new InvalidOperationException("silenced"));

        await Assert.That(await housekeeping.PostLinkedPullRequestAsync(Session, Pr, createdInSession: true, CancellationToken.None)).IsFalse();
        await Assert.That(server.LogEntries).IsEmpty();
    }

    /// <summary>The count waits on the post itself, so the post runs inside it.</summary>
    [Test]
    public async Task A_pull_request_link_is_sent_inside_the_carry() {
        using var server       = Answering($"/api/sessions/{Session}/pull-requests", 200);
        var       sentInside   = -1;
        var       housekeeping = MuseHousekeeping(CreateParentLog(), server.Url!, vendor: "claude", carry: async post => {
            await post();
            sentInside = server.LogEntries.Count;
        });

        await Assert.That(await housekeeping.PostLinkedPullRequestAsync(Session, Pr, createdInSession: true, CancellationToken.None)).IsTrue();
        await Assert.That(sentInside).IsEqualTo(1);
    }

    /// <summary>One journal record, as Vibe writes it: the turn's newest message beside the state the turn is in.</summary>
    static string TurnDelta(string turn, string status) =>
        """{"type":"projection_delta","payload":{"delta":[{"op":"append_entry","entry":{"id":"TURN-STATUS","type":"message","role":"assistant","content":"x"}},{"op":"set_envelope","state":{"latestTurn":{"id":"TURN","status":"STATUS"}}}]}}"""
            .Replace("TURN", turn).Replace("STATUS", status);

    static async Task TickAsync(RecorderHousekeeping housekeeping, string transcript) {
        housekeeping.RefreshTranscript(transcript);
        await housekeeping.AfterDrainAsync(Delivered(transcript), transcript, [], CancellationToken.None);
    }

    static WatchState Delivered(string transcript) => new() { LinesProcessed = File.ReadAllLines(transcript).Length };

    /// <summary>The store names a turn finished in the same write as its last message, so the stop goes out once
    /// that message is drained, and once for each turn.</summary>
    [Test]
    public async Task Each_finished_vibe_turn_posts_one_stop() {
        using var server     = Answering("/hooks/stop", 200);
        var       transcript = Tmp.PathTo("live/s.jsonl");
        var       journal    = Tmp.CreateFile("store/journal/1.jsonl", new[] { TurnDelta("turn-1", "in_progress") });
        MistralVibeLiveTranscript.Follow(Tmp.PathTo("store"), transcript, model: null);
        // The stop has one attempt with a real deadline, which a slow runner can outlast.
        var housekeeping = MuseHousekeeping(transcript, server.Url!, vendor: "mistral-vibe", time: new FakeTimeProvider());

        await TickAsync(housekeeping, transcript);
        await Assert.That(server.LogEntries).IsEmpty();

        File.AppendAllLines(journal, [TurnDelta("turn-1", "completed")]);
        var beforeTheLastMessage = Delivered(transcript);
        housekeeping.RefreshTranscript(transcript);
        await housekeeping.AfterDrainAsync(beforeTheLastMessage, transcript, [], CancellationToken.None);
        await Assert.That(server.LogEntries).IsEmpty().Because("the server has not taken the turn's last message yet");

        await TickAsync(housekeeping, transcript);
        await TickAsync(housekeeping, transcript);

        var stop = JsonNode.Parse(server.LogEntries.Single().RequestMessage.Body!)!;
        await Assert.That((string?)stop["session_id"]).IsEqualTo(Session);
        await Assert.That((string?)stop["hook_event_name"]).IsEqualTo("Stop");

        File.AppendAllLines(journal, [TurnDelta("turn-2", "in_progress")]);
        await TickAsync(housekeeping, transcript);
        await Assert.That(server.LogEntries.Count).IsEqualTo(1);

        File.AppendAllLines(journal, [TurnDelta("turn-2", "completed")]);
        await TickAsync(housekeeping, transcript);
        await Assert.That(server.LogEntries.Count).IsEqualTo(2);
    }

    /// <summary>A subagent's turn ending says nothing about whether its parent is waiting.</summary>
    [Test]
    public async Task A_vibe_subagents_finished_turn_posts_no_stop() {
        using var server     = Answering("/hooks/stop", 200);
        var       transcript = Tmp.PathTo("live/child.jsonl");
        Tmp.CreateFile("child-1/journal/1.jsonl", new[] { TurnDelta("turn-1", "completed") });
        MistralVibeLiveTranscript.Follow(Tmp.PathTo("child-1"), transcript, model: null);

        await TickAsync(MuseHousekeeping(transcript, server.Url!, vendor: "mistral-vibe", agentId: "child-1"), transcript);

        await Assert.That(server.LogEntries).IsEmpty();
    }

    /// <summary>A child store names its own parent, so a subagent is recorded even when the parent's history stops naming it.</summary>
    [Test]
    public async Task A_vibe_subagent_its_parent_never_names_is_recorded_once() {
        using var server     = SubagentStartAnswers(200);
        var       transcript = Tmp.PathTo("live/s.jsonl");
        var       time       = new FakeTimeProvider();
        Tmp.CreateFile("store/parent-1/journal/1.jsonl", new[] { TurnDelta("turn-1", "in_progress") });
        Tmp.CreateFile("store/child-abc1/journal/1.jsonl", new[] { TurnDelta("turn-1", "in_progress") });
        Tmp.CreateFile("store/child-abc1/listing-summary.json",
            """{"entry":{"identity":{"kind":"subagent","root_session_id":"parent-1","parent_session_id":"parent-1"}}}""");
        MistralVibeLiveTranscript.Follow(Tmp.PathTo("store/parent-1"), transcript, model: null);
        var housekeeping = MuseHousekeeping(transcript, server.Url!, vendor: "mistral-vibe", time: time);

        for (var i = 0; i < 4; i++) {
            await TickAsync(housekeeping, transcript);
            time.Advance(TimeSpan.FromSeconds(4));
        }

        var start = JsonNode.Parse(server.LogEntries.Single().RequestMessage.Body!)!;
        await Assert.That((string?)start["agent_id"]).IsEqualTo("abc1");
        await Assert.That(_host.Started.Single().AgentId).IsEqualTo("abc1");
    }

    static readonly string[] LinkFields = ["owner", "repo_name", "pr_number", "pr_title", "pr_url", "pr_head_ref", "branch"];

    async Task<JsonObject> PostedLink(bool createdInSession) {
        using var server       = Answering($"/api/sessions/{Session}/pull-requests", 200);
        var       housekeeping = MuseHousekeeping(CreateParentLog(), server.Url!, vendor: "claude");

        await housekeeping.PostLinkedPullRequestAsync(Session, Pr, createdInSession, CancellationToken.None);

        return JsonNode.Parse(server.LogEntries.Single().RequestMessage.Body!)!.AsObject();
    }

    [Test]
    public async Task A_pull_request_the_session_created_is_linked_as_created_in_the_session() {
        var body = await PostedLink(createdInSession: true);

        await Assert.That(body.Select(p => p.Key)).IsEquivalentTo([.. LinkFields, "created_in_session"]);
        await Assert.That(body["created_in_session"]!.GetValueKind()).IsEqualTo(JsonValueKind.True);
    }

    [Test]
    public async Task A_pull_request_the_session_did_not_create_is_linked_without_saying_so() {
        var body = await PostedLink(createdInSession: false);

        await Assert.That(body.Select(p => p.Key)).IsEquivalentTo(LinkFields);
    }

    /// <summary>A title post that failed may have reached the server first, so the count hears of it as one that threw.</summary>
    [Test]
    public async Task A_failed_title_post_reads_as_unanswered_to_the_carry() {
        using var server       = Answering("/hooks/harness-title", 500);
        Exception? heard       = null;
        var       housekeeping = MuseHousekeeping(CreateParentLog(), server.Url!, vendor: "claude", carry: async post => {
            try {
                await post();
            } catch (Exception ex) {
                heard = ex;

                throw;
            }
        });
        var state = new WatchState { TitleTracker = new HarnessTitleTracker(recordsChangeTime: false) };

        await housekeeping.PostHarnessTitleAsync(new FixedTitleStore(new StoreTitle("A name", HarnessTitleKind.Rename, null)), Session, state, CancellationToken.None, () => { });

        await Assert.That(server.LogEntries.Count).IsEqualTo(1);
        await Assert.That(heard).IsNotNull();
        await Assert.That(state.HarnessTitleSeen).IsFalse();
    }

    static async Task ScanAsync(RecorderHousekeeping housekeeping, string transcript, int times) {
        for (var i = 0; i < times; i++) await housekeeping.AfterDrainAsync(new WatchState(), transcript, [], CancellationToken.None);
    }

    static WireMockServer SubagentStartAnswers(int status) {
        var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/hooks/subagent-start").UsingPost()).RespondWith(Response.Create().WithStatusCode(status));

        return server;
    }

    /// <summary>A stop that waited for the thread pool would let the recorder take another tick after the end was handed over.</summary>
    [Test]
    public async Task A_handed_Muse_end_stops_the_run_on_the_calling_thread() {
        var transcript   = CreateParentLog();
        var housekeeping = MuseHousekeeping(transcript);
        HandedSessionEndRequest.Write(WatcherPaths.FromEnvironment(Config.Root), Session, """{"reason":"other"}""");

        var thread = Environment.CurrentManagedThreadId;
        await ScanAsync(housekeeping, transcript, times: 1);

        await Assert.That(_host.StopThreads).IsEquivalentTo([thread]);
        await Assert.That(housekeeping.HandedEnd).IsNotNull();
    }

    /// <summary>Codex's SessionEnd hook hands its end over the way Muse's does, and the session watcher takes it.</summary>
    [Test]
    public async Task A_handed_Codex_end_stops_the_run() {
        var transcript   = CreateParentLog();
        var housekeeping = MuseHousekeeping(transcript, vendor: "codex");
        HandedSessionEndRequest.Write(WatcherPaths.FromEnvironment(Config.Root), Session, """{"reason":"other"}""", vendor: "codex");

        await ScanAsync(housekeeping, transcript, times: 1);

        await Assert.That(_host.StopThreads).IsNotEmpty();
        await Assert.That(housekeeping.HandedEnd!.Vendor).IsEqualTo("codex");
    }

    /// <summary>A vendor whose hook hands nothing over leaves a request on disk alone.</summary>
    [Test]
    public async Task A_claude_watcher_takes_no_handed_end() {
        var transcript   = CreateParentLog();
        var housekeeping = MuseHousekeeping(transcript, vendor: "claude");
        HandedSessionEndRequest.Write(WatcherPaths.FromEnvironment(Config.Root), Session, """{"reason":"other"}""");

        await ScanAsync(housekeeping, transcript, times: 1);

        await Assert.That(housekeeping.HandedEnd).IsNull();
        await Assert.That(HandedSessionEndRequest.Exists(WatcherPaths.FromEnvironment(Config.Root), Session)).IsTrue();
    }

    /// <summary>A host guards the log in a recorder's context, and this one comes to it separately.</summary>
    [Test]
    public async Task A_log_that_throws_does_not_fail_housekeeping() {
        var transcript   = CreateParentLog();
        var housekeeping = MuseHousekeeping(transcript, log: _ => throw new InvalidOperationException("the log is broken"));
        HandedSessionEndRequest.Write(WatcherPaths.FromEnvironment(Config.Root), Session, """{"reason":"other"}""");

        await ScanAsync(housekeeping, transcript, times: 1);

        await Assert.That(housekeeping.HandedEnd).IsNotNull();
    }

    [Test]
    public async Task A_beat_that_throws_does_not_fail_housekeeping() {
        // A refusal answers the title probe at once; an unreachable server would retry it out on the real clock.
        using var server       = Answering("/hooks/harness-title", 400);
        var       housekeeping = MuseHousekeeping(CreateParentLog(), server.Url!, vendor: "claude", beat: () => throw new InvalidOperationException("the beat is broken"));
        var state        = new WatchState();

        await housekeeping.BeforeDrainAsync(state, CancellationToken.None);

        await Assert.That(state.LastHarnessTitleProbe).IsNotEqualTo(default(DateTimeOffset));
    }

    /// <summary>The instruction files are read and uploaded beside the watch loop, so a slow read holds up no drain.</summary>
    [Test]
    public async Task A_repo_instructions_read_that_has_not_finished_holds_up_no_drain() {
        using var server  = Answering("/hooks/harness-title", 400);
        using var repo    = GitRepo.CreateWithCommit();
        repo.AddRemote("https://github.com/acme/widgets.git");
        var       reading = new TaskCompletionSource<RepoInstructionsRead>(TaskCreationOptions.RunContinuationsAsynchronously);
        var housekeeping = new RecorderHousekeeping(
            new RecordingSource(Session, null, CreateParentLog(), "claude", repo.Path), skipTitle: false, parentPid: null, _host,
            Config.Root, Resolutions.At(server.Url!, Config.Root), TestHarnesses.Under(Home), new FixedCapacitorHttpClient(),
            new GitProviderRouter(), TimeProvider.System, new AccountStore(Config.PathTo("accounts")), Home, _ => { }, () => { }) {
            ReadRepoInstructions = (_, _, _) => reading.Task,
        };
        var state = new WatchState {
            Repository = new RepositoryPayload { Host = "github.com", Owner = "acme", RepoName = "widgets" }, LastRepoDetection = DateTimeOffset.UtcNow,
        };

        await housekeeping.BeforeDrainAsync(state, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System);

        await Assert.That(housekeeping.RepoInstructionsRun).IsNotNull();
        await Assert.That(housekeeping.RepoInstructionsRun!.IsCompleted).IsFalse();
        reading.SetResult(RepoInstructionsRead.Not("done"));
        await housekeeping.RepoInstructionsRun.WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System);
    }

    [Test]
    public async Task A_child_that_registered_starts_as_its_own_source_and_is_left_for_the_host_to_stop() {
        using var server = SubagentStartAnswers(200);
        var transcript   = CreateParentLog();
        var childLog     = CreateChildLog();
        var housekeeping = MuseHousekeeping(transcript, server.Url!);

        await ScanAsync(housekeeping, transcript, ScansUntilAnUnannouncedChildStarts);

        await Assert.That(_host.Started).IsEquivalentTo([new RecordingSource(Session, ChildAgent, childLog, "muse", null)]);
        await Assert.That(housekeeping.SpawnedChildKeys).IsEquivalentTo([$"{Session}-{ChildAgent}"]);
    }

    /// <summary>Content streamed ahead of its registration has no subagent to land on.</summary>
    [Test]
    public async Task A_refused_registration_starts_no_child() {
        using var server = SubagentStartAnswers(400);
        var transcript = CreateParentLog();
        CreateChildLog();
        var housekeeping = MuseHousekeeping(transcript, server.Url!);

        await ScanAsync(housekeeping, transcript, ScansUntilAnUnannouncedChildStarts);

        await Assert.That(_host.Started).IsEmpty();
        await Assert.That(housekeeping.SpawnedChildKeys).IsEmpty();
    }

    [Test]
    public async Task A_child_the_host_could_not_start_is_not_left_for_it_to_stop() {
        using var server = SubagentStartAnswers(200);
        _host.StartsChild = _ => false;
        var transcript = CreateParentLog();
        CreateChildLog();
        var housekeeping = MuseHousekeeping(transcript, server.Url!);

        await ScanAsync(housekeeping, transcript, ScansUntilAnUnannouncedChildStarts);

        await Assert.That(_host.Started.Count).IsEqualTo(1);
        await Assert.That(housekeeping.SpawnedChildKeys).IsEmpty();
    }

    RecorderHousekeeping ClaudeHousekeeping(string? agentId, IRecorderHost host, TimeProvider time) => new(
        new RecordingSource(Session, agentId, Tmp.PathTo("session.jsonl"), "claude", null), skipTitle: true, parentPid: null, host,
        Config.Root, Resolutions.At("http://127.0.0.1:1", Config.Root), TestHarnesses.Under(Home), new FixedCapacitorHttpClient(),
        new GitProviderRouter(), time, new AccountStore(Config.PathTo("accounts")), Home, _ => { }, () => { });

    /// <summary>A session may run no hook that posts its workspace span, so its recorder delivers the spool, at
    /// most once a throttle; a child's recorder leaves it to the session's.</summary>
    [Test]
    public async Task A_session_drains_the_workspace_spool_once_a_throttle_and_a_child_never_does() {
        var time      = new FakeTimeProvider();
        var childHost = new FakeRecorderHost();
        var session   = ClaudeHousekeeping(null, _host, time);
        var child     = ClaudeHousekeeping(ChildAgent, childHost, time);

        await ScanAsync(session, Tmp.PathTo("session.jsonl"), times: 2);
        await ScanAsync(child, Tmp.PathTo("session.jsonl"), times: 2);
        await Assert.That(_host.WorkspaceDrains).IsEqualTo(1);

        time.Advance(WorkspaceSpool.DrainThrottle);
        await ScanAsync(session, Tmp.PathTo("session.jsonl"), times: 1);
        await ScanAsync(child, Tmp.PathTo("session.jsonl"), times: 1);

        await Assert.That(_host.WorkspaceDrains).IsEqualTo(2);
        await Assert.That(childHost.WorkspaceDrains).IsEqualTo(0);
    }

    string AntigravityTranscript(string conversationId) =>
        Tmp.PathTo(Path.Combine("antigravity", "brain", conversationId, ".system_generated", "logs", "transcript_full.jsonl"));

    RecorderHousekeeping AntigravityHousekeeping(string conversationId, string serverUrl, TimeProvider? time = null) => new(
        new RecordingSource(Guid.Parse(conversationId).ToString("N"), null, AntigravityTranscript(conversationId), "antigravity", null),
        skipTitle: true, parentPid: null, _host, Config.Root, Resolutions.At(serverUrl, Config.Root), TestHarnesses.Under(Home),
        new FixedCapacitorHttpClient(), new GitProviderRouter(), time ?? TimeProvider.System, new AccountStore(Config.PathTo("accounts")),
        Home, _ => { }, () => { });

    /// <summary>A <c>run_workflow</c> worker, or a subagent spawned by a <c>GENERIC</c> step, is named by no parent
    /// transcript line the parent's recorder links from; the child's own database names the parent instead.</summary>
    [Test]
    public async Task An_antigravity_conversation_links_itself_once_under_the_parent_its_database_names() {
        using var server = Answering("/hooks/antigravity/subagent-link", 200);
        _host.AntigravityLineage = db => new AntigravityLineage(Path.GetFileNameWithoutExtension(db) == Child ? Session : null);
        var (child, childState) = (AntigravityHousekeeping(Child, server.Url!), new WatchState());
        var (top, topState)     = (AntigravityHousekeeping(Session, server.Url!), new WatchState());

        for (var i = 0; i < 2; i++) {
            await child.AfterDrainAsync(childState, AntigravityTranscript(Child), ["{}"], CancellationToken.None);
            await top.AfterDrainAsync(topState, AntigravityTranscript(Session), ["{}"], CancellationToken.None);
        }

        var links = server.LogEntries.Select(e => JsonNode.Parse(e.RequestMessage.Body!)!).ToList();
        await Assert.That(links.Count).IsEqualTo(1);
        await Assert.That(links[0]["session_id"]!.GetValue<string>()).IsEqualTo(Session);
        await Assert.That(links[0]["agent_id"]!.GetValue<string>()).IsEqualTo(ChildAgent);
    }

    /// <summary>A child's database can name its parent only after the child's last transcript line drained, so the
    /// link is retried on ticks that read nothing, once a gap, and on the final drain.</summary>
    [Test]
    public async Task A_link_the_database_could_not_give_yet_is_retried_without_new_lines() {
        using var server = Answering("/hooks/antigravity/subagent-link", 200);
        var time     = new FakeTimeProvider();
        AntigravityLineage? lineage = null;
        _host.AntigravityLineage = _ => lineage;
        var retried  = AntigravityHousekeeping(Child, server.Url!, time);
        var atTheEnd = AntigravityHousekeeping(Child, server.Url!, time);
        var (retriedState, endState) = (new WatchState(), new WatchState());

        await retried.AfterDrainAsync(retriedState, AntigravityTranscript(Child), ["{}"], CancellationToken.None);
        await atTheEnd.AfterDrainAsync(endState, AntigravityTranscript(Child), ["{}"], CancellationToken.None);
        lineage = new AntigravityLineage(Session);

        await retried.AfterDrainAsync(retriedState, AntigravityTranscript(Child), [], CancellationToken.None);
        await Assert.That(server.LogEntries.Count).IsEqualTo(0);

        time.Advance(RecorderHousekeeping.AntigravityLineageRetryGap);
        await retried.AfterDrainAsync(retriedState, AntigravityTranscript(Child), [], CancellationToken.None);
        await atTheEnd.AfterFinalDrainAsync(endState, [], time.GetTimestamp(), CancellationToken.None);

        await Assert.That(server.LogEntries.Count).IsEqualTo(2);
        await Assert.That(retriedState.AntigravityParentSettled && endState.AntigravityParentSettled).IsTrue();
    }
}
