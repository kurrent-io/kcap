using System.Diagnostics;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Commands.Harness;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Harness.Claude;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Cli.Tests.Unit.Harness.Claude;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Tests.Unit.Commands.Harness;

/// <summary>
/// A terminal session's finished tool or turn reported to its daemon's steering socket, which answers at the terminal a
/// prompt the daemon holds for it: which hooks send it, with what, and how long a wedged daemon can hold the hook.
/// </summary>
[ExcludeOn(OS.Windows)] // steering isn't offered there
public class ClaudeHookSteeringSettledTests {
    [TempHome]        public required TempHome        Home    { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    const string Name = "t";
    const string Sid  = "9dc2775376454e4691ecc2d69973c152";
    const string Sub  = "3f2504e04f8911d39a0c0305e82c3301";

    string SocketPath {
        get {
            Daemons.CreateDir(Name);

            return Daemons.Store.SteeringSocketPath(Name);
        }
    }

    async Task<int> RunAsync(HostedAgent hosted, string eventName, HookClock? clock = null, string extraFields = "") {
        var profiles = Resolutions.Of(new Profile { ServerUrl = "http://server.example", Daemon = new DaemonSettings { Name = Name } });
        var payload  = $$"""{"hook_event_name":"{{eventName}}","session_id":"{{Sid}}","cwd":"/tmp","tool_name":"Bash","tool_input":{"command":"ls"}{{extraFields}}}""";
        using var client = new HttpClient();

        return await new ClaudeHookCommand(Config.Root, profiles, clock ?? new HookClock(new FakeTimeProvider()), Home, TestHarnesses.Under(Home), hosted,
                new FixedCapacitorHttpClient(), TestWatchers.For(Config.Root, profiles, new FixedCapacitorHttpClient()), SystemProcessStarter.Instance,
                router: new GitProviderRouter(), workdir: new WorkingDirectory(AppContext.BaseDirectory), accounts: TestAccounts.None,
                steering: new SteeringSocketClient(Daemons.Store, profiles))
            .HandleWithDeps(new HookSpool(Config.Root, time: TimeProvider.System, server: null), new StringReader(payload),
                () => Task.FromResult(new AuthAttempt(client, AuthStatus.Ok, null, null)), new StringWriter());
    }

    /// <summary>The notice carries the call's id, and its name and input as well, which are all Claude's id-less
    /// permission prompt can be matched by.</summary>
    [Test]
    [Arguments("PostToolUse")]
    [Arguments("PostToolUseFailure")]
    public async Task A_finished_tool_is_reported_to_the_steering_daemon(string eventName) {
        await using var daemon = FakeSteeringSocket.Replying(SocketPath, 200, "{}");

        var exit = await RunAsync(HostedAgent.Terminal, eventName, extraFields: $$""","tool_use_id":"toolu_01X","agent_id":"{{Sub}}" """);

        await Assert.That(exit).IsEqualTo(0);

        var (path, body) = daemon.Requests.Single();
        var sent         = JsonNode.Parse(body)!;
        await Assert.That(path).IsEqualTo("/settled");
        await Assert.That(sent["session_id"]!.GetValue<string>()).IsEqualTo(Sid);
        await Assert.That(sent["cwd"]!.GetValue<string>()).IsEqualTo("/tmp");
        await Assert.That(sent["tool_use_id"]!.GetValue<string>()).IsEqualTo("toolu_01X");
        await Assert.That(sent["subagent_id"]!.GetValue<string>()).IsEqualTo(Sub);
        await Assert.That(sent["tool_name"]!.GetValue<string>()).IsEqualTo("Bash");
        await Assert.That(sent["tool_input"]!.ToJsonString()).IsEqualTo("""{"command":"ls"}""");
        await Assert.That(sent["sent_at"]!.GetValue<long>()).IsGreaterThan(0);
        await Assert.That(sent["agent_id"]).IsNull();
    }

    /// <summary>The notice is stamped with when its hook started, so a prompt raised while the hook ran is left to the
    /// call that raised it.</summary>
    [Test]
    public async Task A_finished_tool_is_stamped_with_when_its_hook_started() {
        await using var daemon = FakeSteeringSocket.Replying(SocketPath, 200, "{}");
        var time    = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
        var clock   = new HookClock(time);
        var started = time.GetUtcNow().ToUnixTimeMilliseconds();
        time.Advance(TimeSpan.FromMilliseconds(500));

        await RunAsync(HostedAgent.Terminal, "PostToolUse", clock, extraFields: ""","tool_use_id":"toolu_01X" """);

        var sent = JsonNode.Parse(daemon.Requests.Single().Body)!;
        await Assert.That(sent["sent_at"]!.GetValue<long>()).IsEqualTo(started);
    }

    /// <summary>A finished turn names no call, so it settles what the turn held, the session's own or one subagent's;
    /// a subagent's own Stop is not its parent's turn ending.</summary>
    [Test]
    public async Task A_finished_turn_is_reported_to_the_steering_daemon() {
        await using var daemon = FakeSteeringSocket.Replying(SocketPath, 200, "{}");

        await RunAsync(HostedAgent.Terminal, "Stop");
        await RunAsync(HostedAgent.Terminal, "SubagentStop", extraFields: $$""","agent_id":"{{Sub}}" """);
        await RunAsync(HostedAgent.Terminal, "Stop", extraFields: $$""","agent_id":"{{Sub}}" """);

        var sent = daemon.Requests.ToArray();
        await Assert.That(sent.Select(r => r.Path)).IsEquivalentTo(["/settled", "/settled"]);
        var (turn, subagent) = (JsonNode.Parse(sent[0].Body)!, JsonNode.Parse(sent[1].Body)!);
        await Assert.That(turn["session_id"]!.GetValue<string>()).IsEqualTo(Sid);
        await Assert.That(turn["tool_use_id"]).IsNull();
        await Assert.That(turn["subagent_id"]).IsNull();
        await Assert.That(turn["sent_at"]!.GetValue<long>()).IsGreaterThan(0);
        await Assert.That(subagent["tool_use_id"]).IsNull();
        await Assert.That(subagent["subagent_id"]!.GetValue<string>()).IsEqualTo(Sub);
    }

    /// <summary>A hosted session reports to the daemon hosting it, and a call with no id names nothing to settle.</summary>
    [Test]
    public async Task A_hosted_session_or_a_call_without_an_id_sends_nothing() {
        await using var daemon = FakeSteeringSocket.Replying(SocketPath, 200, "{}");

        await RunAsync(new HostedAgent("agent-1", IsRendered: false, DaemonBridge.None), "PostToolUse", extraFields: ""","tool_use_id":"toolu_01X" """);
        await RunAsync(new HostedAgent("agent-1", IsRendered: false, DaemonBridge.None), "Stop");
        await RunAsync(HostedAgent.Terminal, "PostToolUse");

        await Assert.That(daemon.Requests).IsEmpty();
    }

    [Test]
    public async Task A_wedged_daemon_holds_the_hook_no_longer_than_the_cap() {
        await using var daemon = FakeSteeringSocket.Silent(SocketPath);

        var watch = Stopwatch.StartNew();
        var run   = RunAsync(HostedAgent.Terminal, "PostToolUse", new HookClock(TimeProvider.System), ""","tool_use_id":"toolu_01X" """);

        await Assert.That(await run.WaitAsync(TimeSpan.FromSeconds(30))).IsEqualTo(0);
        await Assert.That(daemon.Requests.Count).IsEqualTo(1);
        // The cap's timer counts whole milliseconds, so it can fire a fraction of one before the stopwatch reads 1s.
        await Assert.That(watch.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(1) - TimeSpan.FromMilliseconds(20));
    }

    [Test]
    public async Task A_spent_budget_sends_nothing() {
        await using var daemon = FakeSteeringSocket.Replying(SocketPath, 200, "{}");

        var time = new FakeTimeProvider();
        var clock = new HookClock(time);
        time.Advance(TimeSpan.FromSeconds(5));

        await RunAsync(HostedAgent.Terminal, "PostToolUse", clock, ""","tool_use_id":"toolu_01X" """);

        await Assert.That(daemon.Requests).IsEmpty();
    }
}
