using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Commands.Harness;
using Capacitor.Cli.Core;
using Capacitor.Cli.Tests.Unit.SessionStartMemory;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Policy;
using Capacitor.Cli.Core.Resume;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Harness.Claude;
using Capacitor.Cli.Plans;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Cli.SessionStartMemory;

namespace Capacitor.Cli.Tests.Unit.Commands.Harness;

// Shares the AuthProviderDiscoveryCache cohort with the rest of the assembly's /auth/config
// stubbers, so this class's own stub cannot race one of theirs.
[NotInParallel("AuthProviderDiscoveryCache")]
public class ClaudeHookCommandTests {

    [TempHome] public required TempHome Home { get; init; }

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [TempDir] public required TempDir Tmp { get; init; }

    const string Sid = "9dc2775376454e4691ecc2d69973c152";

    /// <summary>What a fresh session-start hook may spend before its safety reserve.</summary>
    static readonly int SessionStartWorkMs = (int)(ClaudeHookCommand.SessionStartCeiling - HookBudget.Safety).TotalMilliseconds;

    /// <summary>A hook clock frozen <paramref name="elapsed"/> into its ceiling, so a near-exhausted
    /// budget can be asserted without sleeping into it. Only for the paths that give up on the
    /// arithmetic alone: a wait bounded by this budget can never come due, because nothing advances
    /// it.</summary>
    static HookClock Aged(TimeSpan elapsed) {
        var time  = new FakeTimeProvider();
        var clock = new HookClock(time);
        time.Advance(elapsed);
        return clock;
    }

    /// <summary>A hook clock <paramref name="elapsed"/> into its ceiling that keeps running in real time, so a
    /// wait bounded by what is left of its budget comes due without sitting out the whole ceiling.</summary>
    static HookClock Late(TimeSpan elapsed) {
        var time  = new HeadStartTimeProvider();
        var clock = new HookClock(time);
        time.Skip(elapsed);
        return clock;
    }

    // The harness nudge fires unless an on-disk stamp throttles it, and a private root starts with
    // none — these tests assert on the memory fragment alone. Claim the window explicitly instead of
    // relying on whichever sibling test happened to claim it in the shared config dir first.
    static void ThrottleHarnessNudge(ConfigRoot root) =>
        new HarnessOfferStore(root, TimeProvider.System).TryClaimCheck(HarnessNudgeEmitter.CheckThrottle);

    // Repo detection spawns git when the cwd is on disk, and those probes are capped at the
    // remaining hook budget. A slow one leaves nothing for the POST, the event is spooled, and
    // an assertion on the live request never sees it.
    static string AbsentCwd(TempDir tmp) => tmp.PathTo("missing").Replace("\\", @"\\");

    [Before(Test)]
    public void ThrottleNudgeForThisRoot() => ThrottleHarnessNudge(Config.Root);

