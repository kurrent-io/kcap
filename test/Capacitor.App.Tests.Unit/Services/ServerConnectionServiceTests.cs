using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Remote.Models;
using Eventuous.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;
using AuthStatus = Capacitor.Cli.Core.AuthStatus;

namespace Capacitor.App.Tests.Unit.Services;

[NotInParallel(nameof(HubTestHost))]
public class ServerConnectionServiceTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static ServerConnectionService Lane(HubTestHost host, string? token = null) =>
        new(TimeProvider.System, host.Url, () => Task.FromResult(token));

    /// A lane whose reconnect ladder is the caller's, its last step repeating, for a test whose
    /// bound is that ladder rather than the behaviour under it.
    static ServerConnectionService Lane(HubTestHost host, TimeSpan[] reconnectDelays) =>
        new(TimeProvider.System, host.Url, () => Task.FromResult<string?>(null), reconnectDelays);

    /// The default bound is a hang guard, not a measure: it outlasts the lane's first four redial pauses
    /// (18 s), so a cold-start attempt that fails and recovers still connects inside it. A timeout names
    /// every value seen, so a lane stuck short of the match says where.
    static async Task<T> Next<T>(IObservable<T> source, Func<T, bool> match, int seconds = 30) {
        var seen = new List<T>();
        try {
            return await source.Do(v => { lock (seen) seen.Add(v); }).Where(match).Take(1).ToTask().WaitAsync(TimeSpan.FromSeconds(seconds));
        } catch (TimeoutException) {
            lock (seen) throw new TimeoutException($"No match within {seconds}s; saw: [{string.Join(", ", seen)}]");
        }
    }

    [Test]
    public async Task ConnectsAndServesDaemons() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.DaemonsHandler = () => [new DaemonInfo { Name = "work-mac", Connected = true }];
        await using var lane = Lane(host);
        lane.Start();

        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
        var daemons = await lane.GetConnectedDaemonsAsync(CancellationToken.None);
        await Assert.That(daemons![0].Name).IsEqualTo("work-mac");
    }

    /// A local server refuses a hub negotiation that names no kcap version above its client floor, and a server reads
    /// a version without the update-check opt-out as the update check being on.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_negotiation_carries_the_cli_version_and_the_update_check_opt_out(bool updateCheckOff) {
        string? negotiated = null;
        string? updateCheck = null;
        await using var host = await HubTestHost.StartAsync(inspect: request => {
            if (request.Path.Value?.EndsWith("/negotiate", StringComparison.Ordinal) != true) return;
            negotiated  = request.Headers[Cli.Core.HttpClientExtensions.CliVersionHeader].ToString();
            updateCheck = request.Headers[Cli.Core.HttpClientExtensions.UpdateCheckHeader].ToString();
        });
        await using var lane = new ServerConnectionService(
            TimeProvider.System, host.Url, () => Task.FromResult<string?>(null), updateCheckOff: updateCheckOff);
        lane.Start();

        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        await Assert.That(Cli.Core.HttpClientExtensions.CliVersion).IsNotNull();
        await Assert.That(negotiated).IsEqualTo(Cli.Core.HttpClientExtensions.CliVersion);
        await Assert.That(updateCheck).IsEqualTo(updateCheckOff ? "off" : "");
    }

    [Test]
    public async Task BroadcastsSurfaceAsObservables() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var agentsPing = lane.AgentInstancesChanged.Take(1).ToTask();
        var failure    = lane.LaunchFailures.Take(1).ToTask();
        await host.BroadcastAsync(HubBroadcasts.AgentInstancesChanged);
        await host.BroadcastAsync(HubBroadcasts.LaunchFailed, "a1", "launch_denied_by_owner: default");
        await agentsPing.WaitAsync(TimeSpan.FromSeconds(10));
        var f = await failure.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(f.AgentId).IsEqualTo("a1");
        await Assert.That(f.Reason).Contains("launch_denied_by_owner");
    }

    /// The server sends activity nudges only to a connection that asked for them, and forgets the ask with the
    /// connection. Once a watch holds, the lane nudges once itself: a move before it was sent to no one.
    [Test]
    public async Task Every_connection_watches_agent_activity_and_relays_its_nudges() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(20)]);
        var held = lane.AgentActivityChanged.Take(1).ToTask();
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
        await held.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(HubTestHost.ActivityWatches).IsEqualTo(1);

        var nudge = lane.AgentActivityChanged.Take(1).ToTask();
        await host.BroadcastAsync(HubBroadcasts.AgentActivityChanged);
        await nudge.WaitAsync(TimeSpan.FromSeconds(10));

        await HubTestHost.DropConnectionsAsync();
        await WaitUntilAsync(() => HubTestHost.ActivityWatches == 2, what: "a watch on the reconnected connection");
    }

    /// A watch the server fails to take on a connection that holds is asked for again; only the watch that holds
    /// nudges the lane.
    [Test]
    public async Task A_watch_the_server_fails_to_take_is_asked_for_again() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.ActivityWatchFailures = 2;
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(20)]);
        var held = lane.AgentActivityChanged.Take(1).ToTask();
        lane.Start();
        await held.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(HubTestHost.ActivityWatches).IsEqualTo(3);
    }

    /// Each push as the server sends it, one entry per HubBroadcasts name.
    static readonly Dictionary<string, object?[]> WirePushes = new() {
        [HubBroadcasts.AgentInstancesChanged]   = [],
        [HubBroadcasts.AgentActivityChanged]    = [],
        [HubBroadcasts.DaemonsChanged]          = [],
        [HubBroadcasts.DaemonAccountsChanged]   = [],
        [HubBroadcasts.LaunchFailed]            = ["a1", "reason"],
        [HubBroadcasts.PermissionPending]       = ["s1"],
        [HubBroadcasts.PermissionResponded]     = ["s1", "r1"],
        [HubBroadcasts.PermissionRequested]     = ["s1", "r1", "Bash", new { command = "ls" }, null],
        [HubBroadcasts.AcpElicitationRequested] = ["s1", "q1", "Pick one", null, false],
        [HubBroadcasts.PendingInputChanged]     = ["a1", "s1", Array.Empty<QueuedInputItem>()],
        [HubBroadcasts.TerminalOutput]          = ["a1", "aGk="],
        [HubBroadcasts.TerminalDimensions]      = ["a1", 80, 24],
        [HubBroadcasts.SessionTitleChanged]     = ["s1"],
        [HubBroadcasts.ActiveSessionAdded]      = ["s1"],
        [HubBroadcasts.ActiveSessionChanged]    = ["s1"],
        [HubBroadcasts.ActiveSessionRemoved]    = ["s1"],
        [HubBroadcasts.SessionDeleted]          = ["s1"],
        [HubBroadcasts.SessionEvalCompleted]    = ["s1"],
        [HubBroadcasts.SessionWhatsDoneGenerated] = ["s1"],
        [HubBroadcasts.SubagentAdopted]         = ["s1"],
        [HubBroadcasts.FlowsChanged]            = [],
        [HubBroadcasts.WorkItemsChanged]        = [],
        [HubBroadcasts.ProjectsChanged]         = [],
        [HubBroadcasts.WelcomeStateChanged]     = [],
        [HubBroadcasts.SessionAccessChanged]    = ["s1"],
        [HubBroadcasts.RawStreamAccessRevoked]  = ["AgentSession-s1"],
        [HubBroadcasts.HeldMessagesChanged]     = ["a1"],
        [HubBroadcasts.NotificationsChanged]    = [],
    };

    /// A push carrying arguments that no handler binds is dropped only after the client throws and
    /// catches a binding exception on its receive loop, so every push the server can send the app
    /// needs a handler of its arity, whether or not the app has a use for it.
    [Test]
    public async Task EveryServerPushBindsToAHandler() {
        var names = typeof(HubBroadcasts).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);
        await Assert.That(WirePushes.Keys).IsEquivalentTo(names);

        var recorder = new UnboundPushRecorder();
        await using var host = await HubTestHost.StartAsync();
        await using var lane = new ServerConnectionService(
            TimeProvider.System, host.Url, () => Task.FromResult<string?>(null), hubLogging: b => b.AddProvider(recorder));
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        // One unbound push of each kind, or the recorder's silence about the rest proves nothing.
        await host.BroadcastAsync("UnknownPing", "s1");
        await host.BroadcastAsync("UnknownNudge");
        foreach (var (name, args) in WirePushes) await host.BroadcastAsync(name, args);
        // The client binds and dispatches in arrival order, so this landing means every push above has.
        var drained = Next(lane.LaunchFailures, f => f.AgentId == "drain");
        await host.BroadcastAsync(HubBroadcasts.LaunchFailed, "drain", "");
        await drained;

        await Assert.That(recorder.Failures).IsEquivalentTo(new[] {
            "MissingHandler:UnknownPing", "ArgumentBindingFailure:UnknownPing", "MissingHandler:UnknownNudge",
        });
    }

    [Test]
    public async Task NoServerMeansDormantForever() {
        await using var lane = new ServerConnectionService(TimeProvider.System, serverUrl: null, () => Task.FromResult<string?>(null));
        lane.Start();
        var status = await lane.Status.Take(1).ToTask();
        await Assert.That(status.State).IsEqualTo(ServerLaneState.Dormant);
        await Assert.That(await lane.GetConnectedDaemonsAsync(CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task ColdStartFailureRetriesUntilServerAppears() {
        // Pins only: a cold connect against a dead URL (a started-then-stopped host, so the URL
        // is real but nothing answers) settles on Retrying, never throwing out of RunAsync.
        await using var host = await HubTestHost.StartAsync();
        var url = host.Url;
        await host.StopAsync();

        await using var lane = new ServerConnectionService(TimeProvider.System, url, () => Task.FromResult<string?>(null));
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Retrying, seconds: 15);
    }

    [Test]
    public async Task ConnectedCarriesTheTokenSubject() {
        await using var host = await HubTestHost.StartAsync();
        // A WorkOS-shaped token: "sub" and no team_id.
        const string token = "eyJhbGciOiJub25lIn0.eyJzdWIiOiJ1MSJ9.s";
        await using var lane = Lane(host, token);
        lane.Start();
        var status = await Next(lane.Status, s => s.State == ServerLaneState.Connected);
        await Assert.That(status.Subject).IsEqualTo("u1");
    }

    [Test]
    public async Task LaunchInvokesOverTheSharedConnection() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.LaunchHandler = payload => {
            // The payload arrives with the pinned snake_case names whatever the policy does.
            if (!payload.TryGetProperty("daemon_name", out var d) || d.GetString() != "work-mac")
                throw new InvalidOperationException("daemon_name missing");
            return "agent-42";
        };
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var outcome = await lane.StartAsync(
            new LaunchRequest("work-mac", "/work/repo", "claude", "do it"), CancellationToken.None);
        await Assert.That(outcome.Started).IsTrue();
        await Assert.That(outcome.AgentId).IsEqualTo("agent-42");
        await Assert.That(HubTestHost.LaunchCalls).IsEqualTo(1);
    }

    [Test]
    public async Task A_failed_launch_records_the_exception_in_the_lifecycle_log() {
        const string diagnostic = "test launch diagnostic";
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.LaunchHandler = _ => throw new HubException(diagnostic);
        (string Key, string? Value)[]? failure = null;
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => Task.FromResult<string?>(null),
            log: (evt, fields) => {
                if (evt == "server_launch_failed") failure = fields;
            });
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var outcome = await lane.StartAsync(new LaunchRequest("work-mac", "/work/repo", "claude", null), CancellationToken.None);

        await Assert.That(outcome.Started).IsFalse();
        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Single(field => field.Key == "detail").Value).Contains(diagnostic);
        await Assert.That(failure.Single(field => field.Key == "exception_type").Value).IsEqualTo("HubException");
    }

    [Test]
    public async Task LaunchWhileDisconnectedFailsWithoutThrowing() {
        await using var lane = new ServerConnectionService(TimeProvider.System, "http://127.0.0.1:1", () => Task.FromResult<string?>(null));
        lane.Start();
        var outcome = await lane.StartAsync(
            new LaunchRequest("d", "/r", "claude", null), CancellationToken.None);
        await Assert.That(outcome.Started).IsFalse();
        await Assert.That(outcome.Error).IsNotNull();
    }

    /// A ladder far longer than the test, so only the launch's own redial can bring the lane back.
    [Test]
    public async Task A_launch_that_finds_no_live_hub_redials_at_once() {
        await using var host = await HubTestHost.StartAsync();
        var calls = 0;
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromException<string?>(new HttpRequestException("first attempt fails"))
                : Task.FromResult<string?>(null), reconnectDelays: [TimeSpan.FromMinutes(10)]);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Retrying);

        var outcome = await lane.StartAsync(
            new LaunchRequest("d", "/r", "claude", null), CancellationToken.None);

        await Assert.That(outcome.Error).IsNull();
        await Assert.That(outcome.Started).IsTrue();
    }

    /// The connection a launch waits for can belong to whoever signed in meanwhile.
    [Test]
    public async Task A_launch_no_longer_wanted_once_its_redial_connects_is_not_sent() {
        await using var host = await HubTestHost.StartAsync();
        var calls = 0;
        var wanted = true;
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromException<string?>(new HttpRequestException("first attempt fails"))
                : SignInChanges(), reconnectDelays: [TimeSpan.FromMinutes(10)]);
        lane.Start();

        // The redial asks for the token, so this lands while the launch is waiting on it.
        Task<string?> SignInChanges() {
            Volatile.Write(ref wanted, false);
            return Task.FromResult<string?>(null);
        }

        await Next(lane.Status, s => s.State == ServerLaneState.Retrying);

        var sent = HubTestHost.LaunchCalls;
        var outcome = await lane.StartAsync(
            new LaunchRequest("d", "/r", "claude", null, StillWanted: () => Volatile.Read(ref wanted)), CancellationToken.None);

        await Assert.That(outcome.Started).IsFalse();
        await Assert.That(outcome.Withdrawn).IsTrue();
        await Assert.That(HubTestHost.LaunchCalls).IsEqualTo(sent);
    }

    /// SignalR awaits the token on every attempt with no deadline of its own; without one here, a
    /// resolve that never returns holds the lane short of Connected for good.
    [Test]
    public async Task A_token_resolve_that_never_returns_fails_the_attempt_rather_than_holding_the_lane() {
        await using var host = await HubTestHost.StartAsync();
        var calls = 0;
        var never = new TaskCompletionSource<string?>();
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () =>
            Interlocked.Increment(ref calls) == 1 ? never.Task : Task.FromResult<string?>(null)) {
            TokenTimeout = TimeSpan.FromMilliseconds(300),
        };
        lane.Start();

        await Next(lane.Status, s => s.State == ServerLaneState.Retrying, seconds: 10);
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
    }

    /// The retired loop is held in its subject read, which honours no cancellation. The restart must
    /// not wait on it forever, and when it does finish it must leave the newer loop's hub in place.
    [Test]
    public async Task A_restart_abandons_a_retired_loop_that_does_not_end() {
        var attemptCallIndex = 0;
        var hung = 0;
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HubTestHost.StartAsync(admissionDelay: TimeSpan.FromMilliseconds(200));
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => {
            if (Interlocked.Increment(ref attemptCallIndex) <= 2 || Interlocked.Exchange(ref hung, 1) == 1)
                return Task.FromResult<string?>(null);
            gateEntered.TrySetResult();
            return gate.Task;
        }) { LoopRetireGrace = TimeSpan.FromMilliseconds(300) };
        using var attemptReset = lane.Status
            .Where(s => s.State == ServerLaneState.Connecting)
            .Subscribe(_ => Interlocked.Exchange(ref attemptCallIndex, 0));
        lane.Start();
        await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await lane.RestartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        // Both hubs are connected here; only the live one's push may reach subscribers. The broadcast itself waits
        // for one connection, which the retired hub already is, so it could go out before the live one is admitted.
        await WaitUntilAsync(() => HubTestHost.AdmittedCount == 2, what: "both hubs admitted");
        var pings = 0;
        using (lane.AgentInstancesChanged.Subscribe(_ => Interlocked.Increment(ref pings))) {
            await host.BroadcastAsync(HubBroadcasts.AgentInstancesChanged);
            await WaitUntilAsync(() => Volatile.Read(ref pings) > 0, what: "the live hub's push");
            await Task.Delay(300);
        }
        await Assert.That(Volatile.Read(ref pings)).IsEqualTo(1);

        var connectingAfter = 0;
        using var dials = lane.Status.Skip(1)
            .Where(s => s.State == ServerLaneState.Connecting)
            .Subscribe(_ => Interlocked.Increment(ref connectingAfter));
        gate.SetResult(null);
        await Task.Delay(300);

        // A read that never redials, so a hub the retired loop cleared would show here as null.
        await Assert.That(await lane.GetConnectedDaemonsAsync(CancellationToken.None)).IsNotNull();
        await Assert.That(Volatile.Read(ref connectingAfter)).IsEqualTo(0);
    }

    /// A launch's redial is decided before it runs; a park landing in between must still win.
    [Test]
    public async Task A_launch_does_not_revive_a_parked_lane() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
        lane.ParkSignedOut();

        var outcome = await lane.StartAsync(
            new LaunchRequest("d", "/r", "claude", null), CancellationToken.None);

        await Assert.That(outcome.Unauthorized).IsTrue();
        await Task.Delay(300);
        await Assert.That((await lane.Status.Take(1).ToTask()).State).IsEqualTo(ServerLaneState.SignedOut);
    }

    /// An attempt already in flight, a sign-in restart's say, is waited on rather than restarted.
    [Test]
    public async Task A_launch_waits_on_an_attempt_in_flight_instead_of_restarting_it() {
        await using var host = await HubTestHost.StartAsync();
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => {
            if (Interlocked.Increment(ref calls) > 1) return Task.FromResult<string?>(null);
            entered.TrySetResult();
            return gate.Task;
        });
        var dials = 0;
        using var counting = lane.Status.Where(s => s.State == ServerLaneState.Connecting)
            .Subscribe(_ => Interlocked.Increment(ref dials));
        lane.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var launch = lane.StartAsync(new LaunchRequest("d", "/r", "claude", null), CancellationToken.None);
        await Task.Delay(300);
        gate.SetResult(null);
        var outcome = await launch.WaitAsync(TimeSpan.FromSeconds(15));

        await Assert.That(outcome.Started).IsTrue();
        await Assert.That(Volatile.Read(ref dials)).IsEqualTo(1);
    }

    /// Launches arriving while one redial is still connecting share it rather than each restarting
    /// the lane, which would cancel the connection the others are waiting on.
    [Test]
    public async Task Concurrent_launches_share_one_redial() {
        await using var host = await HubTestHost.StartAsync();
        var calls = 0;
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromException<string?>(new HttpRequestException("first attempt fails"))
                : SlowToken(), reconnectDelays: [TimeSpan.FromMinutes(10)]);
        static async Task<string?> SlowToken() {
            await Task.Delay(200);
            return null;
        }
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Retrying);

        var redials = 0;
        using var dials = lane.Status.Where(s => s.State == ServerLaneState.Connecting)
            .Subscribe(_ => Interlocked.Increment(ref redials));
        var launches = Enumerable.Range(0, 3).Select(async i => {
            await Task.Delay(i * 50);
            return await lane.StartAsync(new LaunchRequest("d", "/r", "claude", null), CancellationToken.None);
        }).ToList();
        var outcomes = await Task.WhenAll(launches);

        await Assert.That(outcomes.All(o => o.Started)).IsTrue();
        await Assert.That(Volatile.Read(ref redials)).IsEqualTo(1);
    }

    /// One line per change of state: Connecting is skipped, since a lane on the ladder alternates it
    /// with Retrying at every step.
    [Test]
    public async Task State_changes_reach_the_log_without_the_connecting_steps() {
        var events = new List<(string Event, string? State)>();
        await using var host = await HubTestHost.StartAsync();
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => Task.FromResult<string?>(null),
            log: (evt, fields) => { lock (events) events.Add((evt, fields.FirstOrDefault(f => f.Key == "state").Value)); });
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
        await Task.Delay(100);

        lock (events) {
            var states = events.Where(e => e.Event == "server_lane").Select(e => e.State).ToList();
            if (states is not ["Connected"]) throw new InvalidOperationException($"logged: [{string.Join(", ", states)}]");
        }
    }

    [Test]
    public async Task UnauthorizedNegotiateSurfacesSignedOutAndStaysThere() {
        await using var host = await HubTestHost.StartAsync(requireAuth: true);
        string? token = null;
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => Task.FromResult(token));
        lane.Start();

        await Next(lane.Status, s => s.State == ServerLaneState.SignedOut);

        // RunAsync's loop exits (never schedules a retry) on SignedOut, so the current value is
        // the final one until RestartAsync runs — nothing further to race against here.
        var latest = await lane.Status.Take(1).ToTask();
        await Assert.That(latest.State).IsEqualTo(ServerLaneState.SignedOut);

        var outcome = await lane.StartAsync(
            new LaunchRequest("d", "/r", "claude", null), CancellationToken.None);
        await Assert.That(outcome.Started).IsFalse();
        await Assert.That(outcome.Unauthorized).IsTrue();

        token = "some-token";
        await lane.RestartAsync();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
    }

    [Test]
    public async Task ParkSignedOutPublishesSignedOutAndStopsTheLoopUntilRestarted() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        lane.ParkSignedOut();
        await Next(lane.Status, s => s.State == ServerLaneState.SignedOut);

        var outcome = await lane.StartAsync(
            new LaunchRequest("d", "/r", "claude", null), CancellationToken.None);
        await Assert.That(outcome.Started).IsFalse();
        await Assert.That(outcome.Unauthorized).IsTrue();

        await lane.RestartAsync();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
    }

    [Test]
    public async Task ParkSignedOutWithIfEpochIgnoresAStaleEpochButHonorsTheCurrentOne() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        var connected = await Next(lane.Status, s => s.State == ServerLaneState.Connected);
        var staleEpoch = connected.Epoch;

        lane.ParkSignedOut();
        await Next(lane.Status, s => s.State == ServerLaneState.SignedOut);

        await lane.RestartAsync();
        var reconnected = await Next(lane.Status, s => s.State == ServerLaneState.Connected && s.Epoch != staleEpoch);

        lane.ParkSignedOut(staleEpoch); // captured before the park above — must be ignored
        await Task.Delay(200);
        var stillConnected = await lane.Status.Take(1).ToTask();
        await Assert.That(stillConnected.State).IsEqualTo(ServerLaneState.Connected);

        lane.ParkSignedOut(reconnected.Epoch); // the generation actually running — must park
        await Next(lane.Status, s => s.State == ServerLaneState.SignedOut);
    }

    /// Every restart is a new connection generation, so the epoch captured from the Connected the
    /// restart replaced cannot park the lane — even though nothing parked it in between and it is
    /// Connected again, the decision that epoch was made under is about a connection that is gone.
    [Test]
    public async Task ParkWithTheEpochOfAConnectionARestartReplacedIsIgnored() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        var first = await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        await lane.RestartAsync();
        var second = await Next(lane.Status, s => s.State == ServerLaneState.Connected && s.Epoch != first.Epoch);

        lane.ParkSignedOut(first.Epoch);
        await Task.Delay(200);
        var stillConnected = await lane.Status.Take(1).ToTask();
        await Assert.That(stillConnected.State).IsEqualTo(ServerLaneState.Connected);

        lane.ParkSignedOut(second.Epoch);
        await Next(lane.Status, s => s.State == ServerLaneState.SignedOut);
    }

    /// A park landing while a restart is between retiring one loop and admitting the next must
    /// stand: the restart admits nothing (the generation it reserved is no longer current), and the
    /// retired loop's remaining publishes — the Connecting a fresh attempt opens with included —
    /// are dropped rather than reviving the lane. ReadSubjectAsync's token read observes no
    /// cancellation, so gating it holds the retired loop, and with it the whole handover window,
    /// open for as long as the test needs.
    [Test]
    public async Task ParkWhileARestartAwaitsTheRetiredLoopLeavesTheLaneSignedOut() {
        var attemptCallIndex = 0;
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnoseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HubTestHost.StartAsync();
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => {
            var n = Interlocked.Increment(ref attemptCallIndex);
            if (n <= 2) return Task.FromResult<string?>(null);
            diagnoseEntered.TrySetResult();
            return gate.Task;
        });
        using var attemptReset = lane.Status
            .Where(s => s.State == ServerLaneState.Connecting)
            .Subscribe(_ => Interlocked.Exchange(ref attemptCallIndex, 0));
        lane.Start();

        // Connecting resets the counter after this read has started, so the count itself is not a signal.
        await diagnoseEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var restart = lane.RestartAsync();
        await Task.Delay(100); // it cannot pass the retired loop until the gate below releases it
        lane.ParkSignedOut();
        gate.SetResult(null);
        await restart;

        // An admitted loop publishes Connecting before it dials, so this only covers the schedule.
        await Task.Delay(300);
        var latest = await lane.Status.Take(1).ToTask();
        await Assert.That(latest.State).IsEqualTo(ServerLaneState.SignedOut);
    }

    /// SignalR's default policy closes the connection after its fourth try, handing the lane to a
    /// second loop on its own schedule; the shared ladder keeps reconnecting on its own, so the lane
    /// never goes back through Connecting however long the server takes.
    [Test]
    public async Task A_dropped_connection_keeps_reconnecting_past_the_fourth_attempt() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(20)]);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var redials = 0;
        using var watch = lane.Status.Where(s => s.State == ServerLaneState.Connecting).Subscribe(_ => Interlocked.Increment(ref redials));

        HubTestHost.RefuseNegotiation = true;
        // Status replays its current value, so only a Connected after the drop's Retrying counts.
        var reconnected = Next(lane.Status.SkipWhile(s => s.State != ServerLaneState.Retrying), s => s.State == ServerLaneState.Connected);
        await HubTestHost.DropConnectionsAsync();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (HubTestHost.RefusedNegotiations < 6 && DateTime.UtcNow < deadline) await Task.Delay(20);
        await Assert.That(HubTestHost.RefusedNegotiations).IsGreaterThanOrEqualTo(6);

        HubTestHost.RefuseNegotiation = false;
        await reconnected;

        await Assert.That(Volatile.Read(ref redials)).IsEqualTo(0);
    }

    /// A server that takes each connection and closes it at once would otherwise be redialled on the ladder's first
    /// step forever; a connection that does not outlast the longest step leaves the ladder where it was.
    [Test]
    public async Task A_connection_closed_at_once_after_failed_starts_keeps_the_ladders_place() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(3)]);
        HubTestHost.RefuseNegotiation = true;
        lane.Start();
        await WaitUntilAsync(() => HubTestHost.RefusedNegotiations >= 1, what: "a refused start");
        HubTestHost.RefuseNegotiation = false;
        await Next(lane.Status, s => s.State == ServerLaneState.Connected, seconds: 15);

        var redial = Next(lane.Status.Skip(1), s => s.State == ServerLaneState.Connecting, seconds: 15);
        var closed = System.Diagnostics.Stopwatch.StartNew();
        await HubTestHost.CloseConnectionsAsync();
        await redial;

        await Assert.That(closed.Elapsed).IsGreaterThan(TimeSpan.FromSeconds(2));
    }

    /// Time spent reconnecting is not time connected: two short connections either side of a long outage leave the ladder
    /// where it was.
    [Test]
    public async Task An_outage_between_two_short_connections_keeps_the_ladders_place() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(3)]);
        HubTestHost.RefuseNegotiation = true;
        lane.Start();
        await WaitUntilAsync(() => HubTestHost.RefusedNegotiations >= 1, what: "a refused start");
        HubTestHost.RefuseNegotiation = false;
        await Next(lane.Status, s => s.State == ServerLaneState.Connected, seconds: 15);

        // Dropped at once and kept out past the longest step, then back in place.
        var back = Next(lane.Status.SkipWhile(s => s.State != ServerLaneState.Retrying), s => s.State == ServerLaneState.Connected, seconds: 20);
        HubTestHost.RefuseNegotiation = true;
        await HubTestHost.DropConnectionsAsync();
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        HubTestHost.RefuseNegotiation = false;
        await back;

        var redial = Next(lane.Status.Skip(1), s => s.State == ServerLaneState.Connecting, seconds: 15);
        var closed = System.Diagnostics.Stopwatch.StartNew();
        await HubTestHost.CloseConnectionsAsync();
        await redial;

        await Assert.That(closed.Elapsed).IsGreaterThan(TimeSpan.FromSeconds(2));
    }

    /// A refused credential is what kcap login repairs, so a reconnect that meets one parks the lane at once,
    /// even when every later attempt would fail some other way: SignalR closes a connection the policy gave
    /// up on with its own exception, not the 401.
    [Test]
    public async Task A_reconnect_refused_as_unauthorized_parks_the_lane() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(20)]);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        HubTestHost.UnauthorizedNegotiations = 1;
        HubTestHost.RefuseNegotiation        = true;
        var parked = Next(lane.Status, s => s.State == ServerLaneState.SignedOut, seconds: 15);
        await HubTestHost.DropConnectionsAsync();

        await parked;
    }

    /// Waking from sleep, the lane dials before the network is up: the expired token cannot be refreshed yet, which
    /// says nothing about the sign-in.
    [Test]
    public async Task A_token_refresh_that_got_no_answer_retries_instead_of_signing_out() {
        var unanswered = new CredentialState(null, AuthStatus.Expired) { RefreshUnanswered = true };
        var renewed = false;
        var states = new List<ServerLaneState>();
        await using var host = await HubTestHost.StartAsync(requireAuth: true);
        await using var lane = new ServerConnectionService(
            TimeProvider.System, host.Url, () => Task.FromResult(ServerConnectionService.BearerOf(
                Volatile.Read(ref renewed) ? new CredentialState("renewed", AuthStatus.Ok) : unanswered)),
            [TimeSpan.FromMilliseconds(20)]);
        using var seen = lane.Status.Subscribe(s => { lock (states) states.Add(s.State); });
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Retrying);

        Volatile.Write(ref renewed, true);
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        lock (states) if (states.Contains(ServerLaneState.SignedOut)) throw new InvalidOperationException($"saw: [{string.Join(", ", states)}]");
    }

    [Test]
    public async Task ParkSignedOutDuringATransportLossRetryingSequenceStaysParked() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(30)]);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        await host.StopAsync(); // triggers SignalR's own automatic-reconnect cycle
        await Next(lane.Status, s => s.State == ServerLaneState.Retrying, seconds: 15);

        lane.ParkSignedOut();
        await Next(lane.Status, s => s.State == ServerLaneState.SignedOut);

        // The next reconnect tick is 30ms. A stale loop that still publishes would have landed.
        await Task.Delay(200);
        var latest = await lane.Status.Take(1).ToTask();
        await Assert.That(latest.State).IsEqualTo(ServerLaneState.SignedOut);
    }

    // Each connect attempt's token provider calls are: SignalR's own two internal reads
    // (negotiate + transport, resolved fast so hub.StartAsync completes normally), then
    // ReadSubjectAsync's own third read, gated so the park below deterministically lands while that
    // continuation is still pending. The per-attempt counter resets on every Connecting so a
    // retry re-fast-paths its own first two reads. That reset also drops a count the test was
    // polling, so the third read signals directly.
    [Test]
    public async Task ParkSignedOutDuringAnInFlightConnectDiscardsTheRacingConnectedPublish() {
        var attemptCallIndex = 0;
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnoseEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await HubTestHost.StartAsync();
        await using var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => {
            var n = Interlocked.Increment(ref attemptCallIndex);
            if (n <= 2) return Task.FromResult<string?>(null);
            diagnoseEntered.TrySetResult();
            return gate.Task;
        });
        using var attemptReset = lane.Status
            .Where(s => s.State == ServerLaneState.Connecting)
            .Subscribe(_ => Interlocked.Exchange(ref attemptCallIndex, 0));
        lane.Start();

        await diagnoseEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        lane.ParkSignedOut();
        gate.SetResult(null); // release ReadSubjectAsync — its Connected publish must be discarded

        await Task.Delay(200); // give the racing Connected publish, if any, time to (wrongly) land
        var latest = await lane.Status.Take(1).ToTask();
        await Assert.That(latest.State).IsEqualTo(ServerLaneState.SignedOut);
    }

    [Test]
    public async Task UnauthorizedIsDetectedAnywhereInTheExceptionChain() {
        var wrapped = new InvalidOperationException(
            "outer", new HttpRequestException("401", null, System.Net.HttpStatusCode.Unauthorized));

        await Assert.That(ServerConnectionService.IsUnauthorized(wrapped)).IsTrue();
        await Assert.That(ServerConnectionService.IsUnauthorized(
            new HttpRequestException("403", null, System.Net.HttpStatusCode.Forbidden))).IsFalse();
        await Assert.That(ServerConnectionService.IsUnauthorized(new InvalidOperationException("no http"))).IsFalse();
    }

    [Test]
    public async Task PermissionBroadcastsSurfaceTyped() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var pending = lane.PermissionPending.Take(1).ToTask();
        var responded = lane.PermissionResponded.Take(2).ToList().ToTask();
        var requests = lane.PermissionRequests.Take(2).ToList().ToTask();
        var elicitations = lane.ElicitationRequests.Take(1).ToTask();
        var access = lane.SessionAccessChanged.Take(1).ToTask();

        await host.BroadcastAsync(HubBroadcasts.PermissionPending, "s1");
        await host.BroadcastAsync(HubBroadcasts.PermissionResponded, "s1", "r1");
        await host.BroadcastAsync(HubBroadcasts.PermissionResponded, "s1", null);
        await host.BroadcastAsync(HubBroadcasts.PermissionRequested, "s1", "r1", "Bash", new { command = "ls" }, null);
        await host.BroadcastAsync(HubBroadcasts.PermissionRequested, "s1", "r2", "fs/write", null,
            new[] { new AcpInteractionOption { OptionId = "allow-once", Label = "Allow", Kind = "allow_once" } });
        await host.BroadcastAsync(HubBroadcasts.AcpElicitationRequested, "s1", "q1", "Pick one",
            new[] { new AcpInteractionOption { OptionId = "a", Label = "A", MinSelections = 1, MaxSelections = 1 } }, false);
        await host.BroadcastAsync(HubBroadcasts.SessionAccessChanged, "s1");

        await Assert.That(await pending.WaitAsync(TimeSpan.FromSeconds(10))).IsEqualTo("s1");
        var pings = await responded.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(pings[0].RequestId).IsEqualTo("r1");
        await Assert.That(pings[1].RequestId).IsNull();
        var reqs = await requests.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(reqs[0].ToolInput!.Value.GetProperty("command").GetString()).IsEqualTo("ls");
        await Assert.That(reqs[0].Options).IsNull();
        await Assert.That(reqs[1].Options![0].OptionId).IsEqualTo("allow-once");
        var q = await elicitations.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(q.Prompt).IsEqualTo("Pick one");
        await Assert.That(q.Options[0].MaxSelections).IsEqualTo(1);
        await Assert.That(await access.WaitAsync(TimeSpan.FromSeconds(10))).IsEqualTo("s1");
    }

    /// One option missing its id must not cost the whole push, and no option may reach a card
    /// without one: the malformed array reads as no options, which asks for free text.
    [Test]
    public async Task AnElicitationWithAMalformedOptionSurfacesWithNoOptions() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var elicitations = lane.ElicitationRequests.Take(1).ToTask();
        await host.BroadcastAsync(HubBroadcasts.AcpElicitationRequested, "s1", "q1", "Pick one",
            new object[] { new { option_id = "a", label = "A" }, new { label = "B" } }, false);

        var q = await elicitations.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(q.Prompt).IsEqualTo("Pick one");
        await Assert.That(q.Options).IsEmpty();
    }

    /// An empty option id is offered, not missing: the daemon accepts an empty-string enum value
    /// and resolves by exact id, so dropping it would degrade a selection question into a
    /// free-text card whose answer cannot satisfy that contract.
    [Test]
    public async Task AnElicitationOptionWithAnEmptyIdStillReachesTheCard() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var elicitations = lane.ElicitationRequests.Take(1).ToTask();
        await host.BroadcastAsync(HubBroadcasts.AcpElicitationRequested, "s1", "q1", "Pick one",
            new object[] { new { option_id = "", label = "Default" }, new { option_id = "b", label = "B" } }, false);

        var q = await elicitations.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(q.Options.Select(o => o.OptionId)).IsEquivalentTo(new[] { "", "b" });
    }

    [Test]
    public async Task ToolInputSentAsAJsonStringIsParsed() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);
        var request = lane.PermissionRequests.Take(1).ToTask();
        await host.BroadcastAsync(HubBroadcasts.PermissionRequested, "s1", "r1", "Bash", "{\"command\":\"pwd\"}", null);
        var r = await request.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(r.ToolInput!.Value.GetProperty("command").GetString()).IsEqualTo("pwd");
    }

    [Test]
    public async Task InvokesRouteToTheHubAndClassifyDenial() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.ChatSubscribeHandler = sid => sid != "hidden";
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        await Assert.That((await lane.RequestStopAgentAsync("a1", CancellationToken.None)).Result).IsEqualTo(HubCallResult.Ok);
        await Assert.That(HubTestHost.StopCalls).Contains("a1");
        await Assert.That((await lane.SubscribeToChatAsync("s1", CancellationToken.None)).Result).IsEqualTo(HubCallResult.Ok);
        await Assert.That((await lane.SubscribeToChatAsync("hidden", CancellationToken.None)).Result).IsEqualTo(HubCallResult.Denied);
        await Assert.That((await lane.RegisterSessionAccessWatchAsync("hidden", CancellationToken.None)).Result).IsEqualTo(HubCallResult.Denied);
        await Assert.That((await lane.UnsubscribeFromChatAsync("s1", CancellationToken.None)).Result).IsEqualTo(HubCallResult.Ok);
        await Assert.That(HubTestHost.ChatUnsubscribes).Contains("s1");
    }

    [Test]
    public async Task InvokesReportNotConnectedWithoutALiveHub() {
        await using var lane = new ServerConnectionService(TimeProvider.System, serverUrl: null, () => Task.FromResult<string?>(null));
        lane.Start();
        await Assert.That((await lane.RequestStopAgentAsync("a1", CancellationToken.None)).Result).IsEqualTo(HubCallResult.NotConnected);

        var tailed = new List<StreamEventEnvelope>();
        await foreach (var envelope in lane.TailStreamAsync("AgentSession-s1", null, CancellationToken.None)) tailed.Add(envelope);
        await Assert.That(tailed).IsEmpty();
    }

    [Test]
    public async Task StreamTailYieldsPushedEventsInOrderAndADeniedStreamThrows() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.StreamHandler = stream => stream != "AgentSession-hidden";
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var received = new List<StreamEventEnvelope>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tail = Task.Run(async () => {
            await foreach (var envelope in lane.TailStreamAsync("AgentSession-s1", 4, cts.Token)) {
                received.Add(envelope);
                if (received.Count == 2) break;
            }
        });
        await WaitUntilAsync(() => HubTestHost.StreamSubscribes.Contains(("AgentSession-s1", (ulong?)4)), what: "the subscribe");
        var hello = Envelope("AgentSession-s1", 5, "hello");
        var world = Envelope("AgentSession-s1", 6, "world");
        await host.PushStreamEventAsync(hello);
        // At or before the last seen position: the client drops it.
        await host.PushStreamEventAsync(Envelope("AgentSession-s1", 5, "duplicate"));
        await host.PushStreamEventAsync(world);
        await tail.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(received.Select(e => e.StreamPosition)).IsEquivalentTo(new ulong[] { 5, 6 });
        await Assert.That(received[0].JsonPayload).Contains("hello");
        await Assert.That(received[0].EventId).IsEqualTo(hello.EventId);
        await Assert.That(received[0].EventType).IsEqualTo(hello.EventType);
        await Assert.That(received[0].GlobalPosition).IsEqualTo(hello.GlobalPosition);
        await Assert.That(received[0].Timestamp).IsEqualTo(hello.Timestamp);
        await Assert.That(received[1].EventId).IsEqualTo(world.EventId);
        await Assert.That(received[1].EventType).IsEqualTo(world.EventType);
        await Assert.That(received[1].GlobalPosition).IsEqualTo(world.GlobalPosition);
        await Assert.That(received[1].Timestamp).IsEqualTo(world.Timestamp);

        await using var denied = lane.TailStreamAsync("AgentSession-hidden", null, cts.Token).GetAsyncEnumerator(cts.Token);
        HubException? error = null;
        try { await denied.MoveNextAsync(); } catch (HubException ex) { error = ex; }
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Message).Contains(WireTokens.StreamNotAuthorized);
    }

    /// The client resubscribes a reconnected connection's streams in turn and stops at the first refusal, so a
    /// reconnect ends every open tail and each consumer re-tails on its own.
    [Test]
    public async Task A_reconnect_ends_every_open_tail() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host, [TimeSpan.FromMilliseconds(20)]);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tails = new[] { "AgentSession-s1", "AgentSession-s2" }.Select(stream => Task.Run(async () => {
            await foreach (var _ in lane.TailStreamAsync(stream, null, cts.Token)) { }
        })).ToArray();
        await WaitUntilAsync(() => HubTestHost.StreamSubscribes.Count == 2, what: "both subscribes");

        await HubTestHost.DropConnectionsAsync();
        await Task.WhenAll(tails).WaitAsync(TimeSpan.FromSeconds(15));
    }

    // A dropped connection reconnects in place, so a close is what ends a tail without a reconnect. The client
    // completes the channel with its own cancellation token, which must read as an ended tail.
    [Test]
    public async Task StreamTailEndsCleanlyWhenTheServerClosesTheConnection() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tail = Task.Run(async () => {
            await foreach (var _ in lane.TailStreamAsync("AgentSession-s1", null, cts.Token)) { }
        });
        await WaitUntilAsync(() => HubTestHost.StreamSubscribes.Contains(("AgentSession-s1", null)), what: "the subscribe");

        await HubTestHost.CloseConnectionsAsync();
        await tail.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Test]
    public async Task TerminalSubscribeReplaysDimensionsAndBufferThenTheInvokesRecordViewportAndInput() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.TerminalDims = (120, 40);
        HubTestHost.TerminalReplay.Add("hel"u8.ToArray());
        HubTestHost.TerminalReplay.Add("lo"u8.ToArray());
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var dims = lane.TerminalDimensions.Take(1).ToTask();
        var frames = lane.TerminalOutput.Take(2).ToList().ToTask();
        await Assert.That((await lane.SubscribeToTerminalAsync("a1", CancellationToken.None)).Result).IsEqualTo(HubCallResult.Ok);
        await Assert.That(await dims.WaitAsync(TimeSpan.FromSeconds(10))).IsEqualTo(new TerminalSize("a1", 120, 40));
        var received = await frames.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(received.Select(f => Encoding.UTF8.GetString(Convert.FromBase64String(f.Base64)))).IsEquivalentTo(new[] { "hel", "lo" });

        await lane.RequestResizeTerminalAsync("a1", 100, 30, CancellationToken.None);
        await lane.ReleaseResizeTerminalAsync("a1", CancellationToken.None);
        await lane.SendUserInputAsync("a1", "fix it", [], CancellationToken.None);
        await lane.SendUserInputAsync("a1", "see this", ["0123456789abcdef0123456789abcdef"], CancellationToken.None);
        var discardedId = Guid.NewGuid();
        await Assert.That((await lane.DiscardQueuedInputAsync("a1", discardedId, CancellationToken.None)).Result).IsEqualTo(HubCallResult.Ok);
        await lane.SendSpecialKeyAsync("a1", SpecialKeys.Escape, CancellationToken.None);
        await lane.UnsubscribeFromTerminalAsync("a1", CancellationToken.None);
        await Assert.That(HubTestHost.Resizes).Contains(("a1", 100, 30));
        await Assert.That(HubTestHost.ResizeReleases).Contains("a1");
        await Assert.That(HubTestHost.UserInputs).Contains(("a1", "fix it"));
        await Assert.That(HubTestHost.UserInputAttachments[0]).IsNull();
        await Assert.That(HubTestHost.UserInputAttachments[1]).IsEquivalentTo(new[] { "0123456789abcdef0123456789abcdef" });
        await Assert.That(HubTestHost.Discards).Contains(new DiscardQueuedInputRequest("a1", discardedId));
        await Assert.That(HubTestHost.SpecialKeys).Contains(("a1", "Escape"));
        await Assert.That(HubTestHost.TerminalUnsubscribes).Contains("a1");
    }

    [Test]
    public async Task TheChatJoinSnapshotAndPendingInputPushesSurfaceAsQueueUpdates() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.ChatSnapshot.Add(new QueuedInputItem { DispatchId = Guid.NewGuid(), SenderUserId = "u2", Text = "queued one" });
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var updates = lane.PendingInputChanged.Take(2).ToList().ToTask();
        await Assert.That((await lane.SubscribeToChatAsync("s1", CancellationToken.None)).Result).IsEqualTo(HubCallResult.Ok);
        await host.BroadcastAsync(HubBroadcasts.PendingInputChanged, "a1", "s1",
            new[] { new QueuedInputItem { DispatchId = Guid.NewGuid(), Text = "queued two" } });
        var received = await updates.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(received[0].SessionId).IsEqualTo("s1");
        await Assert.That(received[0].Items.Single().Text).IsEqualTo("queued one");
        await Assert.That(received[1].Items.Single().Text).IsEqualTo("queued two");
    }

    /// An unreadable push is no news about the queue. Publishing it as an empty one would retire
    /// every prompt the strip is showing on behalf of the server that still holds them.
    [Test]
    public async Task AnUnreadableQueuePushIsSkippedRatherThanPublishedAsAnEmptyQueue() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        var update = lane.PendingInputChanged.Take(1).ToTask();
        using var malformed = JsonDocument.Parse("""[{"dispatch_id":"not-a-guid","text":"unreadable"}]""");
        await host.BroadcastAsync(HubBroadcasts.PendingInputChanged, "a1", "s1", malformed.RootElement);
        await host.BroadcastAsync(HubBroadcasts.PendingInputChanged, "a1", "s1",
            new[] { new QueuedInputItem { DispatchId = Guid.NewGuid(), Text = "readable" } });
        var received = await update.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(received.Items.Single().Text).IsEqualTo("readable");
    }

    static StreamEventEnvelope Envelope(string stream, ulong position, string content) => new() {
        EventId = Guid.NewGuid(), Stream = stream, EventType = CanonicalEventTypes.UserMessageReceived,
        StreamPosition = position, GlobalPosition = position, Timestamp = DateTime.UtcNow,
        JsonPayload = $$"""{"content":"{{content}}"}""",
    };

    /// The subscription client's cleanup removes a stream's registration by name, so a replacement
    /// that registered first would lose its own; and ending an enumeration tells the server
    /// nothing, so the tail has to.
    [Test]
    public async Task AnEndedTailUnsubscribesOnTheServerAndAReplacementWaitsForThatFirst() {
        await using var host = await HubTestHost.StartAsync();
        await using var lane = Lane(host);
        lane.Start();
        await Next(lane.Status, s => s.State == ServerLaneState.Connected);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var firstEnded = false;
        var first = Task.Run(async () => {
            await foreach (var _ in lane.TailStreamAsync("AgentSession-s1", null, cts.Token)) { }
            firstEnded = true;
        });
        await WaitUntilAsync(() => HubTestHost.StreamSubscribes.Count == 1, what: "the first subscribe");

        var received = new List<StreamEventEnvelope>();
        var second = Task.Run(async () => {
            await foreach (var envelope in lane.TailStreamAsync("AgentSession-s1", 4, cts.Token)) {
                received.Add(envelope);
                break;
            }
        });
        await WaitUntilAsync(() => HubTestHost.StreamSubscribes.Count == 2, what: "the second subscribe");
        // The replaced tail ended, and told the server so, before the replacement subscribed.
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(firstEnded).IsTrue();
        await Assert.That(HubTestHost.StreamUnsubscribes).IsEquivalentTo(new[] { "AgentSession-s1" });

        await host.PushStreamEventAsync(Envelope("AgentSession-s1", 5, "hello"));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(received.Single().StreamPosition).IsEqualTo(5UL);
        await WaitUntilAsync(() => HubTestHost.StreamUnsubscribes.Count == 2, what: "the second unsubscribe");
    }

    /// <summary>The installation is retired between negotiation and the WebSocket upgrade, the one moment the
    /// negotiation's own check has already passed: the upgrade, which carries the bearer, must never reach the
    /// port.</summary>
    [Test]
    public async Task A_websocket_upgrade_after_the_installation_is_retired_never_reaches_the_port() {
        var root = new LocalRoot(Tmp.CreateDir("local"));
        root.EnsureCreated();

        InstallRegistry? installed = null;
        var negotiations = 0;
        var upgrades     = 0;

        await using var host = await HubTestHost.StartAsync(onRequest: (path, upgrade) => {
            if (path.EndsWith("/negotiate", StringComparison.Ordinal) && Interlocked.Increment(ref negotiations) == 1)
                LocalStateFiles.PublishRegistry(root, installed!.RetireActive());
            if (upgrade) Interlocked.Increment(ref upgrades);
        });

        var port = new Uri(host.Url).Port;
        installed = InstallRegistry.Empty.WithActive(new("0123456789abcdef0123456789abcdef", port, $"http://localhost:{port}", "1.0.0"));
        LocalStateFiles.PublishRegistry(root, installed);

        await using var lane = new ServerConnectionService(
            TimeProvider.System, host.Url, () => Task.FromResult<string?>("token"), localRoot: root);
        var connected = false;
        using var watch = lane.Status.Subscribe(s => connected |= s.State == ServerLaneState.Connected);
        lane.Start();

        await Next(lane.Status, s => s.State == ServerLaneState.Retrying);

        await Assert.That(Volatile.Read(ref negotiations)).IsGreaterThanOrEqualTo(1);
        await Assert.That(Volatile.Read(ref upgrades)).IsEqualTo(0);
        await Assert.That(connected).IsFalse();
    }
}
