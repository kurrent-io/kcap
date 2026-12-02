using Capacitor.Cli.Core;
using System.Text.Json;
using Capacitor.Cli.Commands;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Microsoft.Extensions.Time.Testing;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>
/// Validates the watcher's parent-exit session-end POST: when the watcher detects
/// its parent coding-agent process has died without firing session-end, it takes
/// over the role and POSTs to <c>/hooks/session-end/{vendor}</c> with
/// <c>reason: parent_exited</c>. The server's idempotent HandleSessionEnd writes
/// SessionEnded and tells us whether to spawn the what's-done generator.
/// </summary>
public class WatcherParentExitPostTests : IDisposable {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempHome] public required TempHome Home { get; init; }

    readonly WireMockServer _server = WireMockServer.Start();

    // Instance, not static: the parent-exit POST resolves its client against a config dir, so it
    // must be this test's own root — which a static helper cannot see, TUnit injecting it after
    // construction.
    WatchCommand Watch(TimeProvider? time = null) => new(Config.Root, Resolutions.At(_server.Url!, Config.Root), TestHarnesses.Under(Home), new FixedCapacitorHttpClient(), new FixedCredentialSource(), TestWatchers.For(Config.Root, Resolutions.At(_server.Url!, Config.Root), new FixedCapacitorHttpClient()), new GitProviderRouter(), time ?? TimeProvider.System, TestAccounts.None, Home, new(_server.Url, Config.Root, Resolutions.At(_server.Url!, Config.Root)));

    HookSpool Spool() => new(Config.Root, TimeProvider.System, _server.Url);

    async Task<List<(string Route, string Body)>> Spooled() {
        var entries = new List<(string, string)>();
        await Spool().DrainAllAsync(null, (route, body) => {
            entries.Add((route, body));
            return Task.FromResult(DrainOutcome.Delivered);
        }, TimeSpan.FromSeconds(10), CancellationToken.None);

        return entries;
    }

    void AnswerAuth() =>
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

    Task<bool> PostEnd(string sessionId, TimeProvider? time = null) =>
        Watch(time).PostSessionEndOnParentExitAsync(sessionId, "/tmp/fake.jsonl", "/repo", "claude", repository: null);

    int EndPosts() => _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/claude").UsingPost()).Count;

    public void Dispose() => _server.Stop();

    [Test]
    public async Task ParentExit_PostsSessionEnd_WithExpectedPayload() {
        // Auth discovery: "None" means no Bearer token needed for subsequent calls.
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        _server.Given(Request.Create().WithPath("/hooks/session-end/claude").UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"generate_whats_done":false}""")
            );

        var sessionId = $"test-{Guid.NewGuid():N}";

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      sessionId,
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "claude",
            repository:     null
        );

        var requests = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/claude").UsingPost());
        await Assert.That(requests.Count).IsEqualTo(1);

        var body = JsonElement.Parse(requests[0].RequestMessage.Body!);
        await Assert.That(body.GetProperty("session_id").GetString()).IsEqualTo(sessionId);
        await Assert.That(body.GetProperty("transcript_path").GetString()).IsEqualTo("/tmp/fake.jsonl");
        await Assert.That(body.GetProperty("cwd").GetString()).IsEqualTo("/repo");
        await Assert.That(body.GetProperty("hook_event_name").GetString()).IsEqualTo("session_end");
        await Assert.That(body.GetProperty("reason").GetString()).IsEqualTo("parent_exited");
    }

    /// <summary>A server that accepts the end with no body owes the watcher nothing to read.</summary>
    [Test, NotInParallel]
    public async Task ParentExit_AcceptsAnEmptySuccessBody() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        _server.Given(Request.Create().WithPath("/hooks/session-end/opencode").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200));

        using var stderr = ConsoleOutput.StartErrorCapture();

        var posted = await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      $"test-{Guid.NewGuid():N}",
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "opencode",
            repository:     null
        );

        await Assert.That(posted).IsTrue();
        await Assert.That(stderr.GetCapturedError()).Contains("session-end POST succeeded");
        await Assert.That(stderr.GetCapturedError()).DoesNotContain("parse failed");
    }

    [Test]
    public async Task ParentExit_IncludesRepository_WhenProvided() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        _server.Given(Request.Create().WithPath("/hooks/session-end/claude").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        var sessionId = $"test-{Guid.NewGuid():N}";

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      sessionId,
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "claude",
            repository: new() {
                Owner    = "kurrent-io",
                RepoName = "kcap",
                Branch   = "main",
            }
        );

        var requests = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/claude").UsingPost());
        await Assert.That(requests.Count).IsEqualTo(1);

        var body = JsonElement.Parse(requests[0].RequestMessage.Body!);
        var repo = body.GetProperty("repository");
        await Assert.That(repo.GetProperty("owner").GetString()).IsEqualTo("kurrent-io");
        await Assert.That(repo.GetProperty("repo_name").GetString()).IsEqualTo("kcap");
        await Assert.That(repo.GetProperty("branch").GetString()).IsEqualTo("main");
    }

    [Test]
    public async Task ParentExit_SkipsPost_ForUnknownVendor() {
        // Vendor is interpolated into the URL path. Validate against a known whitelist
        // to defend against malformed --vendor values producing path traversal or
        // hitting unintended endpoints.
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        // Catch-all for any session-end variant so we can assert nothing was posted.
        _server.Given(Request.Create().WithPath("/hooks/session-end/*").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      $"test-{Guid.NewGuid():N}",
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "../admin",
            repository:     null
        );

        var hits = _server.FindLogEntries(Request.Create().WithPath("/hooks/*").UsingPost());
        await Assert.That(hits.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ParentExit_PostsToVendorSpecificRoute_ForCodex() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        _server.Given(Request.Create().WithPath("/hooks/session-end/codex").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      $"test-{Guid.NewGuid():N}",
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "codex",
            repository:     null
        );

        var codexHits = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/codex").UsingPost());
        var claudeHits = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/claude").UsingPost());
        await Assert.That(codexHits.Count).IsEqualTo(1);
        await Assert.That(claudeHits.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ParentExit_PostsToVendorSpecificRoute_ForKiro() {
        // Kiro has NO session-end hook, so this watcher-synthesized POST on
        // kiro-cli exit is the ONLY way a Kiro session is marked ended — the
        // vendor must be in the whitelist and route to /hooks/session-end/kiro.
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        _server.Given(Request.Create().WithPath("/hooks/session-end/kiro").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      $"test-{Guid.NewGuid():N}",
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "kiro",
            repository:     null
        );

        var kiroHits = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/kiro").UsingPost());
        await Assert.That(kiroHits.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ParentExit_PostsToVendorSpecificRoute_ForPi() {
        // The Pi watcher starts with vendor "pi", so
        // the parent-exit fallback must accept it — otherwise a crashed/closed Pi
        // session stays active until a manual import.
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        _server.Given(Request.Create().WithPath("/hooks/session-end/pi").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      $"test-{Guid.NewGuid():N}",
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "pi",
            repository:     null
        );

        var piHits = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/pi").UsingPost());
        await Assert.That(piHits.Count).IsEqualTo(1);
    }

    [Test]
    public async Task IdleTimeout_PostsSessionEnd_WithIdleTimeoutReason() {
        // When a Codex rollout file goes idle, the watcher calls PostSessionEndOnParentExitAsync
        // with reason "idle_timeout". Validate the payload reaches /hooks/session-end/codex
        // and the reason field is "idle_timeout" (not "parent_exited").
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        _server.Given(Request.Create().WithPath("/hooks/session-end/codex").UsingPost())
            .RespondWith(
                Response.Create()
                    .WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"generate_whats_done":false}""")
            );

        var sessionId = $"test-{Guid.NewGuid():N}";

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      sessionId,
            transcriptPath: "/tmp/fake.jsonl",
            cwd:            "/repo",
            vendor:         "codex",
            repository:     null,
            reason:         "idle_timeout"
        );

        var requests = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/codex").UsingPost());
        await Assert.That(requests.Count).IsEqualTo(1);

        var body = JsonElement.Parse(requests[0].RequestMessage.Body!);
        await Assert.That(body.GetProperty("session_id").GetString()).IsEqualTo(sessionId);
        await Assert.That(body.GetProperty("hook_event_name").GetString()).IsEqualTo("session_end");
        await Assert.That(body.GetProperty("reason").GetString()).IsEqualTo("idle_timeout");
    }

    /// <summary>A server that has not yet seen the watcher disconnect holds the end for its drain timeout.
    /// An end that outlasts the budget is spooled as it was sent, ended_at included, so the drain
    /// replays this exit rather than a later one.</summary>
    [Test]
    public async Task ParentExit_SpoolsTheEnd_WhenTheServerAnswersAfterTheBudget() {
        AnswerAuth();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _server.Given(Request.Create().WithPath("/hooks/session-end/claude").UsingPost())
            .RespondWith(Response.Create().WithCallback(request => {
                received.TrySetResult(request.Body!);
                release.Wait(TimeSpan.FromSeconds(30));
                return new WireMock.ResponseMessage { StatusCode = 200 };
            }));

        var clock     = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var sessionId = $"test{Guid.NewGuid():N}";
        var post      = PostEnd(sessionId, clock);
        var sent      = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));

        clock.Advance(TimeSpan.FromSeconds(16));
        var outcome = await post.WaitAsync(TimeSpan.FromSeconds(10));
        release.Set();

        await Assert.That(outcome).IsTrue();

        var spooled = await Spooled();
        await Assert.That(spooled.Count).IsEqualTo(1);
        await Assert.That(spooled[0].Route).IsEqualTo("session-end/claude");
        await Assert.That(spooled[0].Body).IsEqualTo(sent);
    }

    /// <summary>A refusal the drain would retry is spooled; one it would drop is not, as for every hook post.</summary>
    [Test]
    [Arguments(503, true)]
    [Arguments(401, true)]
    [Arguments(400, false)]
    public async Task ParentExit_SpoolsTheEnd_OnlyForARetryableStatus(int status, bool spooled) {
        AnswerAuth();
        _server.Given(Request.Create().WithPath("/hooks/session-end/claude").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(status));

        var sessionId = $"test{Guid.NewGuid():N}";

        await Assert.That(await PostEnd(sessionId)).IsEqualTo(spooled);
        await Assert.That((await Spooled()).Count).IsEqualTo(spooled ? 1 : 0);
    }

    /// <summary>A direct post would overtake a spooled start, ending a session the server has not started.</summary>
    [Test]
    public async Task ParentExit_QueuesTheEnd_BehindTheSessionsSpooledHooks() {
        AnswerAuth();
        _server.Given(Request.Create().WithPath("/hooks/session-end/claude").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        var sessionId = $"test{Guid.NewGuid():N}";
        Spool().Append(sessionId, "session-start", """{"session_id":"x"}""");

        await Assert.That(await PostEnd(sessionId)).IsTrue();
        await Assert.That(EndPosts()).IsEqualTo(0);

        var spooled = await Spooled();
        await Assert.That(string.Join(",", spooled.Select(e => e.Route))).IsEqualTo("session-start,session-end/claude");
    }

    [Test]
    public async Task ParentExit_FinalizesGeminiSubagents_BeforeSessionEnd() {
        // The watcher's parent-exit fallback must run
        // the Gemini subagent teardown. Gemini fires no subagent-stop hook and its child
        // watchers carry no parent-pid watchdog, so when the parent process dies WITHOUT the
        // session-end hook this is the only thing that finalizes live subagents — otherwise
        // the server keeps SubagentStarted + content but never SubagentCompleted until a
        // manual re-import.
        const string dashedParent = "0a900000-0000-4000-8000-000000000777";
        const string dashedSub    = "57d9b498-2705-4af5-b060-ebaba4878c96";
        const string dashlessSub  = "57d9b49827054af5b060ebaba4878c96";

        using var tmp = new TempDir();
        var chats = tmp.CreateDir("chats");

        var parent = chats.PathTo("session-2026-06-22T14-31-0a900000.jsonl");
        File.WriteAllLines(parent, new[] {
            $$"""{"sessionId":"{{dashedParent}}","projectHash":"h","kind":"main"}""",
            $$"""{"id":"m1","type":"gemini","content":"","toolCalls":[{"id":"invoke_agent__x","name":"invoke_agent","args":{"agent_name":"codebase_investigator"},"agentId":"{{dashedSub}}","status":"success"}]}"""
        });

        var subDir = chats.CreateDir(dashedParent);
        subDir.CreateFile(dashedSub + ".jsonl", new[] {
            $$"""{"sessionId":"{{dashedSub}}","kind":"subagent","directories":[]}""",
            """{"id":"s1","type":"gemini","content":"done"}"""
        });

        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        // 404 watermark → inline drain finds no new lines and posts no transcript batch;
        // subagent-stop must still fire (that is the regression under test).
        _server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(404));
        foreach (var route in new[] { "/hooks/transcript", "/hooks/subagent-stop", "/hooks/session-end/gemini" }) {
            _server.Given(Request.Create().WithPath(route).UsingPost())
                .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));
        }

        await Watch().PostSessionEndOnParentExitAsync(
            sessionId:      "0a900000000040008000000000000777",
            transcriptPath: parent,
            cwd:            "/repo",
            vendor:         "gemini",
            repository:     null
        );

        // subagent-stop was posted, carrying the canonical (dashless) agent_id.
        var stops = _server.FindLogEntries(Request.Create().WithPath("/hooks/subagent-stop").UsingPost());
        await Assert.That(stops.Count).IsEqualTo(1);
        await Assert.That(stops[0].RequestMessage.Body!).Contains($"\"agent_id\":\"{dashlessSub}\"");

        // ... and it landed BEFORE session-end, so SubagentCompleted precedes SessionEnded.
        var postPaths = _server.LogEntries
            .Where(e => e.RequestMessage.Method == "POST")
            .Select(e => e.RequestMessage.Path)
            .ToList();
        await Assert.That(postPaths.IndexOf("/hooks/subagent-stop"))
            .IsLessThan(postPaths.IndexOf("/hooks/session-end/gemini"));
    }

    WatchCommand Watch(IWatcherSpawner spawner) =>
        new(Config.Root, Resolutions.At(_server.Url!, Config.Root), TestHarnesses.Under(Home), new FixedCapacitorHttpClient(), new FixedCredentialSource(),
            TestWatchers.For(Config.Root, Resolutions.At(_server.Url!, Config.Root), new FixedCapacitorHttpClient(), spawner), new GitProviderRouter(),
            TimeProvider.System, TestAccounts.None, Home, new(_server.Url, Config.Root, Resolutions.At(_server.Url!, Config.Root)));

    /// <summary>An end that can be neither posted nor spooled does not end the pass: the requests after it are still
    /// settled, it is retried as the end its hook handed over, never one rebuilt from the watcher, and it goes back
    /// behind a backoff for the spool drain's sweep, with no watcher armed to churn on the same fault.</summary>
    [Test]
    public async Task An_end_neither_posted_nor_spooled_goes_back_and_the_pass_settles_the_rest() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        _server.Given(Request.Create().WithPath("/hooks/session-end/muse").UsingPost().WithBody(new WireMock.Matchers.WildcardMatcher("*epoch-1*")))
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(503));
        _server.Given(Request.Create().WithPath("/hooks/session-end/muse").UsingPost())
            .AtPriority(10).RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));
        File.WriteAllText(Config.Root.Path(HookSpool.DirectoryName), "");

        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        var spawner   = new FakeWatcherSpawner();
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"exit","agent_host_id":"agent-1","daemon_epoch":"epoch-1"}""");
        var first = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"exit","agent_host_id":"agent-1","daemon_epoch":"epoch-2"}""");

        await Watch(spawner).SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "muse", repository: null, run: null, first);

        var epochs = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/muse").UsingPost())
            .Select(e => JsonElement.Parse(e.RequestMessage.Body!).TryGetProperty("daemon_epoch", out var epoch) ? epoch.GetString() : null)
            .ToList();
        await Assert.That(epochs).Contains("epoch-2");
        await Assert.That(epochs.Count(e => e == "epoch-1")).IsEqualTo(2);
        await Assert.That(epochs).DoesNotContain((string?)null);
        await Assert.That(Core.Harness.HandedSessionEndRequest.Exists(paths, sessionId)).IsTrue();
        await Assert.That(Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "check")).IsNull();
        await Assert.That(spawner.Spawned).IsEmpty();
    }

    /// <summary>An end the session was resumed past is dropped before anything else judges it, and the resumed run gets
    /// a watcher: this one is leaving.</summary>
    [Test]
    public async Task A_handed_end_resumed_past_is_dropped_and_a_successor_armed() {
        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        var spawner   = new FakeWatcherSpawner();
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"other","agent_host_id":"agent-1","daemon_epoch":"epoch-1"}""", vendor: "codex");
        var handed = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;
        Core.Harness.HandedSessionEndRequest.MarkResumed(paths, sessionId);

        await Watch(spawner).SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "codex", repository: null, run: null, handed);

        await Assert.That(_server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/codex").UsingPost())).IsEmpty();
        await Assert.That(File.Exists(handed.ClaimedPath)).IsFalse();
        await Assert.That(spawner.Spawned.Count).IsEqualTo(1);
    }

    /// <summary>An end the previous Codex process handed over after another process resumed the session is not the
    /// session's, whatever order the resume and the end were written in; the successor follows the resumed process and
    /// reads the rollout its claim named.</summary>
    [Test]
    public async Task An_end_of_a_process_the_session_moved_on_from_is_dropped() {
        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        var spawner   = new FakeWatcherSpawner();
        AgentSessions.OnThisMachine(Config.Root).Claim(Environment.ProcessId, SessionId.Parse(sessionId)!,
            new ClaimOrigin("codex", _server.Url, "/tmp/resumed.jsonl", "/repo"));
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId, """{"hook_event_name":"SessionEnd","reason":"other"}""", _server.Url, vendor: "codex", agentPid: 1);
        var handed = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;

        await Watch(spawner).SettleHandedEndsAsync(sessionId, "/tmp/old.jsonl", cwd: "/old", "codex", repository: null, run: null, handed);

        await Assert.That(_server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/codex").UsingPost())).IsEmpty();
        await Assert.That(File.Exists(handed.ClaimedPath)).IsFalse();
        var successor = spawner.Spawned.Single();
        await Assert.That(successor.TranscriptPath).IsEqualTo("/tmp/resumed.jsonl");
        await Assert.That(successor.ParentPid).IsEqualTo(Environment.ProcessId);
    }

    /// <summary>An end the Codex hook hands over as the daemon stops its agent keeping the session is that run's exit, not
    /// the session's: the relaunched agent carries the session on. An end another run of the session hands over is still
    /// posted.</summary>
    [Test]
    [Arguments("agent-1", false)]
    [Arguments("agent-2", true)]
    public async Task A_handed_end_of_an_agent_stopped_keeping_its_session_is_dropped(string kept, bool posted) {
        AnswerAuth();
        _server.Given(Request.Create().WithPath("/hooks/session-end/codex").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));
        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        WatcherStop.MarkKept(paths, sessionId, kept);
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"other","agent_host_id":"agent-1"}""", _server.Url, vendor: "codex");
        var handed = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;

        await Watch().SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "codex", repository: null, run: null, handed);

        await Assert.That(_server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/codex").UsingPost()).Count).IsEqualTo(posted ? 1 : 0);
        await Assert.That(File.Exists(handed.ClaimedPath)).IsFalse();
    }

    /// <summary>A person who disabled the session gets neither its children's stops nor its end: the claim just goes.</summary>
    [Test]
    public async Task A_handed_end_of_a_disabled_session_is_dropped_unsent() {
        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId, """{"hook_event_name":"SessionEnd","reason":"other"}""", vendor: "codex");
        var handed = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;
        DisabledSessions.Mark(sessionId, Config.Root);

        await Watch().SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "codex", repository: null, run: null, handed);

        await Assert.That(_server.LogEntries.Where(e => e.RequestMessage.Method == "POST")).IsEmpty();
        await Assert.That(File.Exists(handed.ClaimedPath)).IsFalse();
    }

    /// <summary>An end lost on its first attempt and rejected on its retry is dropped, not put back to be rejected again.</summary>
    [Test]
    public async Task A_handed_end_rejected_on_its_retry_is_not_put_back() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        _server.Given(Request.Create().WithPath("/hooks/session-end/muse").UsingPost()).InScenario("retry").WillSetStateTo("rejecting")
            .RespondWith(Response.Create().WithStatusCode(503));
        _server.Given(Request.Create().WithPath("/hooks/session-end/muse").UsingPost()).InScenario("retry").WhenStateIs("rejecting")
            .RespondWith(Response.Create().WithStatusCode(400));
        File.WriteAllText(Config.Root.Path(HookSpool.DirectoryName), "");

        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId, """{"hook_event_name":"SessionEnd","reason":"exit"}""");
        var handed = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;

        await Watch().SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "muse", repository: null, run: null, handed);

        await Assert.That(Core.Harness.HandedSessionEndRequest.Exists(paths, sessionId)).IsFalse();
        await Assert.That(File.Exists(handed.ClaimedPath)).IsFalse();
    }

    /// <summary>A handed end the server rejects is dropped, as every rejected hook payload is: it is not put back, and no
    /// watcher is armed to send it again, which would re-arm against a rejection that never clears.</summary>
    [Test]
    public async Task A_rejected_handed_end_is_dropped_not_retried() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        _server.Given(Request.Create().WithPath("/hooks/session-end/muse").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(400));

        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        var spawner   = new FakeWatcherSpawner();
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"exit","agent_host_id":"agent-1","daemon_epoch":"epoch-1"}""");
        var handed = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;

        await Watch(spawner).SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "muse", repository: null, run: null, handed);

        await Assert.That(_server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/muse").UsingPost()).Count).IsEqualTo(1);
        await Assert.That(Core.Harness.HandedSessionEndRequest.Exists(paths, sessionId)).IsFalse();
        await Assert.That(File.Exists(handed.ClaimedPath)).IsFalse();
        await Assert.That(spawner.Spawned).IsEmpty();
    }

    /// <summary>A watcher takes only the handed ends meant for the server it posts to: one a hook handed over for
    /// another server, after the profile moved, is left for that server's drain rather than posted here.</summary>
    [Test]
    public async Task A_watcher_leaves_a_handed_end_meant_for_another_server() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        _server.Given(Request.Create().WithPath("/hooks/session-end/muse").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"exit","agent_host_id":"agent-1","daemon_epoch":"epoch-1"}""", _server.Url);
        var own = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"exit","agent_host_id":"agent-1","daemon_epoch":"epoch-2"}""", "https://other.example");

        await Watch().SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "muse", repository: null, run: null, own);

        var epochs = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/muse").UsingPost())
            .Select(e => JsonElement.Parse(e.RequestMessage.Body!).GetProperty("daemon_epoch").GetString())
            .ToList();
        await Assert.That(epochs).IsEquivalentTo(new string?[] { "epoch-1" });
        await Assert.That(Core.Harness.HandedSessionEndRequest.Exists(paths, sessionId)).IsTrue();
    }

    /// <summary>A watcher settles every handed end before it exits, not only the one it claimed: one handed over after
    /// its claim was made would otherwise wait for a watcher nobody arms, since its hook saw this one alive.</summary>
    [Test]
    public async Task A_watcher_settles_a_handed_end_that_arrived_after_its_claim() {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));
        _server.Given(Request.Create().WithPath("/hooks/session-end/muse").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"generate_whats_done":false}"""));

        var sessionId = Guid.NewGuid().ToString("N");
        var paths     = WatcherPaths.FromEnvironment(Config.Root);
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"exit","agent_host_id":"agent-1","daemon_epoch":"epoch-1"}""");
        var claimed = Core.Harness.HandedSessionEndRequest.TryClaim(paths, sessionId, "test")!;
        Core.Harness.HandedSessionEndRequest.Write(paths, sessionId,
            """{"hook_event_name":"SessionEnd","reason":"exit","agent_host_id":"agent-1","daemon_epoch":"epoch-2"}""");

        await Watch().SettleHandedEndsAsync(sessionId, "/tmp/fake.jsonl", cwd: null, "muse", repository: null, run: null, claimed);

        var epochs = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-end/muse").UsingPost())
            .Select(e => JsonElement.Parse(e.RequestMessage.Body!).GetProperty("daemon_epoch").GetString())
            .ToList();
        await Assert.That(epochs).IsEquivalentTo(new string?[] { "epoch-1", "epoch-2" });
        await Assert.That(Core.Harness.HandedSessionEndRequest.Exists(paths, sessionId)).IsFalse();
    }
}