    [Test]
    public async Task session_start_posts_to_session_start_route() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}""");
        await Assert.That(fx.RouteOrder).Contains("session-start");
    }

    /// <summary>kcap's own headless run is never captured, even when <c>KCAP_SKIP</c> did not reach the
    /// hook: either mark is enough, and nothing is posted or spooled for it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_kcap_helper_run_is_not_captured(bool byId) {
        var sid = byId ? ClaudeHelperRun.NewSessionId() : Guid.NewGuid().ToString();
        var cwd = byId ? AbsentCwd(Tmp) : "/tmp/" + ClaudeHelperRun.WorkingDirName(Guid.NewGuid().ToString());
        using var fx = new Fixture(Config.Root);

        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{cwd}}"}""");

        await Assert.That(fx.RouteOrder).IsEmpty();
        await Assert.That(fx.ServerRequestCount).IsEqualTo(0);
        // Any spelling of the id: the hook spools under the dashless one.
        await Assert.That(fx.Spool.SessionIdsWithBacklog()).IsEmpty();
    }

    static string Lifecycle(string eventName, string sessionId, string cwd) =>
        new JsonObject { ["hook_event_name"] = eventName, ["session_id"] = sessionId, ["cwd"] = cwd }.ToJsonString();

    /// <summary>A session out of the profile's scope at its start stays quiet until it ends, even once its cwd moves
    /// into scope. The title prompt reads only the exclusion marker, so without one the first prompt asks for a
    /// title nobody records.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_session_started_out_of_scope_stays_quiet_until_it_ends(bool clientUnavailable) {
        var allowed  = Tmp.CreateDir("allowed");
        var outside  = Tmp.PathTo("outside");
        var sid      = Guid.NewGuid().ToString();
        using var fx = new Fixture(Config.Root, profile: new Profile { AllowedPaths = [allowed] });

        await fx.EnterAsync(Lifecycle("SessionStart", sid, outside), clientUnavailable);

        await using var title = new StringWriter();
        var prompt = new JsonObject {
            ["hook_event_name"] = "UserPromptSubmit", ["session_id"] = sid, ["prompt"] = "hi", ["permission_mode"] = "bypassPermissions",
        }.ToJsonString();
        ClaudeTitlePrompt.Handle(prompt, Config.Root, new WatcherPaths(Tmp.PathTo("watchers")), bashTool: true, title, TextWriter.Null);
        await Assert.That(title.ToString()).IsEqualTo("");

        await fx.EnterAsync(Lifecycle("Stop", sid, allowed.PathTo("missing")), clientUnavailable);
        await Assert.That(fx.RouteOrder).IsEmpty();
        await Assert.That(fx.Spool.SessionIdsWithBacklog()).IsEmpty();

        await fx.EnterAsync(Lifecycle("SessionEnd", sid, outside), clientUnavailable);
        await Assert.That(DisabledSessions.IsDisabled(sid.Replace("-", ""), Config.Root)).IsFalse();
    }

    /// <summary>The exclusion marker keeps the run quiet but not its permission prompts, which still reach the
    /// handler (ungoverned, no watcher) as they do when a later probe finds the session out of scope.</summary>
    [Test]
    public async Task a_permission_request_in_a_run_excluded_at_its_start_still_reaches_the_handler() {
        var allowed  = Tmp.CreateDir("allowed");
        var sid      = Guid.NewGuid().ToString();
        using var fx = new Fixture(Config.Root, profile: new Profile { AllowedPaths = [allowed] }) { LanesOnStub = true };
        await fx.EnterAsync(Lifecycle("SessionStart", sid, Tmp.PathTo("outside")));

        await fx.HandleAsync(new JsonObject {
            ["hook_event_name"] = "PermissionRequest", ["session_id"] = sid, ["cwd"] = allowed.PathTo("missing"),
            ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = "ls" },
        }.ToJsonString());

        await Assert.That(fx.RouteOrder).IsEquivalentTo(["permission-record"]);
    }

    /// <summary>Pins the seam's position: <c>PreToolUse</c> is decided before a client is ever built,
    /// so an unreachable server or a slow auth probe — both of which return early from
    /// <c>HandleWithDeps</c> — cannot silently disable a deny. The injected factory throws, so any
    /// client construction ahead of the branch fails the test rather than passing quietly.</summary>
    [Test]
    public async Task pre_tool_use_is_decided_before_any_client_is_created() {
        using var fx = new Fixture(Config.Root);
        File.WriteAllText(Config.Root.Path("approvals.yaml"),
            "version: 1\nrules:\n  - match: { kind: shell, command: \"git push --force*\" }\n    outcome: deny\n");
        var stdout = new StringWriter();

        var exit = await new ClaudeHookCommand(Config.Root, fx.Profiles, new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, fx.Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
            .HandleWithDeps(fx.Spool, new StringReader(
                $$"""{"hook_event_name":"PreToolUse","session_id":"{{Sid}}","tool_name":"Bash","tool_input":{"command":"git push --force"},"cwd":"/tmp"}"""),
                () => throw new InvalidOperationException("the seam must decide before a client exists"),
                stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout.ToString()).Contains("\"permissionDecision\":\"deny\"");
        // Spool-first: the decision is a local line, and nothing reached the network.
        await Assert.That(new HookSpool(Config.Root, TimeProvider.System, fx.Profiles.Resolution.ServerUrl).HasBacklog(Sid)).IsTrue();
        await Assert.That(fx.ServerRequestCount).IsEqualTo(0);
        await Assert.That(fx.RouteOrder).IsEmpty();
    }

    /// <summary>The seam decides ahead of every other fail-open boundary in this method, so an
    /// unforeseen throw inside its branch must still exit 0. A non-zero exit is Claude's opaque
    /// hook-error banner, and for a natively auto-allowed tool the deny that never got written
    /// lets the call run.</summary>
    [Test]
    public async Task pre_tool_use_fails_open_when_the_branch_throws() {
        using var fx = new Fixture(Config.Root);
        File.WriteAllText(Config.Root.Path("approvals.yaml"),
            "version: 1\nrules:\n  - match: { kind: shell, command: \"git push --force*\" }\n    outcome: deny\n");
        var stdout = new ClosedPipeWriter();

        var exit = await new ClaudeHookCommand(Config.Root, fx.Profiles, new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, fx.Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
            .HandleWithDeps(fx.Spool, new StringReader(
                $$"""{"hook_event_name":"PreToolUse","session_id":"{{Sid}}","tool_name":"Bash","tool_input":{"command":"git push --force"},"cwd":"/tmp"}"""),
                () => throw new InvalidOperationException("the seam must decide before a client exists"),
                stdout);

        await Assert.That(exit).IsEqualTo(0);
        // Non-vacuous: the exit came out of the catch, not from a branch that never reached the write.
        await Assert.That(stdout.Attempted).IsTrue();
    }

    // ── Approval-policy lifecycle: build at session-start, expire per turn, evict at session-end ──

    /// <summary>The snapshot is built eagerly at session-start and a loss surfaces on the hook's own
    /// stdout, which must stay a single JSON object.</summary>
    [Test]
    public async Task session_start_surfaces_a_degraded_policy_snapshot() {
        // A server-scope field in a user document — parsed, then refused, so the file is dropped
        // with a degradation rather than silently ignored.
        File.WriteAllText(Config.Root.Path("approvals.yaml"), "version: 1\nenforcement: strict\n");
        using var fx = new Fixture(Config.Root);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"/tmp"}"""),
            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        var notice = JsonNode.Parse(stdout.ToString().Trim());
        await Assert.That(notice!["systemMessage"]!.GetValue<string>()).Contains("approval policy degraded");
        // Built eagerly, not on the first tool call: the snapshot that governs the session is frozen here.
        await Assert.That(new PolicySnapshotStore(Config.Root).TryLoad(Sid)).IsNotNull();
    }

    /// <summary>A degraded snapshot and a server-rejected credential both want the session-start
    /// stdout. Claude reads that stdout as a single value, so the two notices share one object or
    /// one of them is lost — and a second object would cost the reader both.</summary>
    [Test, NotInParallel]
    public async Task session_start_merges_a_policy_degradation_into_the_401_notice() {
        using var absent = new TempDir();
        File.WriteAllText(Config.Root.Path("approvals.yaml"), "version: 1\nenforcement: strict\n");
        using var fx = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}"""),
            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(lines.Length).IsEqualTo(1);
        var written = JsonNode.Parse(lines[0]) as JsonObject;
        await Assert.That(written).IsNotNull();
        var message = written!["systemMessage"]!.GetValue<string>();
        await Assert.That(message).Contains(AuthRejectionNotice.RecordingNotice(StoredCredentialState.LooksValid));
        await Assert.That(message).Contains("approval policy degraded");
    }

    /// <summary>Whatever else the session start has to say, a folder kcap can't write to is said once, in the one object
    /// Claude reads.</summary>
    [Test, NotInParallel, ExcludeOn(TUnit.Core.Enums.OS.Windows)] // Unix permissions
    [Arguments(AuthStatus.Ok, HttpStatusCode.OK, false)]
    [Arguments(AuthStatus.Ok, HttpStatusCode.OK, true)]
    [Arguments(AuthStatus.Ok, HttpStatusCode.Unauthorized, false)]
    [Arguments(AuthStatus.Expired, HttpStatusCode.OK, false)]
    public async Task session_start_says_kcap_cannot_write_its_data(AuthStatus auth, HttpStatusCode answer, bool everywhere) {
        using var absent = new TempDir();
        using var fx     = new Fixture(Config.Root, answer);
        var       stdout = new StringWriter { NewLine = "\n" };
        var       spool  = Directory.CreateDirectory(Config.Root.Path(HookSpool.DirectoryName)).FullName;
        // With nothing writable the watcher can't start either, which must not cost the user the reason.
        var       closed = everywhere ? Config.Root.Directory : spool;

        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
                fx.Client, auth, fx.Spool, new StringReader(
                    $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","transcript_path":"/none","cwd":"{{AbsentCwd(absent)}}"}"""),
                stdout: stdout);

            await Assert.That(exit).IsEqualTo(0);
        } finally {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(lines.Length).IsEqualTo(1);
        await Assert.That(JsonNode.Parse(lines[0])!["systemMessage"]!.GetValue<string>())
            .EndsWith($"[kcap] kcap can't write to {closed}. Check the folder's permissions.");
    }

    /// <summary>The degraded arm never reaches HandleCore, so without its own freeze the first
    /// PreToolUse would build the snapshot against files edited since the session began — the
    /// per-session freeze silently lost exactly when the server is unreachable.</summary>
    [Test]
    public async Task session_start_freezes_the_policy_snapshot_on_the_degraded_arm() {
        File.WriteAllText(Config.Root.Path("approvals.yaml"), "version: 1\nenforcement: strict\n");
        using var fx = new Fixture(Config.Root);
        var stdout = new StringWriter { NewLine = "\n" };

        // Unusable URL: no client is ever built, so HandleWithDeps returns from the degraded arm.
        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("not-a-url", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("not-a-url", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
            .HandleWithDeps(fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"/tmp"}"""),
                () => throw new InvalidOperationException("no client is buildable for an unusable URL"),
                stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(new PolicySnapshotStore(Config.Root).TryLoad(Sid)).IsNotNull();
        // The degradation still reaches the user, as one object — this arm writes no other.
        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(lines.Length).IsEqualTo(1);
        await Assert.That(JsonNode.Parse(lines[0])!["systemMessage"]!.GetValue<string>())
            .Contains("approval policy degraded");
    }

    /// <summary>The degraded arm runs late, with little of the session-start budget left before Claude kills the hook. A
    /// daemon that takes the hand-over and never answers must not spend what the watcher's start needs: on a clock nothing
    /// moves, any wait on the daemon here would never end.</summary>
    [Test, ExcludeOn(TUnit.Core.Enums.OS.Windows)] // Unix-domain socket path
    public async Task A_late_degraded_session_start_starts_its_watcher_without_waiting_on_a_hung_daemon() {
        using var fx      = new Fixture(Config.Root);
        using var daemons = new TempDaemonStore();
        var time     = new FakeTimeProvider();
        var clock    = new HookClock(time);
        var profiles = Resolutions.At("http://127.0.0.1:1", Config.Root);
        var paths    = new WatcherPaths(Tmp.CreateDir("watchers"));
        var spawner  = new FakeWatcherSpawner();
        time.Advance(ClaudeHookCommand.SessionStartCeiling - HookBudget.Safety - TimeSpan.FromMilliseconds(300));

        DaemonRecordingMarker.Sync(daemons.Store, "daemon-a", recording: true);
        await using var daemon = new FakeRecordingDaemon(daemons.Store.SocketPath("daemon-a"), Core.LocalIpc.RecordingIpc.TerminalCapability);
        var watchers = new WatcherManager(
            Config.Root, profiles, new FixedCapacitorHttpClient(), SystemProcessStarter.Instance, paths, spawner, time,
            new LocalDaemonRecording(daemons.Store, HostedAgent.Terminal, daemonName: null,
                new TerminalHandOff("daemon-a", "default", "http://127.0.0.1:1", Config.Root.Directory, paths.Directory, _ => Home.Path, (_, _) => new ProcessIncarnation(4242, "test:claude")), time),
            HostedAgent.Terminal);
        using var input = new StringReader($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","transcript_path":"/t/{{Sid}}.jsonl","cwd":"/tmp"}""");

        var exit = await new ClaudeHookCommand(Config.Root, profiles, clock, Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), watchers, FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
            .HandleWithDeps(fx.Spool, input, () => Task.FromException<AuthAttempt>(new HttpRequestException("auth is down")))
            .WithinDeadlineAsync("the degraded arm");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(spawner.Keys).IsEquivalentTo([Sid]);
        await Assert.That(daemon.Received).IsEmpty();
    }

    /// <summary>The degraded arm spools the end without reaching the stamp the posted path applies, and its replay
    /// may land after a resume, so it carries the run identity too.</summary>
    [Test]
    public async Task A_hosted_session_end_spooled_on_the_degraded_arm_names_its_agent_and_daemon_epoch() {
        using var fx = new Fixture(Config.Root);
        var hosted   = new HostedAgent("agent-1", false, DaemonBridge.None) { DaemonEpoch = "epoch-1" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("not-a-url", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), hosted, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("not-a-url", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
            .HandleWithDeps(fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}"""),
                () => throw new InvalidOperationException("no client is buildable for an unusable URL"));

        await Assert.That(exit).IsEqualTo(0);
        var content = await File.ReadAllTextAsync(fx.SpoolFiles.Single());
        await Assert.That(content).Contains("\"route\":\"session-end\"");
        await Assert.That(content).Contains("agent_host_id");
        await Assert.That(content).Contains("agent-1");
        await Assert.That(content).Contains("daemon_epoch");
        await Assert.That(content).Contains("epoch-1");
    }

    [Test]
    public async Task stop_clears_the_turn_journal() {
        var journal = new PolicyDecisionJournal(Config.Root);
        journal.RecordAsk(Sid, null, "h1");
        await Assert.That(File.Exists(Config.Root.Path("policy", "journal", $"{Sid}.json"))).IsTrue();
        using var fx = new Fixture(Config.Root);

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","cwd":"/tmp"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(journal.Consume(Sid, null, "h1").PendingAsk).IsFalse();
    }

    [Test]
    public async Task session_end_stamps_the_policy_pass_through_count() {
        new PolicyDecisionJournal(Config.Root).IncrementPassThrough(Sid);
        using var fx = new Fixture(Config.Root);

        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(exit).IsEqualTo(0);
        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..]);
        await Assert.That(body!["policy_pass_through_count"]!.GetValue<long>()).IsEqualTo(1L);
    }

    /// <summary>A start posted live for a session whose spooled end was delivered leaves a note in the spool, so
    /// the run's later spooled hooks are not taken for the ended run's stragglers.</summary>
    [Test]
    public async Task A_session_start_posted_for_an_ended_session_notes_the_new_run() {
        using var fx = new Fixture(Config.Root);
        fx.Spool.MarkEnded(Sid);

        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal))).IsTrue();
        await Assert.That(fx.Spool.HasBacklog(Sid)).IsTrue();
    }

    /// <summary>Every hosted hook names its run, so a spooled one can be told apart from a straggler of the
    /// run whose end the spool already delivered.</summary>
    [Test]
    [Arguments("SessionEnd", "/hooks/session-end")]
    [Arguments("Stop", "/hooks/stop")]
    [Arguments("SessionStart", "/hooks/session-start")]
    public async Task A_hosted_hook_names_its_agent_and_daemon_epoch(string hookEvent, string route) {
        using var fx = new Fixture(Config.Root) { Hosted = new HostedAgent("agent-1", false, DaemonBridge.None) { DaemonEpoch = "epoch-1" } };

        await fx.HandleAsync($$"""{"hook_event_name":"{{hookEvent}}","session_id":"{{Sid}}","cwd":"/tmp"}""");

        var posted = fx.Sent.Single(s => s.StartsWith($"{route}|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!;
        await Assert.That(body["agent_host_id"]!.GetValue<string>()).IsEqualTo("agent-1");
        await Assert.That(body["daemon_epoch"]!.GetValue<string>()).IsEqualTo("epoch-1");
    }

    [Test, NotInParallel]
    public async Task Session_end_for_a_resuming_hosted_agent_posts_nothing() {
        using var daemons = new TempDaemonStore();
        ResumeLedgerStore.For(daemons.Store, "daemon-1").Write(ResumeLedgerEntries.For("agent-1", ResumeState.Resuming));
        using var dir = EnvScope.Exclusive("KCAP_DAEMONS_DIR", daemons.Directory);
        using var fx  = new Fixture(Config.Root) { Hosted = new HostedAgent("agent-1", false, DaemonBridge.None) };

        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal))).IsFalse();
    }

    [Test, NotInParallel]
    public async Task Session_end_for_a_running_hosted_agent_still_posts() {
        using var daemons = new TempDaemonStore();
        ResumeLedgerStore.For(daemons.Store, "daemon-1").Write(ResumeLedgerEntries.For("agent-1", ResumeState.Running));
        using var dir = EnvScope.Exclusive("KCAP_DAEMONS_DIR", daemons.Directory);
        using var fx  = new Fixture(Config.Root) { Hosted = new HostedAgent("agent-1", false, DaemonBridge.None) };

        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal))).IsTrue();
    }

    static readonly ProcessIncarnation Claude = new(4242, "mac:1:2");

    /// <summary>The daemon posted the end of this process's run when it exited with no hook in time, so the hook's own
    /// would be a second one.</summary>
    [Test]
    public async Task A_session_end_the_daemon_posted_for_this_process_is_not_posted_again() {
        using var fx = new Fixture(Config.Root) { EndingProcess = Claude };
        SessionEndRecord.TryClaim(WatcherPaths.FromEnvironment(Config.Root), Sid, Claude, DateTimeOffset.UtcNow);
        SessionEndRecord.MarkPosted(WatcherPaths.FromEnvironment(Config.Root), Sid, Claude, DateTimeOffset.UtcNow);

        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal))).IsFalse();
        await Assert.That(fx.Spool.HasBacklog(Sid)).IsFalse();
    }

    /// <summary>A claim nobody marked posted for longer than any hook takes lost its claimer, so this hook takes it over,
    /// posts, and marks it posted so nobody posts it after.</summary>
    [Test]
    public async Task A_hook_takes_over_a_stale_unposted_claim_and_marks_it_posted() {
        using var fx = new Fixture(Config.Root) { EndingProcess = Claude };
        var paths = WatcherPaths.FromEnvironment(Config.Root);
        SessionEndRecord.TryClaim(paths, Sid, Claude, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));

        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal))).IsTrue();
        await Assert.That(SessionEndRecord.TryClaim(paths, Sid, Claude, DateTimeOffset.UtcNow)).IsEqualTo(SessionEndTurn.Done);
    }

    /// <summary>The server refusing the end it claimed is as final as taking it, so the daemon does not take the claim over
    /// to post an end of its own. The claim is stale already, so only a settled record stops that take-over.</summary>
    [Test]
    public async Task A_session_end_the_server_refused_settles_its_claim() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.BadRequest) { EndingProcess = Claude };
        var paths = WatcherPaths.FromEnvironment(Config.Root);
        SessionEndRecord.TryClaim(paths, Sid, Claude, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));

        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal))).IsTrue();
        await Assert.That(SessionEndRecord.TryClaim(paths, Sid, Claude, DateTimeOffset.UtcNow)).IsEqualTo(SessionEndTurn.Done);
    }

    [Test]
    public async Task A_session_end_the_server_refused_with_no_claim_leaves_no_record() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.BadRequest) { EndingProcess = Claude };

        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal))).IsTrue();
        await Assert.That(SessionEndRecord.Exists(WatcherPaths.FromEnvironment(Config.Root), Sid, Claude)).IsFalse();
    }

    /// <summary>A resumed run in another process owes its own end, however soon after the first it comes.</summary>
    [Test]
    public async Task An_end_the_daemon_posted_for_another_process_does_not_hold_back_this_one() {
        using var fx = new Fixture(Config.Root) { EndingProcess = Claude };
        SessionEndRecord.TryClaim(WatcherPaths.FromEnvironment(Config.Root), Sid, new ProcessIncarnation(4343, "mac:1:2"), DateTimeOffset.UtcNow);

        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(fx.Sent.Any(s => s.StartsWith("/hooks/session-end|", StringComparison.Ordinal))).IsTrue();
    }

    /// <summary>The degraded arm spools the end it would post, and a spooled second end is a second end all the same.</summary>
    [Test]
    public async Task A_session_end_the_daemon_posted_for_this_process_is_not_spooled_on_the_degraded_arm() {
        using var fx = new Fixture(Config.Root);
        SessionEndRecord.TryClaim(WatcherPaths.FromEnvironment(Config.Root), Sid, Claude, DateTimeOffset.UtcNow);
        SessionEndRecord.MarkPosted(WatcherPaths.FromEnvironment(Config.Root), Sid, Claude, DateTimeOffset.UtcNow);
        using var input = new StringReader($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("not-a-url", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("not-a-url", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None, endingProcess: () => Claude)
            .HandleWithDeps(fx.Spool, input, () => throw new InvalidOperationException("no client is buildable for an unusable URL"));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.SpoolFiles).IsEmpty();
    }

    /// <summary>Session-end is the only eviction the policy directories get, so what it leaves
    /// behind accumulates for the life of the config dir.</summary>
    [Test]
    public async Task session_end_evicts_the_sessions_policy_files() {
        var store = new PolicySnapshotStore(Config.Root);
        store.LoadOrBuild(Sid, null);
        var journal = new PolicyDecisionJournal(Config.Root);
        journal.RecordAsk(Sid, "call-1", "h1");
        var marker = Config.Root.Path("policy", "uploaded", $"{Sid}-0123456789abcdef");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, "");
        await Assert.That(store.TryLoad(Sid)).IsNotNull();
        await Assert.That(File.Exists(Config.Root.Path("policy", "journal", $"{Sid}.json"))).IsTrue();

        using var fx = new Fixture(Config.Root);
        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","cwd":"/tmp"}""");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(store.TryLoad(Sid)).IsNull();
        await Assert.That(journal.Consume(Sid, "call-1", "h1").ExactOutcome).IsNull();
        await Assert.That(File.Exists(marker)).IsFalse();
    }

    [Test]
    public async Task memory_store_initialization_failure_does_not_suppress_session_start_capture() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        MemoryStoreProbe.Poison(Config.Root);

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.RouteOrder).Contains("session-start");
    }

    [Test, NotInParallel]
    public async Task disabled_memory_index_does_not_construct_the_lease_store() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.MemoryIndexBody = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]"""; // decoy — must never be fetched
        var hook = new ClaudeHookCommand(Config.Root, Resolutions.Of(new Profile { DisableMemoryIndex = true }, serverUrl: "http://localhost"), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.Of(new Profile { DisableMemoryIndex = true }, serverUrl: "http://localhost"), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None);

        var exit = await hook.HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}"""));

        await Assert.That(exit).IsEqualTo(0);
        // The store creates its root on construction, so an absent directory is the guard having
        // returned before it was built — the provider would also decline, but only later.
        await Assert.That(MemoryStoreProbe.WasBuilt(Config.Root)).IsFalse();
        await Assert.That(fx.MemoryIndexRequested).IsFalse();
        await Assert.That(fx.RouteOrder).Contains("session-start");
    }

    // ── In-agent version nudge gated on update_check ────────────────────────────────────────

    [Test, NotInParallel]
    public async Task update_check_off_suppresses_the_in_agent_nudge_even_when_server_reports_a_newer_version() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"version": "999.0.0"}""" };
        var stdout = new StringWriter();

        var hook = new ClaudeHookCommand(Config.Root, Resolutions.Of(new Profile { UpdateCheck = false }, serverUrl: fx.MemoryServerUrl), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.Of(new Profile { UpdateCheck = false }, serverUrl: fx.MemoryServerUrl), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None);

        var exit = await hook.HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}"""),

            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        var ctx = stdout.ToString();
        await Assert.That(ctx).DoesNotContain("999.0.0");
        await Assert.That(ctx).DoesNotContain("kcap update");
    }

    /// <summary>Non-vacuous control for the test above: with update_check on (the default), the
    /// same newer-version server response still produces the in-agent nudge fragment — proves the
    /// gate suppresses the fragment specifically because of the opt-out, not because the fixture
    /// never produces one.</summary>
    [Test, NotInParallel]
    public async Task update_check_on_still_emits_the_in_agent_nudge_for_a_newer_server_version() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"version": "999.0.0"}""" };
        var stdout = new StringWriter();

        var hook = new ClaudeHookCommand(Config.Root, Resolutions.Of(new Profile { UpdateCheck = true }, serverUrl: fx.MemoryServerUrl), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.Of(new Profile { UpdateCheck = true }, serverUrl: fx.MemoryServerUrl), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None);

        var exit = await hook.HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}"""),

            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        var ctx = stdout.ToString();
        await Assert.That(ctx).Contains("999.0.0");
        await Assert.That(ctx).Contains("kcap update");
    }

    // ── SessionStart team-memory index: behavioral baseline ─────────────────────────────────
    // Characterizes today's byte-level SessionStart output on the shared
    // SessionStartMemoryOrchestrator/ContextProvider/LeaseStore foundation (StartMemoryIndexTask
    // below) — memory-index GET runs parallel with the session-start POST, joined within the hook
    // budget, composed with lessons/version-nudge into one hookSpecificOutput.additionalContext
    // envelope — so a future change to that wiring can't silently regress it.

    [Test, NotInParallel]
    public async Task session_start_joins_lessons_nudge_and_memory_fragments_in_order() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        const string responseJson =
            """{"top_clusters":[{"text":"seal secrets","category":"safety"},{"text":"run tests first","category":"agent_guidance"}],"version":"999.999.999"}""";
        fx.RespondJson = responseJson;
        fx.MemoryIndexBody = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]""";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var responseNode     = JsonNode.Parse(responseJson);
        var expectedLessons  = SessionGuidelinesEmitter.BuildFragment(responseNode, disabled: false);
        var expectedNudge    = VersionNudgeEmitter.BuildFragment(responseNode, CapacitorVersion.CurrentDisplay());
        var expectedMemory   = MemoryIndexEmitter.BuildFragment(JsonNode.Parse(fx.MemoryIndexBody), disabled: false);
        var expectedEnvelope = SessionStartAdditionalContext.BuildEnvelope(expectedLessons, expectedNudge, expectedMemory);

        // Byte-exact: today's wiring order is lessons, then nudge, then memory — joined by
        // BuildEnvelope and written via a single Console.WriteLine (hence the trailing "\n").
        await Assert.That(stdout).IsEqualTo(expectedEnvelope + "\n");

        var ctx        = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        var lessonsIdx = ctx.IndexOf("## Known patterns", StringComparison.Ordinal);
        var nudgeIdx   = ctx.IndexOf("newer kcap version", StringComparison.Ordinal);
        var memoryIdx  = ctx.IndexOf("Team memory", StringComparison.Ordinal);
        await Assert.That(lessonsIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(nudgeIdx).IsGreaterThan(lessonsIdx);
        await Assert.That(memoryIdx).IsGreaterThan(nudgeIdx);
    }

    // Cross-vendor isolation: Claude's guidelines come from the hook POST response (top_clusters), NOT
    // the /api/repositories/{hash}/guidelines/delivery GET the non-Claude harnesses use. Claude keeps a
    // memory-only provider, so it must NEVER issue a guidelines GET — pinned here so a future refactor
    // can't silently route Claude through the composite and double-fetch/reorder its envelope.
    [Test, NotInParallel]
    public async Task session_start_never_issues_a_guidelines_get() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = """{"top_clusters":[{"text":"seal secrets","category":"safety"}],"version":"1.0.0"}""";
        fx.MemoryIndexBody = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]""";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, _) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.MemoryIndexRequested).IsTrue();
        var paths = fx.Sent.Select(s => s.Split('|', 2)[0]).ToList();
        await Assert.That(paths.Any(p => p.Contains("/guidelines", StringComparison.Ordinal))).IsFalse();
        await Assert.That(paths.Any(p => p.Contains("/api/repositories/", StringComparison.Ordinal))).IsFalse();
    }

    [Test, NotInParallel]
    public async Task session_start_with_only_a_ready_memory_index_emits_just_the_memory_fragment() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = "{}"; // no top_clusters/version — lessons and nudge fragments are both null
        fx.MemoryIndexBody = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]""";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var expectedMemory   = MemoryIndexEmitter.BuildFragment(JsonNode.Parse(fx.MemoryIndexBody), disabled: false);
        var expectedEnvelope = SessionStartAdditionalContext.BuildEnvelope(null, null, expectedMemory);
        await Assert.That(stdout).IsEqualTo(expectedEnvelope + "\n");
        await Assert.That(stdout).Contains("Team memory");
    }

    // ── What a hosted session and a flow participant are given ─────────────────────────────

    const string FullAck =
        """{"top_clusters":[{"text":"seal secrets","category":"safety"}],"coordination_notices":[{"text":"Sam is also on AUTH-12"}],"version":"999.999.999"}""";

    static HostedAgent Participant => new("agent-1", true, DaemonBridge.None) { Kind = HostedSessionKind.FlowParticipant };

    static HostedAgent HostedNonParticipant => new("agent-1", true, DaemonBridge.None) { Kind = HostedSessionKind.HostedAgent };

    async Task<(string Context, Fixture Fx)> StartSessionAsync(HostedAgent hosted, string ack = FullAck) {
        var fx = new Fixture(Config.Root) {
            RespondJson     = ack,
            MemoryIndexBody     = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]""",
            FlowDefinitionsBody = ProactiveCatalog,
            Hosted              = hosted
        };
        fx.RegisterClaudeMcpServer("kcap-workitems", "kcap-plans", "kcap-flows");
        new FirstRunNoticeStore(Config.Root).Arm();

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        return (JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>(), fx);
    }

    /// <summary>The control the two tests below are measured against: the same fixture gives an
    /// interactive session every fragment.</summary>
    [Test, NotInParallel]
    public async Task an_interactive_session_gets_every_fragment() {
        var (ctx, fx) = await StartSessionAsync(HostedAgent.Terminal);
        using var _ = fx;

        await Assert.That(ctx).Contains("seal secrets");
        await Assert.That(ctx).Contains("## Coordination notices");
        await Assert.That(ctx).Contains("newer kcap version");
        await Assert.That(ctx).Contains("Team memory");
        await Assert.That(ctx).Contains("## Work items");
        await Assert.That(ctx).Contains("## Plans");
        await Assert.That(ctx).Contains("Flows you may offer");
        await Assert.That(ctx).Contains("## kcap is set up");
    }

    [Test, NotInParallel]
    public async Task a_flow_participant_gets_only_the_guidelines_and_coordination_notices() {
        var (ctx, fx) = await StartSessionAsync(Participant);
        using var _ = fx;

        await Assert.That(ctx).Contains("seal secrets");
        await Assert.That(ctx).Contains("## Coordination notices");
        await Assert.That(ctx).DoesNotContain("newer kcap version");
        await Assert.That(ctx).DoesNotContain("Team memory");
        await Assert.That(ctx).DoesNotContain("## Work items");
        await Assert.That(ctx).DoesNotContain("## Plans");
        await Assert.That(ctx).DoesNotContain("kcap session id:");
        await Assert.That(ctx).DoesNotContain("## kcap is set up");
        await Assert.That(ctx).DoesNotContain("Flows you may offer");
        await Assert.That(fx.MemoryIndexRequested).IsFalse();
        await Assert.That(fx.FlowDefinitionsRequestCount).IsEqualTo(0);

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        await Assert.That(JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!["next_work"]).IsNull();
    }

    /// <summary>A hosted agent drives its own work, so it keeps the driver guidance its loaded
    /// servers support, and loses only what is meant for a person's first session.</summary>
    [Test, NotInParallel]
    public async Task a_hosted_agent_keeps_the_driver_guidance_and_loses_the_onboarding() {
        var (ctx, fx) = await StartSessionAsync(HostedNonParticipant);
        using var _ = fx;

        await Assert.That(ctx).Contains("Team memory");
        await Assert.That(ctx).Contains("## Work items");
        await Assert.That(ctx).Contains("## Plans");
        await Assert.That(ctx).DoesNotContain("newer kcap version");
        await Assert.That(ctx).DoesNotContain("## kcap is set up");
    }

    /// <summary>Withholding the notice must not spend it: it belongs to the person's next session.</summary>
    [Test, NotInParallel]
    public async Task a_hosted_session_leaves_the_first_run_notice_armed() {
        var (_, fx) = await StartSessionAsync(HostedNonParticipant);
        using var __ = fx;

        await Assert.That(new FirstRunNoticeStore(Config.Root).TryClaim()).IsTrue();
    }

    /// <summary>A launch the daemon did not mark still narrows on the kind the server resolved.</summary>
    [Test, NotInParallel]
    public async Task a_participant_named_only_by_the_ack_loses_the_same_fragments() {
        var (ctx, fx) = await StartSessionAsync(HostedAgent.Terminal,
            """{"top_clusters":[{"text":"seal secrets","category":"safety"}],"version":"999.999.999","session_kind":"flow_participant","flow_role":"reviewer"}""");
        using var _ = fx;

        await Assert.That(ctx).Contains("seal secrets");
        await Assert.That(ctx).DoesNotContain("newer kcap version");
        await Assert.That(ctx).DoesNotContain("Team memory");
        await Assert.That(ctx).DoesNotContain("## Work items");
        await Assert.That(ctx).DoesNotContain("## Plans");
        await Assert.That(ctx).DoesNotContain("## kcap is set up");
    }

    const string ProactiveCatalog = """{"definitions":[{"id":"code-review","offer":"proactive","when_to_use":"After a change is complete."}]}""";

    [Test, NotInParallel]
    public async Task session_start_offers_proactive_flows_when_kcap_flows_is_registered() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = "{}", FlowDefinitionsBody = ProactiveCatalog };
        fx.RegisterClaudeMcpServer("kcap-flows");

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains("Flows you may offer");
        await Assert.That(stdout).Contains("- code-review: After a change is complete.");
    }

    [Test, NotInParallel]
    public async Task without_the_flows_mcp_server_flows_are_neither_requested_nor_offered() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = "{}", FlowDefinitionsBody = ProactiveCatalog };

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.FlowDefinitionsRequestCount).IsEqualTo(0);
        await Assert.That(stdout).DoesNotContain("Flows you may offer");
    }

    [Test, NotInParallel]
    public async Task with_memory_disabled_the_flows_offer_still_arrives() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, profile: new Profile { DisableMemoryIndex = true }) { RespondJson = "{}", FlowDefinitionsBody = ProactiveCatalog };
        fx.RegisterClaudeMcpServer("kcap-flows");

        var sid = Guid.NewGuid().ToString("N");
        var (_, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));

        await Assert.That(stdout).Contains("Flows you may offer");
        await Assert.That(fx.MemoryIndexRequested).IsFalse();
    }

    [Test, NotInParallel]
    public async Task session_start_with_an_empty_memory_index_array_emits_nothing() {
        // CompleteWithoutContext disposition (a successful, empty fetch) — with no lessons/nudge
        // either, BuildEnvelope collapses to null and NOTHING is written to stdout at all.
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = "{}";
        fx.MemoryIndexBody = "[]";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.MemoryIndexRequested).IsTrue();
        await Assert.That(stdout).IsEqualTo("");
    }

    [Test, NotInParallel]
    public async Task session_start_carries_the_projects_lead_in_into_additional_context() {
        // End of the whole path: the CLI asks for projects, the server answers in the object shape,
        // and the lead-in reaches the harness envelope. The index is deliberately EMPTY, so the
        // projects are the only thing keeping the hook from writing nothing at all.
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = "{}";
        fx.MemoryIndexBody = """{"entries":[],"projects":[{"slug":"capacitor","name":"kcap"}]}""";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        var query = fx.MemoryIndexQuery;
        await Assert.That(query).Contains("include=projects");
        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx).Contains(
            "This repo belongs to project \"capacitor\" (kcap). " +
            "Save learnings that span its repos with project: \"capacitor\".");
        await Assert.That(ctx).DoesNotContain("## Team memory");
    }

    [Test, NotInParallel]
    public async Task session_start_with_a_204_memory_index_response_emits_nothing() {
        // The provider special-cases 204 NoContent as CompleteWithoutContext without even
        // reading a body.
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = "{}";
        fx.MemoryIndexStatus = HttpStatusCode.NoContent;
        fx.MemoryIndexBody = "";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.MemoryIndexRequested).IsTrue();
        await Assert.That(stdout).IsEqualTo("");
    }

    [Test, NotInParallel]
    public async Task session_start_with_a_5xx_memory_index_response_emits_nothing_and_does_not_fail_the_hook() {
        // RetryableFailure disposition — fail-open: the hook still succeeds and nothing about
        // the memory fetch surfaces in the envelope (there is none, since lessons/nudge are
        // absent here too).
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = "{}";
        fx.MemoryIndexStatus = HttpStatusCode.InternalServerError;
        fx.MemoryIndexBody = "";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.MemoryIndexRequested).IsTrue();
        await Assert.That(stdout).IsEqualTo("");
    }

    [Test, NotInParallel]
    public async Task memory_fetch_is_not_repeated_on_a_second_session_start_for_the_same_session() {
        // Once the shared lease store commits a disposition — Ready OR CompleteWithoutContext —
        // for a session_id, a later SessionStart for that SAME session never re-fetches: a
        // resolved, non-repeating lifecycle is exactly-once, not "repeat until non-empty".
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = "{}";
        fx.MemoryIndexBody = "[]"; // CompleteWithoutContext on the first call
        var sid = Guid.NewGuid().ToString("N");
        var payload = $$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}""";

        var (exit1, stdout1) = await RunCapturingStdoutAsync(() => fx.HandleAsync(payload));
        await Assert.That(exit1).IsEqualTo(0);
        await Assert.That(stdout1).IsEqualTo("");
        await Assert.That(fx.MemoryIndexRequestCount).IsEqualTo(1);

        // A decoy non-empty index — if the second call re-fetched, this WOULD surface.
        fx.MemoryIndexBody = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]""";

        var (exit2, stdout2) = await RunCapturingStdoutAsync(() => fx.HandleAsync(payload));
        await Assert.That(exit2).IsEqualTo(0);
        await Assert.That(stdout2).IsEqualTo("");
        await Assert.That(fx.MemoryIndexRequestCount).IsEqualTo(1); // NOT re-fetched
    }

    /// <summary>A compaction drops what SessionStart gave the agent, so each one is a delivery of its own: the
    /// startup start has already spent the session's lease, which is what a second compaction would also meet.</summary>
    [Test, NotInParallel]
    public async Task every_compaction_gives_a_hosted_agent_its_memory_flows_and_wake_up_steering_again() {
        using var fx = new Fixture(Config.Root) {
            RespondJson         = "{}",
            MemoryIndexBody     = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]""",
            FlowDefinitionsBody = ProactiveCatalog,
            Hosted              = HostedNonParticipant,
            TakesWakeUps        = true
        };
        fx.RegisterClaudeMcpServer("kcap-flows");
        var sid = Guid.NewGuid().ToString("N");

        foreach (var source in new[] { "startup", "compact", "compact" }) {
            var (exit, stdout) = await RunCapturingStdoutAsync(() =>
                fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"{{source}}"}"""));

            await Assert.That(exit).IsEqualTo(0);
            var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
            await Assert.That(ctx).Contains("Team memory");
            await Assert.That(ctx).Contains("- code-review: After a change is complete.");
            await Assert.That(ctx).Contains(SessionStartFlowsLane.WakeUpNudge);
        }
    }

    /// <summary>A failed SessionStart POST answers without waiting for the memory lane, and the lane failing
    /// afterwards writes nothing: a late line would land in whatever else shares the process's stderr.
    /// Redirects the process-global Console.Error, so it runs alone.</summary>
    [Test, NotInParallel]
    public async Task memory_lane_failing_after_the_hook_answered_writes_nothing_to_stderr() {
        using var absent = new TempDir();
        // A malformed index fails the lane, and holding it lets the hook answer first.
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError) {
            MemoryIndexBody = "[", MemoryIndexDelay = TimeSpan.FromMilliseconds(500)
        };
        using var capture = ConsoleOutput.StartErrorCapture("\n");

        var sid = Guid.NewGuid().ToString("N");
        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}""");
        var answered = capture.GetCapturedError();
        // A server logs a request once it has answered it.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!fx.MemoryIndexRequested && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Task.Delay(TimeSpan.FromSeconds(1));

        await Assert.That(fx.MemoryIndexRequested).IsTrue();
        await Assert.That(answered).DoesNotContain("lane skipped");
        await Assert.That(capture.GetCapturedError()).IsEqualTo(answered);
    }

    [Test, NotInParallel]
    public async Task memory_index_get_timing_out_does_not_suppress_lessons_or_nudge() {
        // The memory-index GET runs in parallel with the POST and is joined ONLY within the
        // remaining hook budget: a GET that outlives that budget yields a null fragment
        // (fail-open) without delaying — or breaking — the lessons fragment the same response
        // already carries.
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        // Enough left for the session-start POST that carries the lessons on a loaded runner.
        var left = TimeSpan.FromSeconds(1.5);
        // Past what is left of the budget, so only the budget can end the wait; teardown waits out this server delay.
        fx.MemoryIndexDelay = left + TimeSpan.FromSeconds(1);
        fx.RespondJson = """{"top_clusters":[{"text":"seal secrets","category":"safety"}]}""";

        var sid = Guid.NewGuid().ToString("N");
        var sw  = System.Diagnostics.Stopwatch.StartNew();
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}""",
                clock: Late(ClaudeHookCommand.SessionStartCeiling - HookBudget.Safety - left)));
        sw.Stop();

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(sw.Elapsed).IsLessThan(fx.MemoryIndexDelay);
        await Assert.That(stdout).Contains("## Known patterns"); // lessons fragment still injected
        await Assert.That(stdout).DoesNotContain("Team memory"); // memory fragment never joined in time
    }

    [Test, NotInParallel]
    public async Task exhausted_budget_before_the_memory_task_starts_never_touches_the_provider() {
        // When HookBudget.Remaining("session-start") is already <= 0 by the time
        // StartMemoryIndexTask is reached, the memory subsystem must never touch the network at
        // all (same short-circuit as the `disabled` guard) — and, at that point, neither can the
        // session-start POST itself, which the ordering/spool path below already covers.
        using var fx = new Fixture(Config.Root);
        fx.MemoryIndexBody = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]"""; // decoy
        fx.RespondJson = """{"top_clusters":[{"text":"seal secrets","category":"safety"}]}""";

        var sid = Guid.NewGuid().ToString("N");
        var exit = await fx.HandleAsync(
            $$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"/tmp","source":"startup"}""",
            elapsed: ClaudeHookCommand.SessionStartCeiling - HookBudget.Safety);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.MemoryIndexRequested).IsFalse();
    }

    [Test, NotInParallel]
    public async Task memory_index_ready_is_discarded_when_the_session_start_post_fails() {
        // GET-succeeds-but-POST-fails: the POST failure short-circuits BEFORE the response is
        // ever read, so no envelope is built at all — even a Ready memory fragment never
        // surfaces. The memory task may be left running in the background (abandoned).
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        fx.MemoryIndexBody = """[{"memory_id":"m1","slug":"s","audience":"org","description":"d","kind":"preference"}]""";

        var sid = Guid.NewGuid().ToString("N");
        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEqualTo("");
        await Assert.That(fx.SpoolFiles.Any()).IsTrue(); // still durably spooled for retry
    }

    [Test, NotInParallel]
    public async Task session_start_states_the_session_id_when_no_nudge_carries_it() {
        using var fx = new Fixture(Config.Root) { RespondJson = "{}" };
        fx.RegisterClaudeMcpServer("kcap-flows");
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).Contains("kcap session id:");

        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx).Contains($"kcap session id: `{sid}`.");
    }

    [Test, NotInParallel]
    public async Task session_start_leaves_the_session_id_line_out_when_the_work_items_nudge_carries_the_id() {
        using var fx = new Fixture(Config.Root) { RespondJson = "{}" };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);

        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx).Contains("## Work items");
        await Assert.That(ctx).Contains($"`{sid}`");
        await Assert.That(ctx).DoesNotContain("kcap session id:");
    }

    /// <summary>Pins that a memory index far past Claude Code's context cap is what gets trimmed, not
    /// the plans nudge or the flows offer: the index alone must exceed the cap, otherwise this proves nothing.</summary>
    [Test, NotInParallel]
    public async Task session_start_keeps_the_plans_nudge_and_the_flows_offer_when_the_memory_index_overflows_the_context_cap() {
        using var fx = new Fixture(Config.Root) { RespondJson = "{}", FlowDefinitionsBody = ProactiveCatalog };
        fx.RegisterClaudeMcpServer("kcap-plans", "kcap-flows");
        var entries = Enumerable.Range(0, 150).Select(i => new JsonObject {
            ["memory_id"] = $"m{i}", ["slug"] = $"slug-{i}", ["audience"] = "team",
            ["description"] = new string('d', 200), ["kind"] = "project",
        });
        fx.MemoryIndexBody = new JsonArray([.. entries]).ToJsonString();
        var fullIndex = MemoryIndexEmitter.BuildFragment(JsonNode.Parse(fx.MemoryIndexBody), disabled: false)!;
        await Assert.That(fullIndex.Length).IsGreaterThan(SessionStartAdditionalContext.MaxContextChars);
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx.Length).IsLessThanOrEqualTo(SessionStartAdditionalContext.MaxContextChars);
        await Assert.That(ctx).Contains("## Plans");
        await Assert.That(ctx).Contains("## Team memory");
        await Assert.That(ctx.IndexOf("## Plans", StringComparison.Ordinal))
            .IsLessThan(ctx.IndexOf("## Team memory", StringComparison.Ordinal));
        await Assert.That(ctx).Contains("- code-review: After a change is complete.");
    }

    /// <summary>Pins that guidelines rendered ahead of the plans nudge cannot crowd it out, and that
    /// guidelines over the cap keep their head rather than vanishing.</summary>
    [Test, NotInParallel]
    public async Task session_start_keeps_the_plans_nudge_and_the_guidelines_head_when_guidelines_overflow_the_cap() {
        var clusters = Enumerable.Range(0, 150).Select(i => new JsonObject {
            ["text"] = $"guideline {i} " + new string('g', 100), ["category"] = "agent_guidance",
        });
        using var fx = new Fixture(Config.Root) {
            RespondJson = new JsonObject { ["top_clusters"] = new JsonArray([.. clusters]) }.ToJsonString()
        };
        fx.RegisterClaudeMcpServer("kcap-plans");
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx.Length).IsLessThanOrEqualTo(SessionStartAdditionalContext.MaxContextChars);
        await Assert.That(ctx).Contains("## Plans");
        await Assert.That(ctx).Contains("- guideline 0 ");
        await Assert.That(ctx).DoesNotContain("- guideline 149 ");
    }

    static string PlanReadPayload(string sid, string path, string content = "# Plan\n- [ ] one") =>
        new JsonObject {
            ["hook_event_name"] = "PostToolUse", ["session_id"] = sid, ["cwd"] = "/repo", ["tool_name"] = "Read",
            ["tool_input"]      = new JsonObject { ["file_path"] = path },
            ["tool_response"]   = new JsonObject { ["type"] = "text", ["file"] = new JsonObject { ["filePath"] = path, ["content"] = content } },
        }.ToJsonString();

    static int PlanReadPosts(Fixture fx) => fx.Sent.Count(s => s.StartsWith("/hooks/plan-read|", StringComparison.Ordinal));

    [Test]
    public async Task plan_read_hands_the_server_nudge_to_the_agent_once_per_document() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"nudge":"declare it"}""" };
        fx.RegisterClaudeMcpServer("kcap-plans");
        var sid = Guid.NewGuid().ToString();
        var payload = PlanReadPayload(sid, "/repo/docs/plans/x.md");

        var first = new StringWriter();
        await fx.PlanReadAsync(payload, first);
        var second = new StringWriter();
        await fx.PlanReadAsync(payload, second);

        var output = JsonNode.Parse(first.ToString())!["hookSpecificOutput"]!;
        await Assert.That(output["hookEventName"]!.GetValue<string>()).IsEqualTo("PostToolUse");
        await Assert.That(output["additionalContext"]!.GetValue<string>()).IsEqualTo("declare it");
        await Assert.That(second.ToString()).IsEqualTo("");
        await Assert.That(PlanReadPosts(fx)).IsEqualTo(1);

        var posted = JsonNode.Parse(fx.Sent.Single(s => s.StartsWith("/hooks/plan-read|", StringComparison.Ordinal)).Split('|', 2)[1])!;
        await Assert.That(posted["session_id"]!.GetValue<string>()).IsEqualTo(sid.Replace("-", ""));
        await Assert.That(posted["path"]!.GetValue<string>()).IsEqualTo("/repo/docs/plans/x.md");
        await Assert.That(posted["content"]!.GetValue<string>()).IsEqualTo("# Plan\n- [ ] one");
    }

    [Test]
    public async Task plan_read_asks_again_after_an_empty_answer() {
        using var fx = new Fixture(Config.Root) { RespondJson = "{}" };
        fx.RegisterClaudeMcpServer("kcap-plans");
        var payload = PlanReadPayload(Guid.NewGuid().ToString(), "/repo/docs/plans/x.md");

        var stdout = new StringWriter();
        await fx.PlanReadAsync(payload, stdout);
        await fx.PlanReadAsync(payload, stdout);

        await Assert.That(stdout.ToString()).IsEqualTo("");
        await Assert.That(PlanReadPosts(fx)).IsEqualTo(2);
    }

    [Test]
    public async Task plan_read_never_asks_about_a_file_that_is_not_markdown() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"nudge":"declare it"}""" };
        fx.RegisterClaudeMcpServer("kcap-plans");

        var stdout = new StringWriter();
        await fx.PlanReadAsync(PlanReadPayload(Guid.NewGuid().ToString(), "/repo/docs/plans/x.cs"), stdout);

        await Assert.That(stdout.ToString()).IsEqualTo("");
        await Assert.That(PlanReadPosts(fx)).IsEqualTo(0);
    }

    [Test]
    public async Task plan_read_stays_silent_when_kcap_plans_is_not_registered() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"nudge":"declare it"}""" };

        var stdout = new StringWriter();
        await fx.PlanReadAsync(PlanReadPayload(Guid.NewGuid().ToString(), "/repo/docs/plans/x.md"), stdout);

        await Assert.That(stdout.ToString()).IsEqualTo("");
        await Assert.That(PlanReadPosts(fx)).IsEqualTo(0);
    }

    [Test]
    public async Task plan_read_honours_the_plans_nudge_opt_out() {
        using var fx = new Fixture(Config.Root, profile: new Profile { DisablePlansNudge = true }) { RespondJson = """{"nudge":"declare it"}""" };
        fx.RegisterClaudeMcpServer("kcap-plans");

        var stdout = new StringWriter();
        await fx.PlanReadAsync(PlanReadPayload(Guid.NewGuid().ToString(), "/repo/docs/plans/x.md"), stdout);

        await Assert.That(stdout.ToString()).IsEqualTo("");
        await Assert.That(PlanReadPosts(fx)).IsEqualTo(0);
    }

    static string PlanEditPayload(string sid, string tool, string path) =>
        new JsonObject {
            ["hook_event_name"] = "PostToolUse", ["session_id"] = sid, ["cwd"] = "/repo", ["tool_name"] = tool,
            ["tool_input"]      = new JsonObject { ["file_path"] = path },
        }.ToJsonString();

    static List<JsonNode> DocumentPosts(Fixture fx) =>
        [.. fx.Sent.Where(s => s.StartsWith("/api/plans/documents|", StringComparison.Ordinal)).Select(s => JsonNode.Parse(s.Split('|', 2)[1])!)];

    /// <summary>A repo holding a spec the session declared as arguing from a design, recorded in the
    /// ledger the way the plans MCP server records it.</summary>
    (string Sid, string Spec) DeclaredSpec(string serverUrl) {
        var root = Tmp.CreateDir("repo");
        root.CreateDir(".git");
        var spec = root.CreateFile(["docs", "spec.md"], "# Spec\n");
        root.CreateFile(["docs", "design.md"], "# Design\n");
        var sid = Guid.NewGuid().ToString();
        var canonical = sid.Replace("-", "");
        var declared = McpPlansServer.BuildDeclaration(
            new JsonObject { ["session_id"] = canonical, ["kind"] = "spec", ["path"] = "docs/spec.md", ["argues_from"] = "docs/design.md", ["work_item_id"] = "wi-1" },
            root, root);
        new DeclaredDocumentLedger(Config.Root, TimeProvider.System).Record(canonical, declared.Document, serverUrl);
        return (sid, spec);
    }

    [Test]
    [Arguments("Write")]
    [Arguments("Edit")]
    [Arguments("MultiEdit")]
    public async Task plan_edit_declares_a_declared_document_again_with_its_current_text(string tool) {
        using var fx = new Fixture(Config.Root);
        var (sid, spec) = DeclaredSpec(fx.MemoryServerUrl);
        File.WriteAllText(spec, "# Spec, revised\n");

        await fx.PlanEditAsync(PlanEditPayload(sid, tool, spec));

        var posted = DocumentPosts(fx).Single();
        await Assert.That(posted["session_id"]!.GetValue<string>()).IsEqualTo(sid.Replace("-", ""));
        await Assert.That(posted["kind"]!.GetValue<string>()).IsEqualTo("spec");
        await Assert.That(posted["path"]!.GetValue<string>()).IsEqualTo("docs/spec.md");
        await Assert.That(posted["argues_from"]!.GetValue<string>()).IsEqualTo("docs/design.md");
        await Assert.That(posted["work_item_id"]!.GetValue<string>()).IsEqualTo("wi-1");
        await Assert.That(posted["content"]!.GetValue<string>()).IsEqualTo("# Spec, revised\n");
    }

    [Test]
    public async Task plan_edit_leaves_a_file_the_session_never_declared_alone() {
        using var fx = new Fixture(Config.Root);
        var (sid, _) = DeclaredSpec(fx.MemoryServerUrl);
        var other = Tmp.CreateFile(["repo", "docs", "notes.md"], "# Notes\n");

        await fx.PlanEditAsync(PlanEditPayload(sid, "Edit", other));
        await fx.PlanEditAsync(PlanEditPayload(Guid.NewGuid().ToString(), "Edit", Tmp.PathTo("repo", "docs", "spec.md")));

        await Assert.That(DocumentPosts(fx)).IsEmpty();
    }

    [Test]
    public async Task plan_edit_ignores_a_tool_that_does_not_write_the_file() {
        using var fx = new Fixture(Config.Root);
        var (sid, spec) = DeclaredSpec(fx.MemoryServerUrl);

        await fx.PlanEditAsync(PlanEditPayload(sid, "Read", spec));

        await Assert.That(DocumentPosts(fx)).IsEmpty();
    }

    [Test]
    public async Task plan_edit_reads_the_document_only_once_it_holds_it() {
        using var fx = new Fixture(Config.Root);
        var (sid, spec) = DeclaredSpec(fx.MemoryServerUrl);
        var held = await new DeclaredDocumentLedger(Config.Root, TimeProvider.System).LockAsync(sid.Replace("-", ""), spec, TimeSpan.Zero);
        File.WriteAllText(spec, "# Spec, first\n");

        var refresh = fx.PlanEditAsync(PlanEditPayload(sid, "Edit", spec));
        await Task.Delay(200);
        File.WriteAllText(spec, "# Spec, second\n");
        held!.Dispose();
        await refresh;

        await Assert.That(DocumentPosts(fx).Single()["content"]!.GetValue<string>()).IsEqualTo("# Spec, second\n");
    }

    [Test]
    public async Task plan_edit_replays_the_declaration_recorded_while_it_waited() {
        using var fx = new Fixture(Config.Root);
        var (sid, spec) = DeclaredSpec(fx.MemoryServerUrl);
        var canonical = sid.Replace("-", "");
        var ledger = new DeclaredDocumentLedger(Config.Root, TimeProvider.System);
        var held = await ledger.LockAsync(canonical, spec, TimeSpan.Zero);

        var refresh = fx.PlanEditAsync(PlanEditPayload(sid, "Edit", spec));
        await Task.Delay(200);
        ledger.Record(canonical, ledger.Find(canonical, spec, fx.MemoryServerUrl)! with { Kind = "plan", ArguesFrom = null, WorkItemId = "wi-2" }, fx.MemoryServerUrl);
        held!.Dispose();
        await refresh;

        var posted = DocumentPosts(fx).Single();
        await Assert.That(posted["kind"]!.GetValue<string>()).IsEqualTo("plan");
        await Assert.That(posted["work_item_id"]!.GetValue<string>()).IsEqualTo("wi-2");
        await Assert.That(posted.AsObject().ContainsKey("argues_from")).IsFalse();
    }

    [Test]
    public async Task plan_edit_never_sends_a_document_to_a_server_that_did_not_accept_it() {
        using var fx = new Fixture(Config.Root);
        var (sid, spec) = DeclaredSpec("https://other.example");

        await fx.PlanEditAsync(PlanEditPayload(sid, "Edit", spec));

        await Assert.That(DocumentPosts(fx)).IsEmpty();
    }

    [Test]
    public async Task a_resumed_session_still_refreshes_what_it_declared_before_it_ended() {
        using var fx = new Fixture(Config.Root);
        var (sid, spec) = DeclaredSpec(fx.MemoryServerUrl);

        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{sid}}","cwd":"/repo","reason":"exit"}""");
        await fx.PlanEditAsync(PlanEditPayload(sid, "Edit", spec));

        await Assert.That(DocumentPosts(fx).Count).IsEqualTo(1);
    }

    static string TaskListPayload(string sid, string tool, JsonObject? input = null) =>
        new JsonObject {
            ["hook_event_name"] = "PostToolUse", ["session_id"] = sid, ["cwd"] = "/repo", ["tool_name"] = tool,
            ["tool_input"]      = input ?? new JsonObject(),
        }.ToJsonString();

    static string LedgerPayload(string sid, string command) => TaskListPayload(sid, "Bash", new JsonObject { ["command"] = command });
    static string LedgerStart(string sid) => LedgerPayload(sid, "printf '# SDD ledger\\n' > progress.md");
    static string LedgerDone(string sid) => LedgerPayload(sid, "echo \"Task 1: complete\" >> progress.md");

    static async Task<string> TaskListOnce(Fixture fx, string payload) {
        var stdout = new StringWriter();
        await fx.TaskListAsync(payload, stdout);
        return stdout.ToString();
    }

    [Test]
    public async Task task_list_reminds_once_on_start_and_once_on_first_completion() {
        using var fx = new Fixture(Config.Root);
        fx.RegisterClaudeMcpServer("kcap-plans");
        var sid = Guid.NewGuid().ToString();

        var created       = await TaskListOnce(fx, LedgerStart(sid));
        var createdAgain  = await TaskListOnce(fx, LedgerStart(sid));
        var completed     = await TaskListOnce(fx, LedgerDone(sid));
        var completedNext = await TaskListOnce(fx, LedgerDone(sid));

        var output = JsonNode.Parse(created)!["hookSpecificOutput"]!;
        await Assert.That(output["hookEventName"]!.GetValue<string>()).IsEqualTo("PostToolUse");
        await Assert.That(output["additionalContext"]!.GetValue<string>()).Contains("`set_plan_tasks`");
        await Assert.That(createdAgain).IsEqualTo("");
        await Assert.That(JsonNode.Parse(completed)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>()).Contains("finished task");
        await Assert.That(completedNext).IsEqualTo("");
        await Assert.That(fx.Sent).IsEmpty();
    }

    [Test]
    public async Task task_list_stays_silent_once_the_session_writes_a_kcap_plan() {
        using var fx = new Fixture(Config.Root);
        fx.RegisterClaudeMcpServer("kcap-plans");
        var sid = Guid.NewGuid().ToString();

        await TaskListOnce(fx, TaskListPayload(sid, "mcp__plugin_kcap_kcap-plans__set_plan_tasks"));

        await Assert.That(await TaskListOnce(fx, LedgerStart(sid))).IsEqualTo("");
        await Assert.That(await TaskListOnce(fx, LedgerDone(sid))).IsEqualTo("");
    }

    [Test]
    public async Task task_list_reminds_on_a_ledger_append_even_after_a_declared_spec() {
        using var fx = new Fixture(Config.Root);
        fx.RegisterClaudeMcpServer("kcap-plans");
        var sid = Guid.NewGuid().ToString();
        await TaskListOnce(fx, TaskListPayload(sid, "mcp__plugin_kcap_kcap-plans__declare_plan_document"));
        var append = TaskListPayload(sid, "Bash", new JsonObject { ["command"] = "echo \"Task 1: complete\" >> \"$S/progress.md\"" });

        var first  = await TaskListOnce(fx, append);
        var second = await TaskListOnce(fx, append);

        await Assert.That(JsonNode.Parse(first)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>()).Contains("ledger");
        await Assert.That(second).IsEqualTo("");
    }

    [Test]
    public async Task task_list_records_nothing_for_a_disabled_session() {
        using var fx = new Fixture(Config.Root);
        fx.RegisterClaudeMcpServer("kcap-plans");
        var sid = Guid.NewGuid().ToString();
        DisabledSessions.Mark(sid.Replace("-", ""), Config.Root);

        await TaskListOnce(fx, TaskListPayload(sid, "mcp__kcap-plans__set_plan_tasks"));

        await Assert.That(new TaskListNudgeLedger(Config.Root).HasPlan(sid.Replace("-", ""))).IsFalse();
    }

    static string PlanResult(string sid, string tool, string answer) {
        var hook = JsonNode.Parse(TaskListPayload(sid, tool))!.AsObject();
        hook["tool_response"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = answer });
        return hook.ToJsonString();
    }

    [Test]
    public async Task task_list_points_out_a_dispatch_the_plan_has_not_caught_up_with() {
        using var fx = new Fixture(Config.Root);
        fx.RegisterClaudeMcpServer("kcap-plans");
        var sid = Guid.NewGuid().ToString();
        await TaskListOnce(fx, PlanResult(sid, "mcp__plugin_kcap_kcap-plans__set_plan_tasks",
            """{"plan_id":"p","tasks":[{"task_id":"a1","ordinal":1,"title":"Task 1: one","status":"pending"},{"task_id":"b2","ordinal":2,"title":"Task 2: two","status":"pending"}]}"""));
        var dispatch = TaskListPayload(sid, "Agent", new JsonObject { ["description"] = "Implement Task 1: one" });

        var first  = await TaskListOnce(fx, dispatch);
        var second = await TaskListOnce(fx, dispatch);
        await TaskListOnce(fx, PlanResult(sid, "mcp__plugin_kcap_kcap-plans__update_plan_task",
            """{"plan_id":"p","task":{"task_id":"b2","ordinal":2,"title":"Task 2: two","status":"in_progress"}}"""));
        var mirrored = await TaskListOnce(fx, TaskListPayload(sid, "Bash", new JsonObject { ["command"] = "echo \"Task 2: dispatched\" >> progress.md" }));

        await Assert.That(JsonNode.Parse(first)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>()).Contains("`task_id` `a1`");
        await Assert.That(second).IsEqualTo("");
        await Assert.That(mirrored).IsEqualTo("");
    }

    [Test]
    public async Task task_list_stays_silent_when_kcap_plans_is_not_registered() {
        using var fx = new Fixture(Config.Root);

        await Assert.That(await TaskListOnce(fx, LedgerStart(Guid.NewGuid().ToString()))).IsEqualTo("");
    }

    [Test]
    public async Task task_list_honours_the_plans_nudge_opt_out() {
        using var fx = new Fixture(Config.Root, profile: new Profile { DisablePlansNudge = true });
        fx.RegisterClaudeMcpServer("kcap-plans");

        await Assert.That(await TaskListOnce(fx, LedgerStart(Guid.NewGuid().ToString()))).IsEqualTo("");
    }

    const string NextWorkAck =
        """{"next_work":{"rows":[{"label":"Review PR #42","because":"Priya is waiting","tier":1}],"as_of":"2026-09-25T10:00:00.0000000Z","arms_not_current":[]}}""";

    [Test, NotInParallel]
    public async Task session_start_advertises_next_work_and_renders_it_after_the_guidelines() {
        using var fx = new Fixture(Config.Root) {
            RespondJson = """{"top_clusters":[{"text":"Run the fast suite first","category":"pattern"}],"next_work":{"rows":[{"label":"Review PR #42","because":"Priya is waiting","tier":1}],"as_of":"t","arms_not_current":[]}}"""
        };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}""",
                clock: new HookClock(new FakeTimeProvider())));
        await Assert.That(exit).IsEqualTo(0);

        var posted     = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var postedBody = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!;
        await Assert.That(postedBody["next_work"]?.GetValue<string>()).IsEqualTo("v1");
        await Assert.That(postedBody["next_work_budget_ms"]!.GetValue<int>()).IsEqualTo(SessionStartWorkMs - 1000);

        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx).Contains("1. Review PR #42 — Priya is waiting");
        await Assert.That(ctx.IndexOf("<next-work-data>", StringComparison.Ordinal))
            .IsGreaterThan(ctx.IndexOf("## Known patterns", StringComparison.Ordinal));
    }

    /// <summary>The same response that renders above renders nothing under the opt-out, and the
    /// capability is never sent — so the absence is the opt-out's doing, not the fixture's.</summary>
    [Test, NotInParallel]
    public async Task disable_nextwork_nudge_suppresses_both_the_capability_and_the_render() {
        using var fx = new Fixture(Config.Root, profile: new Profile { DisableNextWorkNudge = true }) { RespondJson = NextWorkAck };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!;
        await Assert.That(body["next_work"]).IsNull();
        await Assert.That(body["coordination_notices"]?.GetValue<string>()).IsEqualTo("v1");
        await Assert.That(stdout).DoesNotContain("next-work-data");
        await Assert.That(stdout).DoesNotContain("Review PR #42");
    }

    [Test, NotInParallel]
    public async Task a_failed_session_start_posts_the_next_work_capability_but_never_spools_it() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        fx.RegisterClaudeMcpServer("kcap-workitems");

        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","transcript_path":"/none","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}""",
            clock: new HookClock(new FakeTimeProvider()));

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        await Assert.That(JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!["next_work"]?.GetValue<string>()).IsEqualTo("v1");

        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        var spooled = JsonNode.Parse(JsonNode.Parse((await File.ReadAllTextAsync(files[0])).Split('\n')[0])!["body"]!.GetValue<string>())!;
        await Assert.That(spooled["session_id"]!.GetValue<string>()).IsEqualTo(Sid);
        await Assert.That(spooled["next_work"]).IsNull();
        await Assert.That(spooled["next_work_budget_ms"]).IsNull();
    }

    /// <summary>The budget is what the hook has left at the capability, less the POST's reserve —
    /// read off a frozen clock, so the value is exact.</summary>
    [Test, NotInParallel]
    public async Task the_next_work_budget_is_the_remaining_hook_time_less_the_post_reserve() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        fx.RegisterClaudeMcpServer("kcap-workitems");

        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","transcript_path":"/none","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}""",
            elapsed: TimeSpan.FromMilliseconds(500));

        // Ceiling − 500ms elapsed − hook safety, less the POST's 1000ms reserve.
        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!;
        await Assert.That(body["next_work"]?.GetValue<string>()).IsEqualTo("v1");
        await Assert.That(body["next_work_budget_ms"]!.GetValue<int>()).IsEqualTo(SessionStartWorkMs - 500 - 1000);
    }

    /// <summary>Below reserve + the server's default feed budget neither field is sent, so a server
    /// that ignores the budget cannot spend its default past the POST's deadline; coordination
    /// notices are unaffected.</summary>
    [Test, NotInParallel]
    public async Task too_little_hook_time_withholds_the_next_work_capability_and_its_budget() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        fx.RegisterClaudeMcpServer("kcap-workitems");

        // 2499ms remaining, one short of the 1000ms reserve + 1500ms default.
        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","transcript_path":"/none","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}""",
            elapsed: TimeSpan.FromMilliseconds(SessionStartWorkMs - 2499));

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!;
        await Assert.That(body["next_work"]).IsNull();
        await Assert.That(body["next_work_budget_ms"]).IsNull();
        await Assert.That(body["coordination_notices"]?.GetValue<string>()).IsEqualTo("v1");
    }

    /// <summary>Every clock read moves time on, so a budget taken from an earlier read than the
    /// POST's own would come out larger than the POST's timeout less the reserve.</summary>
    [Test, NotInParallel]
    public async Task the_next_work_budget_is_the_post_timeout_less_the_reserve() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var time = new TickingTimeProvider(TimeSpan.FromMilliseconds(3));

        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","transcript_path":"/none","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}""",
            clock: new HookClock(time));

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!;
        var postTimeout = time.TimerAtSend!.Value;
        await Assert.That(body["next_work_budget_ms"]!.GetValue<int>())
            .IsEqualTo((int)Math.Floor((postTimeout - NextWorkEmitter.FeedRequestReserve).TotalMilliseconds));
    }

    /// <summary>A start whose feed sent no list (out of time, or nothing to list) still carries the
    /// completion guidance, which otherwise rides only on the list.</summary>
    [Test, NotInParallel]
    public async Task an_ack_without_a_next_work_list_still_carries_the_completion_guidance() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"top_clusters":[{"text":"Run the fast suite first","category":"pattern"}]}""" };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx).Contains(NextWorkEmitter.InstructionOnly);
        await Assert.That(ctx).DoesNotContain("<next-work-data>");
    }

    [Test, NotInParallel]
    public async Task without_the_workitems_mcp_server_next_work_is_neither_requested_nor_rendered() {
        using var fx = new Fixture(Config.Root) { RespondJson = NextWorkAck };
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!;
        await Assert.That(body["next_work"]).IsNull();
        await Assert.That(body["next_work_budget_ms"]).IsNull();
        await Assert.That(body["coordination_notices"]?.GetValue<string>()).IsEqualTo("v1");
        await Assert.That(stdout).DoesNotContain("next-work-data");
        await Assert.That(stdout).DoesNotContain("Review PR #42");
    }

    const string GuidelinesAndNextWorkAck =
        """{"top_clusters":[{"text":"Run the fast suite first","category":"pattern"}],"next_work":{"rows":[{"label":"Review PR #42","because":"Priya is waiting","href":"/repo/fa1efc1b2ecbbde9/evals","tier":1}],"as_of":"t","arms_not_current":[]}}""";

    async Task<(JsonNode PostedBody, string Context)> StartWithEntrypointAsync(Fixture fx, string? entrypoint) {
        fx.RegisterClaudeMcpServer("kcap-workitems");
        fx.Env = key => key == "CLAUDE_CODE_ENTRYPOINT" ? entrypoint : null;
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(Tmp)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        return (JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!,
                JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>());
    }

    /// <summary><c>claude -p</c> prints its answer as the run's output, so a next-work presentation would land
    /// in it: neither the list, its instruction-only fallback nor the capability is sent, and the guidelines are.</summary>
    [Test, NotInParallel]
    public async Task a_headless_claude_run_gets_no_next_work_and_keeps_the_guidelines() {
        using var fx = new Fixture(Config.Root) { RespondJson = GuidelinesAndNextWorkAck };

        var (body, ctx) = await StartWithEntrypointAsync(fx, "sdk-cli");

        await Assert.That(body["next_work"]).IsNull();
        await Assert.That(body["next_work_budget_ms"]).IsNull();
        await Assert.That(ctx).Contains("Run the fast suite first");
        await Assert.That(ctx).DoesNotContain("next-work-data");
        await Assert.That(ctx).DoesNotContain("Review PR #42");
        await Assert.That(ctx).DoesNotContain(NextWorkEmitter.CompletionInstruction);
    }

    /// <summary>Only <c>sdk-cli</c> is headless: an interactive session and an SDK host still get the list,
    /// its server-relative link joined to the server URL.</summary>
    [Test, NotInParallel]
    [Arguments("cli")]
    [Arguments("sdk-ts")]
    [Arguments(null)]
    public async Task a_claude_run_that_is_not_headless_still_gets_next_work(string? entrypoint) {
        using var fx = new Fixture(Config.Root) { RespondJson = GuidelinesAndNextWorkAck };

        var (body, ctx) = await StartWithEntrypointAsync(fx, entrypoint);

        await Assert.That(body["next_work"]?.GetValue<string>()).IsEqualTo("v1");
        await Assert.That(ctx).Contains($"1. Review PR #42 — Priya is waiting  {fx.MemoryServerUrl.TrimEnd('/')}/repo/fa1efc1b2ecbbde9/evals");
    }

    // ── SessionStart coordination-notices lane: capability advertise + response render ───────

    [Test, NotInParallel]
    public async Task session_start_advertises_the_coordination_notices_capability_by_default() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        var sid = Guid.NewGuid().ToString("N");

        var (exit, _) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..]);
        await Assert.That(body!["coordination_notices"]?.GetValue<string>()).IsEqualTo("v1");
    }

    [Test, NotInParallel]
    public async Task disable_coordination_notices_omits_the_capability_from_the_post() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, profile: new Profile { DisableCoordinationNotices = true });
        var sid = Guid.NewGuid().ToString("N");

        var (exit, _) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..]);
        await Assert.That(body!["coordination_notices"]).IsNull();
    }

    [Test, NotInParallel]
    public async Task session_start_renders_coordination_notices_from_the_response() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) {
            RespondJson = """{"coordination_notices":[{"text":"Sam is also on AUTH-12"},{"text":"+2 more in the notification centre"}]}"""
        };
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        var ctx = JsonNode.Parse(stdout)!["hookSpecificOutput"]!["additionalContext"]!.GetValue<string>();
        await Assert.That(ctx).Contains("## Coordination notices");
        await Assert.That(ctx).Contains("- Sam is also on AUTH-12");
        await Assert.That(ctx).Contains("- +2 more in the notification centre");
    }

    /// <summary>Non-vacuous control for the opt-out: the SAME server response that renders above
    /// produces NOTHING when disable_coordination_notices is set — proving the opt-out suppresses
    /// the block (and the capability), not that the fixture never produced one.</summary>
    [Test, NotInParallel]
    public async Task disable_coordination_notices_suppresses_both_the_capability_and_the_render() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, profile: new Profile { DisableCoordinationNotices = true }) {
            RespondJson = """{"coordination_notices":[{"text":"Sam is also on AUTH-12"}]}"""
        };
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        // Capability never sent.
        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..]);
        await Assert.That(body!["coordination_notices"]).IsNull();

        // Nothing rendered (no other fragments in this response either).
        await Assert.That(stdout).DoesNotContain("## Coordination notices");
        await Assert.That(stdout).DoesNotContain("Sam is also on AUTH-12");
    }

    [Test, NotInParallel]
    public async Task malformed_coordination_notices_field_does_not_fail_the_hook() {
        // Server echoes the capability token back as a bare string instead of the {text}[] array.
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"coordination_notices":"v1"}""" };
        var sid = Guid.NewGuid().ToString("N");

        var (exit, stdout) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).DoesNotContain("## Coordination notices");
    }

    /// <summary>The capability rides only the POST (postBody); the SPOOLED body (for replay on the
    /// next hook) must stay capability-free, so a catch-up replay never makes the server mark
    /// coordination notices delivered that the replay can't render into a live agent.</summary>
    [Test, NotInParallel]
    public async Task transient_post_failure_spools_a_body_without_the_coordination_notices_capability() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError); // 5xx → transient → spooled
        var sid = Guid.NewGuid().ToString("N");

        var (exit, _) = await RunCapturingStdoutAsync(() =>
            fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"startup"}"""));
        await Assert.That(exit).IsEqualTo(0);

        // The live POST DID advertise the capability...
        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        await Assert.That(JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!["coordination_notices"]?.GetValue<string>())
            .IsEqualTo("v1");

        // ...but the spooled body (replayed later) did NOT.
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        var content     = await File.ReadAllTextAsync(files[0]);
        var spooledBody = JsonNode.Parse(JsonNode.Parse(content.Split('\n')[0])!["body"]!.GetValue<string>());
        await Assert.That(spooledBody!["coordination_notices"]).IsNull();
    }

    // ── Prompt-time pass notices: declared at SessionStart, asked at each prompt the ack armed ───

    static string StartPayload(string sid, TempDir absent, string source = "startup") =>
        $$"""{"hook_event_name":"SessionStart","session_id":"{{sid}}","cwd":"{{AbsentCwd(absent)}}","source":"{{source}}"}""";

    static string PromptPayload(string sid) =>
        new JsonObject { ["hook_event_name"] = "UserPromptSubmit", ["session_id"] = sid, ["cwd"] = "/repo", ["prompt"] = "go on" }.ToJsonString();

    static int PassNoticePosts(Fixture fx) => fx.Sent.Count(s => s.StartsWith("/hooks/pass-notices|", StringComparison.Ordinal));

    /// <summary>The capability rides the live start exactly when the plugin that ran the hook wires the prompt hook,
    /// whatever the other opt-outs say, and never the spooled replay.</summary>
    [Test, NotInParallel]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task SessionStart_DeclaresPassNoticesCapability(bool capablePlugin, bool otherCapabilitiesOff) {
        using var absent = new TempDir();
        var profile = otherCapabilitiesOff ? new Profile { DisableCoordinationNotices = true, DisableNextWorkNudge = true } : null;
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError, profile) { PassNoticesCapable = capablePlugin };

        await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(Guid.NewGuid().ToString("N"), absent)));

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        await Assert.That(JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!["pass_notices"]?.GetValue<string>())
            .IsEqualTo(capablePlugin ? "v1" : null);

        var spooled = JsonNode.Parse(JsonNode.Parse((await File.ReadAllTextAsync(fx.SpoolFiles.Single())).Split('\n')[0])!["body"]!.GetValue<string>())!;
        await Assert.That(spooled["pass_notices"]).IsNull();
    }

    /// <summary>A start whose ack never carried the field, or a later start of the same session whose ack dropped
    /// it, leaves the prompt asking nothing. The armed row is the control: the same prompt does ask.</summary>
    [Test, NotInParallel]
    [Arguments(new[] { "{}" }, 0)]
    [Arguments(new[] { """{"pass_notices":"v1"}""", "{}" }, 0)]
    [Arguments(new[] { """{"pass_notices":"v2"}""" }, 0)]
    [Arguments(new[] { """{"pass_notices":"v1"}""" }, 1)]
    public async Task AckWithoutPassNotices_NoServerCall(string[] acks, int expectedPosts) {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { PassNoticesCapable = true };
        var sid = Guid.NewGuid().ToString();

        foreach (var ack in acks) {
            fx.RespondJson = ack;
            await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(sid.Replace("-", ""), absent, source: "resume")));
        }

        fx.RespondJson = """{"notices":[]}""";
        await fx.PassNoticesAsync(PromptPayload(sid), new StringWriter());

        await Assert.That(PassNoticePosts(fx)).IsEqualTo(expectedPosts);
    }

    /// <summary>A later start of an armed session that fails to reach an accepting server leaves the prompt asking
    /// nothing: the marker is cleared before each start and set again only by an accepting ack.</summary>
    [Test, NotInParallel]
    [Arguments(HttpStatusCode.InternalServerError)]
    [Arguments(HttpStatusCode.Unauthorized)]
    public async Task ArmedSession_FailedRestart_StopsAsking(HttpStatusCode restart) {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"pass_notices":"v1"}""", PassNoticesCapable = true };
        var sid = Guid.NewGuid().ToString();
        await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(sid.Replace("-", ""), absent)));

        fx.PostStatus = restart;
        await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(sid.Replace("-", ""), absent, source: "resume")));

        fx.PostStatus  = HttpStatusCode.OK;
        fx.RespondJson = """{"notices":[]}""";
        await fx.PassNoticesAsync(PromptPayload(sid), new StringWriter());

        await Assert.That(PassNoticePosts(fx)).IsEqualTo(0);
    }

    [Test, NotInParallel]
    public async Task ServerTimeout_PromptNotBlocked() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"pass_notices":"v1"}""", PassNoticesCapable = true };
        var sid = Guid.NewGuid().ToString();
        await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(sid.Replace("-", ""), absent)));

        fx.RespondJson = """{"notices":["A colleague passed you a Page. Tell your user to open their kcap inbox."]}""";
        fx.HoldOnPost  = TimeSpan.FromSeconds(30);
        var stdout = new StringWriter();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        var exit = await fx.PassNoticesAsync(PromptPayload(sid), stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(System.Diagnostics.Stopwatch.GetElapsedTime(started)).IsLessThan(TimeSpan.FromSeconds(10));
        await Assert.That(stdout.ToString()).IsEqualTo("");
        await Assert.That(PassNoticePosts(fx)).IsEqualTo(1);
    }

    /// <summary>The prompt's own wait, not whatever is left of the hook budget.</summary>
    [Test, NotInParallel]
    public async Task PromptRequest_TimesOutAfterOneSecond() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"pass_notices":"v1"}""", PassNoticesCapable = true };
        var sid = Guid.NewGuid().ToString();
        await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(sid.Replace("-", ""), absent)));

        var time = new TickingTimeProvider(TimeSpan.FromMilliseconds(3));
        await fx.PassNoticesAsync(PromptPayload(sid), new StringWriter(), new HookClock(time));

        await Assert.That(time.TimerAtSend).IsEqualTo(TimeSpan.FromSeconds(1));
    }

    /// <summary>Client creation spends the hook budget first, so the POST gets what is left of it, never a fresh second
    /// that would outlive the manifest timeout; with nothing left it is not sent.</summary>
    [Test, NotInParallel]
    [Arguments(1200, true)]
    [Arguments(1600, false)]
    public async Task SlowClientCreation_ClampsThePromptRequest(int clientCreationMs, bool posts) {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"pass_notices":"v1"}""", PassNoticesCapable = true };
        var sid = Guid.NewGuid().ToString();
        await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(sid.Replace("-", ""), absent)));

        var time = new TickingTimeProvider(TimeSpan.FromMilliseconds(3));
        await fx.PassNoticesAsync(PromptPayload(sid), new StringWriter(), new HookClock(time), TimeSpan.FromMilliseconds(clientCreationMs));

        await Assert.That(PassNoticePosts(fx)).IsEqualTo(posts ? 1 : 0);
        if (posts) await Assert.That(time.TimerAtSend!.Value).IsLessThanOrEqualTo(TimeSpan.FromMilliseconds(300));
    }

    /// <summary>A session-end or a new start the hook never forwards still clears the marker locally, so no later
    /// prompt asks without an accepting ack.</summary>
    [Test, NotInParallel]
    [Arguments("SessionEnd", true, false)]
    [Arguments("SessionEnd", false, true)]
    [Arguments("SessionStart", true, false)]
    [Arguments("SessionStart", false, true)]
    public async Task Hook_DisarmsPassNotices_BeforeItsEarlyExits(string hookEvent, bool disabledSession, bool clientUnavailable) {
        using var fx = new Fixture(Config.Root);
        var sid = Guid.NewGuid().ToString("N");
        var sessions = new PassNoticeSessions(Config.Root);
        sessions.Arm(sid, fx.MemoryServerUrl);
        if (disabledSession) DisabledSessions.Mark(sid, Config.Root);

        await fx.EnterAsync($$"""{"hook_event_name":"{{hookEvent}}","session_id":"{{sid}}","cwd":"/repo","reason":"exit","source":"resume"}""", clientUnavailable);

        await Assert.That(sessions.IsArmed(sid)).IsFalse();
    }

    [Test, NotInParallel]
    public async Task Emits_OnlyServerTexts() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root) { RespondJson = """{"pass_notices":"v1"}""", PassNoticesCapable = true };
        var sid = Guid.NewGuid().ToString();
        await RunCapturingStdoutAsync(() => fx.HandleAsync(StartPayload(sid.Replace("-", ""), absent)));

        string[] texts = [
            "A colleague passed you a Page. Tell your user to open their kcap inbox.",
            "A colleague sent you a message. Tell your user to open their kcap inbox.",
        ];
        fx.RespondJson = new JsonObject { ["notices"] = new JsonArray(texts.Select(t => (JsonNode) t).ToArray()) }.ToJsonString();
        var stdout = new StringWriter();

        await fx.PassNoticesAsync(PromptPayload(sid), stdout);

        var output = JsonNode.Parse(stdout.ToString())!["hookSpecificOutput"]!;
        await Assert.That(output["hookEventName"]!.GetValue<string>()).IsEqualTo("UserPromptSubmit");
        await Assert.That(output["additionalContext"]!.GetValue<string>()).IsEqualTo(string.Join("\n", texts));

        var posted = JsonNode.Parse(fx.Sent.Single(s => s.StartsWith("/hooks/pass-notices|", StringComparison.Ordinal)).Split('|', 2)[1])!;
        await Assert.That(posted["session_id"]!.GetValue<string>()).IsEqualTo(sid.Replace("-", ""));
        await Assert.That(posted["capability"]!.GetValue<string>()).IsEqualTo("v1");
    }

    /// <summary>Redirects <see cref="Console.Out"/> to a buffer for the duration of
    /// <paramref name="action"/> (a fresh <see cref="StringWriter"/> with <c>NewLine = "\n"</c> so
    /// the captured bytes are platform-independent), restoring the original writer even if
    /// <paramref name="action"/> throws.</summary>
    static async Task<(int Exit, string Stdout)> RunCapturingStdoutAsync(Func<Task<int>> action) {
        using var capture = ConsoleOutput.StartCapture("\n");
        var exit = await action();
        return (exit, capture.GetCapturedOutput());
    }

    // the session-start payload gains a best-effort workspace_root (the git repo root
    // for cwd), used server-side by plan-artifact discovery. Fail-open: a cwd with no
    // discoverable .git entry (e.g. "/tmp") must omit the field entirely rather than send null.
    [Test]
    public async Task session_start_includes_workspace_root_when_cwd_is_inside_a_git_repo() {
        using var tmp = new TempDir();
        tmp.CreateDir(".git");
        var nested = tmp.CreateDir("nested", "dir");

        using var fx = new Fixture(Config.Root);
        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{nested.Path.Replace("\\", @"\\")}}"}""");

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..]);
        await Assert.That(body!["workspace_root"]?.GetValue<string>()).IsEqualTo(tmp.Path);
    }

    [Test]
    public async Task session_start_omits_workspace_root_when_cwd_has_no_git_repo() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root);
        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}""");

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        var body   = JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..]);
        await Assert.That(body!["workspace_root"]).IsNull();
    }

    string SessionStartHook(string source) =>
        $$"""{"hook_event_name":"SessionStart","source":"{{source}}","session_id":"{{Sid}}","transcript_path":"/none","cwd":"{{AbsentCwd(Tmp)}}"}""";

    static async Task<JsonNode> SpooledBody(Fixture fx) {
        var content = await File.ReadAllTextAsync(fx.SpoolFiles.Single());
        return JsonNode.Parse(JsonNode.Parse(content.Split('\n')[0])!["body"]!.GetValue<string>())!;
    }

    /// <summary>The start's body as it reached the server's side: posted, or spooled when the hook's
    /// real-clock budget ran out before the POST.</summary>
    static async Task<JsonNode> DeliveredStartBody(Fixture fx) =>
        fx.Sent.FirstOrDefault(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal)) is { } posted
            ? JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!
            : await SpooledBody(fx);

    static async Task AssertFiredBetween(JsonNode body, DateTimeOffset before) {
        var firedAt = body["started_at"]!.GetValue<DateTimeOffset>();
        await Assert.That(firedAt).IsGreaterThanOrEqualTo(before);
        await Assert.That(firedAt).IsLessThanOrEqualTo(DateTimeOffset.UtcNow);
    }

    /// <summary>The server dates a start it is given no time for when it writes it, so a replayed
    /// resume would claim to be later than the runs its own process started, and end them.</summary>
    [Test]
    public async Task a_resume_is_posted_with_the_time_it_fired() {
        using var fx = new Fixture(Config.Root);
        var before = DateTimeOffset.UtcNow;

        await fx.EnterAsync(SessionStartHook("resume"));

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/session-start|", StringComparison.Ordinal));
        await AssertFiredBetween(JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!, before);
    }

    [Test]
    public async Task a_resume_spooled_on_a_failed_post_keeps_the_time_it_fired() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        var before = DateTimeOffset.UtcNow;

        await fx.EnterAsync(SessionStartHook("resume"));

        await AssertFiredBetween(await SpooledBody(fx), before);
    }

    [Test]
    public async Task a_resume_spooled_on_the_degraded_arm_keeps_the_time_it_fired() {
        using var fx = new Fixture(Config.Root);
        var before = DateTimeOffset.UtcNow;

        await new ClaudeHookCommand(Config.Root, Resolutions.At("not-a-url", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, fx.Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
            .HandleWithDeps(fx.Spool, new StringReader(SessionStartHook("resume")),
                () => throw new InvalidOperationException("no client is buildable for an unusable URL"));

        await AssertFiredBetween(await SpooledBody(fx), before);
    }

    /// <summary>The field is the session's original start to the server, which only a resume's
    /// boundary needs to be told again.</summary>
    [Test]
    [Arguments("startup")]
    [Arguments("compact")]
    [Arguments("clear")]
    public async Task another_session_start_leaves_its_time_to_the_server(string source) {
        using var fx = new Fixture(Config.Root);

        await fx.EnterAsync(SessionStartHook(source));

        await Assert.That((await DeliveredStartBody(fx))["started_at"]).IsNull();
    }

    [Test]
    public async Task session_end_on_5xx_is_spooled_and_returns_zero() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp","reason":"other"}""");
        await Assert.That(exit).IsEqualTo(0);
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        var content = await File.ReadAllTextAsync(files[0]);
        await Assert.That(content).Contains("\"route\":\"session-end\"");
        await Assert.That(content).Contains("ended_at");
    }

    [Test]
    public async Task session_end_against_hung_server_is_spooled_within_budget() {
        using var fx = new Fixture(Config.Root);
        fx.HoldOnPost = TimeSpan.FromSeconds(30); // server hangs past the bounded attempt
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var exit = await fx.HandleAsync(
            $$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""",
            clock: Late(TimeSpan.FromSeconds(15) - HookBudget.Safety - TimeSpan.FromMilliseconds(400)));
        sw.Stop();
        await Assert.That(exit).IsEqualTo(0);
        // 400ms of budget is left. The bound is short of the full 13.5s a fresh budget allows, so an
        // attempt timed from the hook rather than from process entry fails too, and far short of the
        // server's 30s hold.
        await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(8));
        await Assert.That(fx.SpoolFiles.Any()).IsTrue();
    }

    [Test]
    public async Task session_end_on_4xx_is_not_spooled() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.BadRequest);
        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");
        await Assert.That(fx.SpoolFiles.Any()).IsFalse();
    }

    [Test]
    public async Task session_start_on_failure_is_spooled_with_minimal_body() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        await fx.HandleAsync($$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","transcript_path":"/none","cwd":"{{AbsentCwd(absent)}}","source":"startup"}""");
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        var content = await File.ReadAllTextAsync(files[0]);
        await Assert.That(content).Contains("\"route\":\"session-start\"");
        await Assert.That(JsonNode.Parse(JsonNode.Parse(content.Split('\n')[0])!["body"]!.GetValue<string>())!["session_id"]!.GetValue<string>())
            .IsEqualTo(Sid);
    }

    [Test, NotInParallel]
    public async Task session_start_on_401_exits_zero_and_nudges_the_user_to_log_in() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}"""),

            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);

        var notice = JsonNode.Parse(stdout.ToString().Trim());
        await Assert.That(notice!["systemMessage"]!.GetValue<string>()).IsEqualTo(AuthRejectionNotice.RecordingNotice(StoredCredentialState.LooksValid));
    }

    // ── A 401 spools ────────────────────────────────────────────────────────────────────────
    // A rejected credential is repaired by `kcap login`, so the lifecycle event that hit it is kept
    // for the drain that follows the login rather than lost with the turn. A dropped session-start
    // leaves the session with no server-side record; a dropped session-end leaves it stuck "Active".

    [Test]
    public async Task session_start_on_401_is_spooled_for_replay_after_login() {
        using var absent = new TempDir();
        using var fx = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        var stdout = new StringWriter { NewLine = "\n" };

        await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"{{AbsentCwd(absent)}}"}"""),
            stdout: stdout);

        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        await Assert.That(await File.ReadAllTextAsync(files[0])).Contains("\"route\":\"session-start\"");
    }

    [Test]
    public async Task session_end_on_401_is_spooled_for_replay_after_login() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        await Assert.That(await File.ReadAllTextAsync(files[0])).Contains("\"route\":\"session-end\"");
    }

    [Test]
    public async Task subagent_stop_on_401_is_spooled_for_replay_after_login() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""");
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        await Assert.That(await File.ReadAllTextAsync(files[0])).Contains("\"route\":\"subagent-stop\"");
    }

    /// <summary>"Spooled" promises a replay, so the line may only say so when the append persisted
    /// something; a spool whose directory cannot be created must be reported as a drop. Redirects the
    /// process-global Console.Error, so it runs alone.</summary>
    [Test, NotInParallel]
    public async Task session_end_whose_spool_write_fails_reports_the_drop_not_a_spool() {
        using var fx  = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        using var tmp = new TempDir();
        tmp.CreateFile("blocker");
        var unwritable = new HookSpool(tmp.PathTo("blocker", "spool"), time: TimeProvider.System); // a directory under a file
        using var capture = ConsoleOutput.StartErrorCapture("\n");

        await new ClaudeHookCommand(Config.Root, fx.Profiles, new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, fx.Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, unwritable, new StringReader(
                $$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}"""));

        await Assert.That(capture.GetCapturedError()).Contains("session-end dropped");
        await Assert.That(capture.GetCapturedError()).DoesNotContain("session-end spooled");
    }

    /// <summary>The drain must classify a 401 as the live post does: an entry that hits one on replay
    /// stays spooled and lands once the server accepts the credential again. Otherwise spooling at
    /// the live post only turns a visible loss into a delayed silent one. On frozen budgets, the hook's and the
    /// spool's, so a loaded host cannot spend them before the replay starts.</summary>
    [Test]
    public async Task spooled_entry_that_hits_a_401_on_drain_is_replayed_once_the_server_accepts() {
        using var rejecting = new Fixture(Config.Root, HttpStatusCode.Unauthorized, spoolTime: new FakeTimeProvider());
        using var accepting = new Fixture(Config.Root);
        rejecting.Spool.Append(Sid, "session-end", $$"""{"session_id":"{{Sid}}"}""");
        var stdout = new StringWriter { NewLine = "\n" };

        await new ClaudeHookCommand(Config.Root, rejecting.Profiles, Aged(TimeSpan.Zero), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, rejecting.Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            rejecting.Client, AuthStatus.Ok, rejecting.Spool, new StringReader(
                $$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}"""),
            stdout: stdout);
        await Assert.That(rejecting.Spool.HasBacklog(Sid)).IsTrue();

        await new ClaudeHookCommand(Config.Root, accepting.Profiles, Aged(TimeSpan.Zero), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, accepting.Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            accepting.Client, AuthStatus.Ok, rejecting.Spool, new StringReader(
                $$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}"""),
            stdout: stdout);

        await Assert.That(accepting.RouteOrder).Contains("session-end");
        await Assert.That(string.Concat(rejecting.SpoolFiles.Select(File.ReadAllText))).DoesNotContain("\"route\":\"session-end\"");
    }

    /// <summary>The host kills a Stop hook at its manifest timeout, so a post that outlives the hook's own
    /// ceiling loses the turn's end and holds the agent for nothing; one bounded attempt spools it instead.
    /// Timed on a clock only the test moves, so a loaded runner's stalls cannot spend the budget.</summary>
    [Test]
    public async Task stop_against_a_server_that_never_answers_returns_inside_its_ceiling_and_spools() {
        using var fx = new Fixture(Config.Root) { HoldOnPost = TimeSpan.FromSeconds(60) };
        var time = new TickingTimeProvider(TimeSpan.Zero);

        var hook = fx.HandleAsync($$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""",
            clock: new HookClock(time));
        var posted = Task.Run(async () => { while (time.TimerAtSend is null) await Task.Delay(10); });
        await Task.WhenAny(posted, hook).WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(time.TimerAtSend).IsNotNull();

        // The attempt gives up with the hook's reserve still left to spool and exit before the host's kill.
        var attempt = time.TimerAtSend!.Value;
        await Assert.That(attempt).IsLessThanOrEqualTo(TimeSpan.FromSeconds(5) - HookBudget.Safety);

        time.Advance(attempt);
        var exit = await hook.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(string.Concat(fx.SpoolFiles.Select(File.ReadAllText))).Contains("\"route\":\"stop\"");
    }

    [Test]
    [Arguments(HttpStatusCode.ServiceUnavailable)]
    [Arguments(HttpStatusCode.Unauthorized)]
    public async Task stop_refused_with_a_retryable_status_is_spooled(HttpStatusCode status) {
        using var fx = new Fixture(Config.Root, status);

        var exit = await fx.HandleAsync($$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.Spool.HasBacklog(Sid)).IsTrue();
    }

    /// <summary>A notification fires per permission prompt and means nothing once its moment has passed, so
    /// a failed one is dropped rather than replayed into a later turn.</summary>
    [Test, NotInParallel]
    public async Task notification_refused_with_a_retryable_status_is_dropped_with_one_line() {
        using var fx      = new Fixture(Config.Root, HttpStatusCode.ServiceUnavailable);
        using var capture = ConsoleOutput.StartErrorCapture("\n");

        var exit = await fx.HandleAsync($$"""{"hook_event_name":"Notification","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.Spool.HasBacklog(Sid)).IsFalse();
        await Assert.That(capture.GetCapturedError()).Contains("notification dropped (HTTP 503)");
    }

    /// <summary>A stop posted live while the session still has an undelivered start would reach the server
    /// first, for a session it does not know yet.</summary>
    [Test]
    public async Task stop_behind_an_undrained_backlog_is_spooled_after_it() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.ServiceUnavailable);
        fx.Spool.Append(Sid, "session-start", $$"""{"session_id":"{{Sid}}"}""");

        await fx.HandleAsync($$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");

        await Assert.That(fx.RouteOrder).DoesNotContain("stop");

        List<string> drained = [];
        await fx.Spool.DrainAllAsync(null, (route, _) => {
            drained.Add(route);
            return Task.FromResult(DrainOutcome.Delivered);
        }, TimeSpan.FromSeconds(10), CancellationToken.None);

        await Assert.That(drained).IsEquivalentTo(["session-start", "stop"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>A restarting server can stall the hook before it has a client at all; the turn's end is spooled on that
    /// arm too, so it reaches the server once it is back.</summary>
    [Test]
    public async Task stop_whose_client_cannot_be_built_is_spooled() {
        using var fx = new Fixture(Config.Root);

        var exit = await fx.EnterAsync($$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""", clientUnavailable: true);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(string.Concat(fx.SpoolFiles.Select(File.ReadAllText))).Contains("\"route\":\"stop\"");
    }

    /// <summary>A replay posts the event and nothing else, so a stop spooled for want of a client still ends the turn's
    /// pending asks here.</summary>
    [Test]
    public async Task stop_whose_client_cannot_be_built_still_clears_the_turns_asks() {
        using var fx = new Fixture(Config.Root);
        var dashless = Guid.NewGuid().ToString("N");
        new PolicyDecisionJournal(Config.Root).RecordAsk(dashless, "toolu_1", "hash");

        // Claude sends the id dashed; the journal is keyed by the dashless form.
        await fx.EnterAsync($$"""{"hook_event_name":"Stop","session_id":"{{Guid.ParseExact(dashless, "N")}}","transcript_path":"/none","cwd":"/tmp"}""", clientUnavailable: true);

        await Assert.That(new PolicyDecisionJournal(Config.Root).Consume(dashless, "toolu_1", "hash").PendingAsk).IsFalse();
    }

    /// <summary>A replay posts the event and nothing else, so a subagent start spooled behind a backlog still starts the
    /// child's recorder here, or the child would have no live transcript.</summary>
    [Test]
    public async Task subagent_start_spooled_behind_a_backlog_still_starts_its_recorder() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.ServiceUnavailable) { Spawner = new FakeWatcherSpawner() };
        fx.Spool.Append(Sid, "session-start", $$"""{"session_id":"{{Sid}}"}""");

        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStart","session_id":"{{Sid}}","agent_id":"a1","transcript_path":"/tmp/t.jsonl","cwd":"/tmp"}""");

        await Assert.That(fx.RouteOrder).DoesNotContain("subagent-start");
        await Assert.That(fx.Spawner!.Keys).Contains($"{Sid}-a1");
    }

    /// <summary>Both budgets the drain runs under, the hook's and the spool's own, are on clocks nothing advances: on the
    /// real one a loaded host spends them before the replay starts, and the test reads a backlog left behind.</summary>
    [Test]
    public async Task pending_backlog_is_drained_on_next_hook_when_server_up() {
        using var fx = new Fixture(Config.Root, spoolTime: new FakeTimeProvider()); // 200 OK
        fx.Spool.Append(Sid, "session-end", $$"""{"session_id":"{{Sid}}"}""");
        // A fresh, unrelated stop hook with the server up flushes the backlog.
        await fx.HandleAsync($$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""", clock: Aged(TimeSpan.Zero));
        await Assert.That(fx.RouteOrder).Contains("session-end"); // replayed
        await Assert.That(fx.SpoolFiles.Any()).IsFalse();          // delivered + cleaned
    }

    /// <summary>On frozen budgets, as the backlog test above, so the replay is not cut short before the session end posts.</summary>
    [Test]
    public async Task current_session_start_replays_before_its_session_end() {
        using var fx = new Fixture(Config.Root, spoolTime: new FakeTimeProvider());
        fx.Spool.Append(Sid, "session-start", $$"""{"session_id":"{{Sid}}"}""");
        await fx.HandleAsync($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""", clock: Aged(TimeSpan.Zero));
        var startIdx = fx.RouteOrder.IndexOf("session-start");
        var endIdx   = fx.RouteOrder.IndexOf("session-end");
        await Assert.That(startIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(endIdx).IsGreaterThan(startIdx);
    }

    // CRITICAL 1: bound client creation. If the hook's client factory hangs (untimed
    // /auth/config GET or token refresh during an outage) past the hook budget, the lifecycle
    // event must still be spooled — spooling is a local disk write that needs no client.
    [Test]
    public async Task session_end_spooled_when_client_creation_exceeds_budget() {
        using var fx = new Fixture(Config.Root);
        // Never invoked if the budget gate holds — a hook that reaches for a client anyway waits
        // it out, and the elapsed assertion below catches that.
        Func<Task<AuthAttempt>> slowFactory = () =>
            Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => new AuthAttempt(new HttpClient(), AuthStatus.Ok), TaskScheduler.Default);

        // Past the 15s ceiling: no budget remains to reach for a client with, and the event must
        // still land in the spool — spooling is a local disk write that needs no client.
        var sw   = System.Diagnostics.Stopwatch.StartNew();
        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), Aged(TimeSpan.FromSeconds(20)), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleWithDeps(
            fx.Spool,
            new StringReader($$"""{"hook_event_name":"SessionEnd","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}"""),
            slowFactory);
        sw.Stop();

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(10)); // the factory was never awaited
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        var content = await File.ReadAllTextAsync(files[0]);
        await Assert.That(content).Contains("\"route\":\"session-end\"");
    }

    [Test]
    public async Task create_client_within_budget_returns_null_when_factory_slower_than_cap() {
        var time = new FakeTimeProvider();
        Func<Task<AuthAttempt>> slow = () =>
            Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => new AuthAttempt(new HttpClient(), AuthStatus.Ok), TaskScheduler.Default);
        var pending = BoundedAuth.CreateClientWithinAsync(slow, TimeSpan.FromMilliseconds(50), time);
        // The cap is this clock's. Advancing it is what makes the factory lose; a wall-clock
        // bound is a race a loaded runner loses even when the cap already won.
        time.Advance(TimeSpan.FromMilliseconds(50));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task create_client_within_budget_returns_client_when_factory_fast() {
        var made   = new HttpClient();
        var result = await BoundedAuth.CreateClientWithinAsync(() => Task.FromResult(new AuthAttempt(made, AuthStatus.Ok)), TimeSpan.FromSeconds(2), TimeProvider.System);
        await Assert.That(result).IsNotNull();
        await Assert.That(ReferenceEquals(result!.Value.Client, made)).IsTrue();
        result.Value.Client.Dispose();
    }

    /// <summary>The hand-off fires only when creation is abandoned: an in-flight rotation then needs
    /// a longer-lived owner, whereas a creation that completed in time already owns its result.</summary>
    [Test]
    public async Task create_client_within_budget_hands_off_only_when_abandoned() {
        var abandoned = 0;
        var never     = new TaskCompletionSource<AuthAttempt>();

        var slow = await BoundedAuth.CreateClientWithinAsync(() => never.Task, TimeSpan.FromMilliseconds(50), TimeProvider.System, () => abandoned++);
        await Assert.That(slow).IsNull();
        await Assert.That(abandoned).IsEqualTo(1);

        var made = new HttpClient();
        var fast = await BoundedAuth.CreateClientWithinAsync(
            () => Task.FromResult(new AuthAttempt(made, AuthStatus.Ok)), TimeSpan.FromSeconds(2), TimeProvider.System, () => abandoned++);
        await Assert.That(fast).IsNotNull();
        await Assert.That(abandoned).IsEqualTo(1);
        made.Dispose();
    }

    const string AgentId = "a1b2c3d4";

    [Test]
    public async Task subagent_stop_on_5xx_is_spooled_and_returns_zero() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""");
        await Assert.That(exit).IsEqualTo(0);
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        var content = await File.ReadAllTextAsync(files[0]);
        await Assert.That(content).Contains("\"route\":\"subagent-stop\"");
    }

    [Test]
    public async Task subagent_stop_against_hung_server_is_spooled_within_budget() {
        using var fx = new Fixture(Config.Root);
        fx.HoldOnPost = TimeSpan.FromSeconds(30); // server hangs past the bounded attempt
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var exit = await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""",
            clock: new HookClock(TimeProvider.System));
        sw.Stop();
        await Assert.That(exit).IsEqualTo(0);
        // Bounded well clear of the hook's own 5s budget rather than at it: the claim is that the
        // attempt gave up instead of waiting the server's 30s hold, and a bound equal to the budget
        // it is measuring has no headroom for a loaded runner (observed 5.24s on a Windows leg).
        await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(10));
        await Assert.That(fx.SpoolFiles.Any()).IsTrue();
    }

    [Test]
    public async Task subagent_stop_on_4xx_is_not_spooled() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.BadRequest);
        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""");
        await Assert.That(fx.SpoolFiles.Any()).IsFalse();
    }

    /// <summary>A subagent that ends on a tool call (SubagentHandback) has no final text, so Claude
    /// omits the key; the server requires it and would reject the stop.</summary>
    [Test]
    public async Task subagent_stop_without_last_assistant_message_posts_an_empty_one() {
        using var fx = new Fixture(Config.Root);
        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""");

        var posted = JsonNode.Parse(PostedBody(fx, "/hooks/subagent-stop"))!;
        await Assert.That(posted["last_assistant_message"]?.GetValue<string>()).IsEqualTo("");
    }

    [Test]
    public async Task subagent_stop_keeps_the_last_assistant_message_it_was_given() {
        using var fx = new Fixture(Config.Root);
        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp","last_assistant_message":"done"}""");

        var posted = JsonNode.Parse(PostedBody(fx, "/hooks/subagent-stop"))!;
        await Assert.That(posted["last_assistant_message"]?.GetValue<string>()).IsEqualTo("done");
    }

    static string PostedBody(Fixture fx, string path) =>
        fx.Sent.Single(s => s.StartsWith(path + "|", StringComparison.Ordinal))[(path.Length + 1)..];

    [Test]
    public async Task subagent_stop_without_agent_id_is_not_spooled() {
        // No agent_id → no SubagentCompleted to deliver → unchanged shared-path behavior (no spool).
        using var fx = new Fixture(Config.Root); // OK
        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");
        await Assert.That(fx.SpoolFiles.Any()).IsFalse();
    }

    [Test]
    public async Task spooled_subagent_stop_is_replayed_on_next_hook() {
        using var fx = new Fixture(Config.Root); // server up
        fx.Spool.Append(Sid, "subagent-stop", $$"""{"session_id":"{{Sid}}","agent_id":"{{AgentId}}"}""");
        await fx.HandleAsync($$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");
        await Assert.That(fx.RouteOrder).Contains("subagent-stop"); // drained + replayed
        await Assert.That(fx.SpoolFiles.Any()).IsFalse();           // delivered + cleaned
    }

    [Test]
    public async Task replayed_session_end_with_generate_whats_done_is_handled() {
        // Server returns generate_whats_done:false for the replayed session-end (set false to avoid process spawn).
        using var fx = new Fixture(Config.Root);
        fx.RespondJson = """{"generate_whats_done":false}""";
        fx.Spool.Append(Sid, "session-end", $$"""{"session_id":"{{Sid}}"}""");
        await fx.HandleAsync($$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","transcript_path":"/none","cwd":"/tmp"}""");
        await Assert.That(fx.SpoolFiles.Any()).IsFalse();
    }

    [Test]
    public async Task subagent_stop_spooled_when_client_creation_exceeds_budget() {
        using var fx = new Fixture(Config.Root);
        Func<Task<AuthAttempt>> slowFactory = () =>
            Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => new AuthAttempt(new HttpClient(), AuthStatus.Ok), TaskScheduler.Default);
        // Past the 5s ceiling: no budget remains to reach for a client with, and the event must
        // still land in the spool.
        var sw   = System.Diagnostics.Stopwatch.StartNew();
        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), Aged(TimeSpan.FromSeconds(8)), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleWithDeps(
            fx.Spool,
            new StringReader($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}"""),
            slowFactory);
        sw.Stop();
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
        var files = fx.SpoolFiles.ToList();
        await Assert.That(files.Count).IsEqualTo(1);
        var content = await File.ReadAllTextAsync(files[0]);
        await Assert.That(content).Contains("\"route\":\"subagent-stop\"");
        await Assert.That(content).Contains("last_assistant_message");
    }

    [Test]
    public async Task current_session_start_replays_before_subagent_stop() {
        using var fx = new Fixture(Config.Root); // server up
        fx.Spool.Append(Sid, "session-start", $$"""{"session_id":"{{Sid}}"}""");
        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""");
        var startIdx = fx.RouteOrder.IndexOf("session-start");
        var stopIdx  = fx.RouteOrder.IndexOf("subagent-stop");
        await Assert.That(startIdx).IsGreaterThanOrEqualTo(0);
        await Assert.That(stopIdx).IsGreaterThan(startIdx);
    }

    [Test]
    public async Task subagent_stop_spooled_not_posted_when_current_session_backlog_remains() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError); // drain fails transiently → backlog remains
        fx.Spool.Append(Sid, "session-start", $$"""{"session_id":"{{Sid}}"}""");

        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""");

        // The drain attempted the stranded session-start (and failed transiently, leaving backlog).
        await Assert.That(fx.RouteOrder).Contains("session-start");
        // Ordering guard fired: the fresh subagent-stop was spooled, NOT posted — so it never
        // appears in RouteOrder. (Without the guard it would be POSTed before this session's
        // stranded session-start is delivered.)
        await Assert.That(fx.RouteOrder).DoesNotContain("subagent-stop");
        // ...and it is durably spooled.
        var all = string.Concat(fx.SpoolFiles.Select(File.ReadAllText));
        await Assert.That(all).Contains("\"route\":\"subagent-stop\"");
    }

    // The centralized ordered drain (running on every non-Codex hook, incl. --claude) can WITHHOLD a
    // spooled session-end in the ".ordered-*" temp namespace pending the transcript tail.
    // ClaudeHookCommand.CurrentSessionHasBacklog must see that withheld terminal (it delegates to
    // HookSpool.HasBacklog, which covers ".ordered-*") so a later Claude subagent-stop for the SAME
    // session spools BEHIND it rather than POSTing ahead of the still-withheld session-end.
    [Test]
    public async Task subagent_stop_spools_behind_a_session_end_withheld_in_the_ordered_namespace() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.OK); // server up — only the ordering guard can hold the post back
        // A withheld ordered-drain remainder, exactly as LifecycleSpoolDrain/DrainRoutesAsync leaves it.
        fx.WriteOrderedTemp(Sid, """{"route":"session-end","body":"{\"session_id\":\"withheld\"}"}""");

        await fx.HandleAsync($$"""{"hook_event_name":"SubagentStop","session_id":"{{Sid}}","agent_id":"{{AgentId}}","transcript_path":"/none","cwd":"/tmp"}""");

        // The guard saw the .ordered-* backlog: the fresh subagent-stop was spooled, NOT posted.
        await Assert.That(fx.RouteOrder).DoesNotContain("subagent-stop");
        var all = string.Concat(fx.SpoolFiles.Select(File.ReadAllText));
        await Assert.That(all).Contains("\"route\":\"subagent-stop\"");
    }

    // ── Pre-flight auth lapse (token store already knows the credential is dead) ───────────
    // Distinct from the server-rejected (HTTP 401) arm below: HandleCore short-circuits at
    // AuthStatus.Expired/NotAuthenticated/WrongServer BEFORE any POST, so no HTTP status is
    // involved. Only session-start nudges (once per session), and WrongServer maps to the
    // NotAuthenticated wording, same as any other non-Expired lapse status.

    [Test]
    public async Task session_start_with_expired_auth_exits_zero_and_emits_the_expired_notice() {
        using var fx = new Fixture(Config.Root);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Expired, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"/tmp"}"""),

            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        var notice = JsonNode.Parse(stdout.ToString().Trim());
        await Assert.That(notice!["systemMessage"]!.GetValue<string>()).IsEqualTo(AuthRejectionNotice.RecordingNotice(StoredCredentialState.Expired));
    }

    [Test]
    public async Task session_start_with_wrong_server_auth_exits_zero_and_emits_the_not_authenticated_notice() {
        using var fx = new Fixture(Config.Root);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.WrongServer, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"SessionStart","session_id":"{{Sid}}","cwd":"/tmp"}"""),

            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        var notice = JsonNode.Parse(stdout.ToString().Trim());
        await Assert.That(notice!["systemMessage"]!.GetValue<string>()).IsEqualTo(AuthRejectionNotice.RecordingNotice(StoredCredentialState.Missing));
    }

    [Test]
    public async Task stop_with_expired_auth_exits_zero_without_a_notice() {
        using var fx = new Fixture(Config.Root);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Expired, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","cwd":"/tmp"}"""),
            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout.ToString()).IsEmpty();
    }

    static string StopWith(string lastMessage, bool stopHookActive = false) =>
        new JsonObject {
            ["hook_event_name"] = "Stop", ["session_id"] = Sid, ["cwd"] = "/tmp",
            ["stop_hook_active"] = stopHookActive, ["last_assistant_message"] = lastMessage
        }.ToJsonString();

    const string WrapUpMessage = "## Summary\nFixed the parser and opened PR #12.";

    [Test]
    public async Task stop_writes_the_block_decision_when_the_ack_the_profile_and_the_message_agree() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"completion_nudge":true}""" };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await fx.HandleAsync(StopWith(WrapUpMessage), stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout.ToString()).IsEqualTo(ClaudeCompletionNudge.BlockDecision + "\n");
    }

    [Test]
    public async Task stop_forwards_stop_hook_active_to_the_server() {
        using var fx = new Fixture(Config.Root);

        await fx.HandleAsync(StopWith(WrapUpMessage, stopHookActive: true), stdout: new StringWriter());

        var posted = fx.Sent.Single(s => s.StartsWith("/hooks/stop|", StringComparison.Ordinal));
        await Assert.That(JsonNode.Parse(posted[(posted.IndexOf('|') + 1)..])!["stop_hook_active"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("{}")]
    [Arguments("not json")]
    public async Task stop_writes_nothing_when_the_ack_does_not_ask_for_a_nudge(string? ack) {
        using var fx = new Fixture(Config.Root) { RespondJson = ack };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var stdout = new StringWriter();

        var exit = await fx.HandleAsync(StopWith(WrapUpMessage), stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout.ToString()).IsEmpty();
    }

    [Test]
    public async Task stop_writes_nothing_when_the_profile_opts_out_of_next_work() {
        using var fx = new Fixture(Config.Root, profile: new Profile { DisableNextWorkNudge = true }) { RespondJson = """{"completion_nudge":true}""" };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var stdout = new StringWriter();

        await fx.HandleAsync(StopWith(WrapUpMessage), stdout: stdout);

        await Assert.That(stdout.ToString()).IsEmpty();
    }

    [Test]
    public async Task stop_writes_nothing_for_a_headless_claude_run() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"completion_nudge":true}""", Env = key => key == "CLAUDE_CODE_ENTRYPOINT" ? "sdk-cli" : null };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var stdout = new StringWriter();

        await fx.HandleAsync(StopWith(WrapUpMessage), stdout: stdout);

        await Assert.That(stdout.ToString()).IsEmpty();
    }

    /// <summary>The ack and the message both ask for the block, so only the missing tools stop it.</summary>
    [Test]
    public async Task stop_writes_nothing_when_the_workitems_tools_are_not_registered() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"completion_nudge":true}""" };
        var stdout = new StringWriter();

        await fx.HandleAsync(StopWith(WrapUpMessage), stdout: stdout);

        await Assert.That(stdout.ToString()).IsEmpty();
    }

    [Test]
    public async Task stop_writes_nothing_when_the_last_message_is_not_a_wrap_up() {
        using var fx = new Fixture(Config.Root) { RespondJson = """{"completion_nudge":true}""" };
        fx.RegisterClaudeMcpServer("kcap-workitems");
        var stdout = new StringWriter();

        await fx.HandleAsync(StopWith("Not complete yet — waiting on your answer?"), stdout: stdout);

        await Assert.That(stdout.ToString()).IsEmpty();
    }

    // ── Server-rejected credential (HTTP 401) ───────────────────────────────────────────────
    // A 401 is not a transient failure the user can wait out. Exiting non-zero makes Claude
    // render its opaque "non-blocking status code" banner, which says nothing about recording
    // being paused; exit 0 plus a systemMessage says exactly what to do. Only `stop` nudges on
    // this path — `notification` fires on every permission prompt, so nudging there would stack
    // duplicate notices within one turn.

    [Test]
    public async Task stop_on_401_exits_zero_and_nudges_the_user_to_log_in() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","cwd":"/tmp"}"""),
            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);

        var notice = JsonNode.Parse(stdout.ToString().Trim());
        await Assert.That(notice!["systemMessage"]!.GetValue<string>()).IsEqualTo(AuthRejectionNotice.RecordingNotice(StoredCredentialState.LooksValid));
    }

    [Test]
    public async Task notification_on_401_exits_zero_without_a_notice() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.Unauthorized);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"Notification","session_id":"{{Sid}}","cwd":"/tmp"}"""),
            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout.ToString()).IsEmpty();
    }

    /// <summary>A server fault is retryable: the stop waits in the spool for the server to recover, so the
    /// hook exits cleanly rather than painting Claude's hook-error banner on every turn of an outage.</summary>
    [Test]
    public async Task stop_on_500_spools_and_exits_zero_without_a_notice() {
        using var fx = new Fixture(Config.Root, HttpStatusCode.InternalServerError);
        var stdout = new StringWriter { NewLine = "\n" };

        var exit = await new ClaudeHookCommand(Config.Root, Resolutions.At("http://localhost", Config.Root), new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, Resolutions.At("http://localhost", Config.Root), new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None).HandleCore(
            fx.Client, AuthStatus.Ok, fx.Spool, new StringReader(
                $$"""{"hook_event_name":"Stop","session_id":"{{Sid}}","cwd":"/tmp"}"""),
            stdout: stdout);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(fx.Spool.HasBacklog(Sid)).IsTrue();
        await Assert.That(stdout.ToString()).IsEmpty();
    }

    /// <summary>A hook stdout that has gone away mid-write — the decision is computed, and writing
    /// it out is what throws.</summary>
    sealed class ClosedPipeWriter : TextWriter {
        public bool Attempted { get; private set; }
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void Write(char value) => Fail();
        public override void Write(string? value) => Fail();

        void Fail() {
            Attempted = true;
            throw new IOException("Broken pipe");
        }
    }

    sealed class Fixture : IDisposable {
        readonly TempHome      _home = new();
        readonly string         _tmpHome;
        ConfigRoot     Config      { get; }
        readonly string         _spoolPath;
        public   List<string>   Sent        { get; } = [];
        public   List<string>   RouteOrder  { get; } = [];
        public   HookSpool      Spool       { get; }
        public   HttpClient     Client      { get; }
        public   TimeSpan       HoldOnPost  { get; set; } = TimeSpan.Zero;
        public   string?        RespondJson { get; set; }
        public   bool           PassNoticesCapable { get; init; }
        public   HttpStatusCode PostStatus  { get; set; }
        HookClock?              _clock;
        readonly StubHandler    _stub;

        /// <summary>Answers every lane the hook asks its HTTP factory for over the stub client, so what it sends there
        /// shows in <see cref="RouteOrder"/>. For a send that gives up on its own real-time timeout, which a loaded host
        /// can spend before a round trip to the real server completes.</summary>
        public bool LanesOnStub { get; init; }

        ICapacitorHttpClient Http => LanesOnStub ? new RecordingCapacitorHttpClient(_stub) : new FixedCapacitorHttpClient();

        // The memory-index endpoint is served over real HTTP, not by the stub handler above: the
        // memory lane builds its own authenticated client rather than borrowing the hook's, so a
        // handler stub could only ever test a wiring production does not have. The POST still goes
        // through the stub client, which answers regardless of host.
        readonly WireMockServer _memoryServer = WireMockServer.Start();

        /// <summary>The URL the hook posts to — the stub client answers regardless of host, so a test
        /// building its own resolution names this rather than a second literal.</summary>
        public string MemoryServerUrl => _memoryServer.Url!;

        public string         MemoryIndexBody   { get; set; } = "[]";
        public HttpStatusCode MemoryIndexStatus { get; set; } = HttpStatusCode.OK;
        public TimeSpan       MemoryIndexDelay  { get; set; } = TimeSpan.Zero;

        public string FlowDefinitionsBody { get; init; } = """{"definitions":[]}""";

        /// <summary>Whether the server answers the wake-up probe as one with the feature on; otherwise the route is unknown.</summary>
        public bool TakesWakeUps { get; init; }

        /// <summary>What the daemon exported into the session, as the hook reads it.</summary>
        public HostedAgent Hosted { get; init; } = HostedAgent.Terminal;

        /// <summary>Watches watcher spawns instead of launching them, when a test sets it.</summary>
        public FakeWatcherSpawner? Spawner { get; init; }

        /// <summary>The Claude process a SessionEnd reports; none unless a test names one.</summary>
        public ProcessIncarnation? EndingProcess { get; init; }

        /// <summary>The environment Claude Code ran the hook in. Empty by default, so the test host's own
        /// <c>CLAUDE_CODE_ENTRYPOINT</c> never reaches the hook.</summary>
        public Func<string, string?> Env { get; set; } = _ => null;
        public int FlowDefinitionsRequestCount => _memoryServer.LogEntries.Count(e => e.RequestMessage.Path == "/api/flows/definitions");

        /// <summary>Every request the stub server saw, for a test asserting that none arrived.</summary>
        public int ServerRequestCount => _memoryServer.LogEntries.Count;

        public int RequestCount(string path) => _memoryServer.LogEntries.Count(e => e.RequestMessage.Path == path);

        public bool MemoryIndexRequested    => MemoryIndexRequestCount > 0;
        public int  MemoryIndexRequestCount => _memoryServer.LogEntries
            .Count(e => e.RequestMessage.Path == "/api/memories/index");

        /// <summary>The query string of the last index GET, for a test pinning what the CLI asked for.</summary>
        public string? MemoryIndexQuery => _memoryServer.LogEntries
            .LastOrDefault(e => e.RequestMessage.Path == "/api/memories/index")?.RequestMessage.RawQuery;

        /// <summary>The resolution the hook reads its per-profile settings through. A test that
        /// needs a setting honoured passes the profile here rather than steering process-global
        /// state.</summary>
        public ProfileContext Profiles { get; }

        /// <param name="spoolTime">The clock the spool's drain budget runs on; the real one unless a test needs a drain
        /// that a loaded host cannot cut short.</param>
        public Fixture(ConfigRoot config, HttpStatusCode postStatus = HttpStatusCode.OK, Profile? profile = null, TimeProvider? spoolTime = null) {
            // The ephemeral home is what keeps the dev machine's own plugin state out — notably the
            // work-items-nudge availability gate, which reads whether the kcap plugin is effectively
            // installed under it.
            _tmpHome    = _home.Path;
            _spoolPath  = Path.Combine(_tmpHome, "spool");
            PostStatus  = postStatus;
            Config      = config;
            Profiles    = profile is null
                ? Resolutions.At(_memoryServer.Url!, config)
                : Resolutions.Of(profile, serverUrl: _memoryServer.Url);
            Spool = new HookSpool(_spoolPath, time: spoolTime ?? TimeProvider.System);
            _stub = new StubHandler(async (req, ct) => {
                if (req.Method == HttpMethod.Post) (_clock?.Time as TickingTimeProvider)?.MarkSend();
                var body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
                var path = req.RequestUri!.AbsolutePath;
                Sent.Add($"{path}|{body}");
                if (path.StartsWith("/hooks/", StringComparison.Ordinal)) RouteOrder.Add(path.Replace("/hooks/", ""));
                if (req.Method == HttpMethod.Get) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (HoldOnPost > TimeSpan.Zero) await Task.Delay(HoldOnPost, ct);
                var resp = new HttpResponseMessage(PostStatus);
                if (RespondJson is not null) resp.Content = new StringContent(RespondJson, System.Text.Encoding.UTF8, "application/json");
                return resp;
            });
            Client = new HttpClient(_stub);
        }

        /// <summary>One hook invocation, on a budget nothing advances: on the real clock a loaded host
        /// spends it before the POST, and the hook spools the event the test expects sent.
        /// <paramref name="elapsed"/> starts the budget partway into its ceiling, for the paths that give
        /// up on the arithmetic alone. A test that waits a budget out passes a <paramref name="clock"/>
        /// that runs, since a wait bounded by a frozen one never comes due.</summary>
        public Task<int> HandleAsync(string stdin, TimeSpan elapsed = default, HookClock? clock = null, TextWriter? stdout = null) {
            StubMemoryServer();

            clock ??= Aged(elapsed);
            _clock = clock;

            var watchers = Spawner is { } spawner
                ? TestWatchers.For(Config, Profiles, new FixedCapacitorHttpClient(), spawner)
                : TestWatchers.For(Config, Profiles, new FixedCapacitorHttpClient());

            return new ClaudeHookCommand(Config, Profiles, clock, _home, TestHarnesses.Under(_home), Hosted, Http, watchers, FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None, endingProcess: () => EndingProcess) { Env = Env }.HandleCore(
                Client, AuthStatus.Ok, Spool, new StringReader(stdin), stdout, PassNoticesCapable);
        }

        /// <summary>One hook invocation from its entry point, through what both arms share.</summary>
        /// <param name="clientUnavailable">Client creation fails, which sends the hook down the arm that never reaches HandleCore.</param>
        public Task<int> EnterAsync(string stdin, bool clientUnavailable = false) {
            StubMemoryServer();
            return new ClaudeHookCommand(Config, Profiles, new HookClock(TimeProvider.System), _home, TestHarnesses.Under(_home), Hosted, Http, TestWatchers.For(Config, Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None, endingProcess: () => EndingProcess) { Env = Env }
                .HandleWithDeps(Spool, new StringReader(stdin), () => clientUnavailable
                    ? Task.FromException<AuthAttempt>(new HttpRequestException("unreachable"))
                    : Task.FromResult(new AuthAttempt(Client, AuthStatus.Ok)));
        }

        /// <summary>One plan-read hook invocation, posting through the stub client.</summary>
        public Task<int> PlanReadAsync(string stdin, TextWriter stdout) {
            StubMemoryServer();
            return new ClaudeHookCommand(Config, Profiles, new HookClock(TimeProvider.System), _home, TestHarnesses.Under(_home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config, Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
                .HandlePlanReadCore(new StringReader(stdin), _ => Task.FromResult<HttpClient?>(Client), stdout);
        }

        /// <summary>One pass-notices prompt hook invocation, posting through the stub client.</summary>
        /// <param name="clientCreation">How long client creation takes on <paramref name="clock"/>, which must then tick.</param>
        public Task<int> PassNoticesAsync(string stdin, TextWriter stdout, HookClock? clock = null, TimeSpan clientCreation = default) =>
            new ClaudeHookCommand(Config, Profiles, _clock = clock ?? new HookClock(TimeProvider.System), _home, TestHarnesses.Under(_home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config, Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
                .HandlePassNoticesCore(new StringReader(stdin), _ => {
                    if (clientCreation > TimeSpan.Zero) ((TickingTimeProvider) _clock!.Time).Advance(clientCreation);
                    return Task.FromResult<HttpClient?>(Client);
                }, stdout);

        /// <summary>One plan-edit hook invocation, posting through the stub client on a budget that never runs down: on
        /// the real clock a loaded host spends it before the POST, which the hook then drops.</summary>
        public Task<int> PlanEditAsync(string stdin) =>
            new ClaudeHookCommand(Config, Profiles, new HookClock(new StoppedStopwatchTimeProvider()), _home, TestHarnesses.Under(_home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config, Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
                .HandlePlanEditCore(new StringReader(stdin), _ => Task.FromResult<HttpClient?>(Client));

        /// <summary>One task-list hook invocation.</summary>
        public Task<int> TaskListAsync(string stdin, TextWriter stdout) =>
            new ClaudeHookCommand(Config, Profiles, new HookClock(TimeProvider.System), _home, TestHarnesses.Under(_home), HostedAgent.Terminal, new FixedCapacitorHttpClient(), TestWatchers.For(Config, Profiles, new FixedCapacitorHttpClient()), FakeProcessStarter.Refusing(), router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None)
                .HandleTaskList(new StringReader(stdin), stdout);

        /// <summary>Registered per call, not in the constructor, so a test can set the body, status
        /// or delay after building the fixture. "None" auth keeps the real client construction off
        /// the token store.</summary>
        void StubMemoryServer() {
            _memoryServer.ResetMappings();   // mappings only — MemoryIndexRequestCount counts across calls
            _memoryServer.Given(Request.Create().WithPath("/auth/config").UsingGet())
                .RespondWith(Response.Create().WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json").WithBody("""{"provider":"None"}"""));

            var response = Response.Create().WithStatusCode((int) MemoryIndexStatus)
                .WithHeader("Content-Type", "application/json").WithBody(MemoryIndexBody);
            if (MemoryIndexDelay > TimeSpan.Zero) response = response.WithDelay(MemoryIndexDelay);

            _memoryServer.Given(Request.Create().WithPath("/api/memories/index").UsingGet()).RespondWith(response);

            _memoryServer.Given(Request.Create().WithPath("/api/flows/definitions").UsingGet())
                .RespondWith(Response.Create().WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json").WithBody(FlowDefinitionsBody));

            if (TakesWakeUps)
                _memoryServer.Given(Request.Create().WithPath("/api/wakeups").UsingGet()).RespondWith(Response.Create().WithStatusCode(400));
        }

        /// <summary>Installs the kcap plugin under the fixture's home with a bundled .mcp.json naming
        /// <paramref name="serverNames"/>, which is what makes those servers registered for Claude.</summary>
        public void RegisterClaudeMcpServer(params string[] serverNames) {
            var claude      = Path.Combine(_tmpHome, ".claude");
            var installPath = Path.Combine(claude, "plugins", "cache", "kcap", "kcap", "1.0.0");
            Directory.CreateDirectory(installPath);
            File.WriteAllText(Path.Combine(installPath, ".mcp.json"),
                """{"mcpServers":{""" + string.Join(",", serverNames.Select(n =>
                    $$"""{{System.Text.Json.JsonSerializer.Serialize(n)}}:{"command":"kcap","args":["mcp","{{n["kcap-".Length..]}}"]}""")) + "}}");
            File.WriteAllText(Path.Combine(claude, "plugins", "installed_plugins.json"),
                "{ \"plugins\": { \"kcap@kcap\": [ { \"scope\": \"user\", \"installPath\": " +
                System.Text.Json.JsonSerializer.Serialize(installPath) + ", \"version\": \"1.0.0\" } ] } }");
            File.WriteAllText(Path.Combine(claude, "settings.json"), "{ \"enabledPlugins\": { \"kcap@kcap\": true } }");
        }

        // Dot-prefixed files are the spool's own markers, not spooled hooks.
        public IEnumerable<string> SpoolFiles =>
            Directory.Exists(_spoolPath) ? Directory.EnumerateFiles(_spoolPath).Where(f => !Path.GetFileName(f).StartsWith('.')) : [];

        /// <summary>Drops a ".ordered-*" temp (the ordered drain's withheld-remainder namespace)
        /// straight into the spool dir, simulating a session-end held back by a prior ordered pass.</summary>
        public void WriteOrderedTemp(string sid, string jsonLine) {
            Directory.CreateDirectory(_spoolPath);
            File.WriteAllText(Path.Combine(_spoolPath, $"{sid}.ordered-1-1"), jsonLine + "\n");
        }

        public void Dispose() {
            Client.Dispose();
            _memoryServer.Stop();
            _home.Dispose();
        }
    }

    /// <summary>A fake clock that moves on by <paramref name="tick"/> at every read, and records the
    /// due time of the last timer created on the thread that sends the POST — the POST's own
    /// timeout, since nothing yields between creating it and calling the handler.</summary>
    sealed class TickingTimeProvider(TimeSpan tick) : TimeProvider {
        readonly FakeTimeProvider _inner = new();

        [ThreadStatic] static TimeSpan? t_lastTimer;

        public TimeSpan? TimerAtSend { get; private set; }

        public void MarkSend() => TimerAtSend = t_lastTimer;

        public void Advance(TimeSpan by) => _inner.Advance(by);

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override long GetTimestamp() {
            var now = _inner.GetTimestamp();
            _inner.Advance(tick);
            return now;
        }

        public override DateTimeOffset GetUtcNow() {
            var now = _inner.GetUtcNow();
            _inner.Advance(tick);
            return now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            t_lastTimer = dueTime;
            return _inner.CreateTimer(callback, state, dueTime, period);
        }
    }

    /// <summary>The real clock, read later by whatever <see cref="Skip"/> added, so its timers still fire in real time.</summary>
    sealed class HeadStartTimeProvider : TimeProvider {
        long _skipped;

        public void Skip(TimeSpan by) => _skipped += (long) (by.TotalSeconds * TimestampFrequency);

        public override long GetTimestamp() => base.GetTimestamp() + _skipped;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromSeconds((double) _skipped / TimestampFrequency);
    }

    /// <summary>The real clock with its stopwatch stopped: a hook budget started on it never runs down, while the waits
    /// it bounds still come due in real time.</summary>
    sealed class StoppedStopwatchTimeProvider : TimeProvider {
        readonly long _stoppedAt = System.GetTimestamp();

        public override long GetTimestamp() => _stoppedAt;
    }

    sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> impl) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => impl(r, ct);
    }

    /// <summary>Claude kills the hook at the manifest's timeout, so a longer ceiling would be cut off mid-write
    /// and a shorter one would waste budget the session-start context needs.</summary>
    [Test]
    public async Task The_session_start_ceiling_is_the_manifest_timeout() {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "kcap", "hooks", "hooks.json")))!;
        var timeout  = manifest["hooks"]!["SessionStart"]![0]!["hooks"]![0]!["timeout"]!.GetValue<int>();

        await Assert.That(TimeSpan.FromSeconds(timeout)).IsEqualTo(ClaudeHookCommand.SessionStartCeiling);
    }

    /// <summary>Claude gives up on the hook at the manifest's timeout and leaves its own prompt open, so a timeout that
    /// ends with the server's expiry loses the server's answer.</summary>
    [Test]
    public async Task The_permission_hook_outlives_the_servers_expiry() {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "kcap", "hooks", "hooks.json")))!;
        var timeout  = TimeSpan.FromSeconds(manifest["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!["timeout"]!.GetValue<int>());

        await Assert.That(timeout).IsGreaterThan(PermissionRequestHook.ServerExpiry);
        await Assert.That(timeout).IsEqualTo(PermissionRequestHook.Timeout);
    }

    /// <summary>Claude cancels a synchronous plugin SessionEnd hook after 1.5s whatever its timeout, which a
    /// slow shell start alone can exceed; an async one is started and left running past Claude's exit.</summary>
    [Test]
    public async Task The_session_end_hook_runs_async() {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "kcap", "hooks", "hooks.json")))!;
        var hook     = manifest["hooks"]!["SessionEnd"]![0]!["hooks"]![0]!;

        await Assert.That(hook["async"]?.GetValue<bool>()).IsTrue();
    }

    /// <summary>The hook log is what explains a session with no end, so a run's end held back says what its record said:
    /// one claimed and being posted, or one posted already or owed by nobody, never that the daemon posted it.</summary>
    [Test]
    public async Task A_held_back_session_end_says_what_its_record_said() {
        var pending = ClaudeHookCommand.SessionEndLeftAlone(Sid, SessionEndTurn.Pending, "not posted");
        var done    = ClaudeHookCommand.SessionEndLeftAlone(Sid, SessionEndTurn.Done, "not posted");

        await Assert.That(pending).Contains("claimed moments ago");
        await Assert.That(done).Contains("went on in another process");
        await Assert.That(pending).DoesNotContain("daemon");
        await Assert.That(done).DoesNotContain("daemon");
    }

    /// <summary>Only a synchronous hook's context reaches the agent, and nothing else asks for the notices. The
    /// SessionStart flag is what lets a start declare the capability, so it ships in the manifest that has the hook.</summary>
    [Test]
    public async Task The_pass_notices_hook_runs_synchronously_on_every_prompt() {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "kcap", "hooks", "hooks.json")))!;
        var hook     = manifest["hooks"]!["UserPromptSubmit"]!.AsArray()
            .SelectMany(e => e!["hooks"]!.AsArray())
            .Single(h => h!["command"]!.GetValue<string>().Split(' ').Contains(ClaudePassNotices.Flag))!;
        var start    = manifest["hooks"]!["SessionStart"]![0]!["hooks"]![0]!["command"]!.GetValue<string>();

        await Assert.That(hook["async"]?.GetValue<bool>() ?? false).IsFalse();
        await Assert.That(start.Split(' ')).Contains(ClaudePassNotices.CapableFlag);
    }

    /// <summary>The hook is synchronous, so matching any other tool would hold up every call to it.</summary>
    [Test]
    [Arguments("hooks.json")]
    [Arguments("hooks.windows.json")]
    public async Task The_task_list_hook_runs_on_the_plan_tools_of_any_kcap_server_and_nothing_else(string file) {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "kcap", "hooks", file)))!;
        var matcher  = new Regex(manifest["hooks"]!["PostToolUse"]!.AsArray()
            .Single(e => e!["matcher"]?.GetValue<string>().Contains("get_plan", StringComparison.Ordinal) is true)!["matcher"]!.GetValue<string>());

        foreach (var server in (string[])["kcap-plans", "kcap-work", "kcap", "kcap_mine"])
        foreach (var prefix in (string[])["mcp__plugin_kcap_", "mcp__"])
        foreach (var (toolset, tools) in McpToolsetTools.ByToolset)
        foreach (var tool in tools)
            await Assert.That(matcher.IsMatch($"{prefix}{server}__{tool.Name}")).IsEqualTo(toolset == "plans").Because($"{prefix}{server}__{tool.Name}");

        foreach (var name in (string[])["mcp__plugin_kcap_linear__get_plan", "mcp__linear__get_plan", "mcp__my-kcap__get_plan", "mcp__kcapfoo__get_plan", "mcp__claude_ai_kcap-plans__get_plan", "mcp__kcap__get_plans", "get_plan"])
            await Assert.That(matcher.IsMatch(name)).IsFalse().Because(name);
        await Assert.That(matcher.IsMatch("Agent")).IsTrue();
    }

    /// <summary>On Windows without Git Bash, Claude blocks the tool call when a synchronous hook that leaves
    /// <c>onFailure</c> unset fails or times out; kcap must never stand between the user and their tools.</summary>
    [Test]
    [Arguments("hooks.json")]
    [Arguments("hooks.windows.json")]
    public async Task Every_synchronous_hook_lets_the_action_go_ahead_when_it_fails(string file) {
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "kcap", "hooks", file)))!;
        var hooks    = ManifestHooks(manifest).Where(h => h["async"]?.GetValue<bool>() != true).ToList();

        await Assert.That(hooks).IsNotEmpty();
        foreach (var hook in hooks)
            await Assert.That(hook["onFailure"]?.GetValue<string>()).IsEqualTo("continue");
    }

    /// <summary>Windows bundles ship <c>hooks.windows.json</c> in place of <c>hooks.json</c>: it must be the same
    /// hooks, each naming <c>kcap.exe</c> with its arguments so Claude starts it with no shell.</summary>
    [Test]
    public async Task The_windows_manifest_is_the_same_hooks_started_without_a_shell() {
        var dir     = Path.Combine(RepoRoot(), "kcap", "hooks");
        var shell   = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "hooks.json")))!;
        var windows = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "hooks.windows.json")))!;

        foreach (var hook in ManifestHooks(windows)) {
            await Assert.That(hook["command"]?.GetValue<string>()).IsEqualTo("kcap.exe");
            await Assert.That(hook["args"]).IsTypeOf<JsonArray>();

            var args = hook["args"]!.AsArray().Select(a => a!.GetValue<string>());
            hook["command"] = "kcap " + string.Join(' ', args);
            hook.Remove("args");
        }

        await Assert.That(JsonNode.DeepEquals(windows, shell)).IsTrue();
    }

    static IEnumerable<JsonObject> ManifestHooks(JsonNode manifest) =>
        manifest["hooks"]!.AsObject()
            .SelectMany(e => e.Value!.AsArray())
            .SelectMany(g => g!["hooks"]!.AsArray())
            .Select(h => h!.AsObject())
            .ToList();

    static string RepoRoot([CallerFilePath] string here = "") {
        var dir = Path.GetDirectoryName(here);
        while (dir is not null && !File.Exists(Path.Combine(dir, "Capacitor.slnx")))
            dir = Path.GetDirectoryName(dir);

        return dir ?? throw new InvalidOperationException($"Could not locate repo root walking up from {here}");
    }
}
