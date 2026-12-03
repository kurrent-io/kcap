using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Harness.Claude;
using Capacitor.Cli.Tests.Unit.Harness.Claude;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// A terminal session's permission prompt held open through its daemon's steering socket: what the hook prints for each
/// answer, and every way the prompt falls back to being recorded, with the dialog left to the terminal. The hook exits 0
/// in every case.
/// </summary>
[ExcludeOn(OS.Windows)] // steering isn't offered there
public class PermissionRequestSteeringTests : IDisposable {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }

    const string Name = "t";
    const string Sid  = "3f1c9a2b-4d5e-4f6a-8b7c-0d1e2f3a4b5c";

    const string Allowed = """{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}""";

    sealed class ServerPosts : HttpMessageHandler {
        public ConcurrentQueue<string> Paths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            Paths.Enqueue(request.RequestUri!.AbsolutePath);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    readonly ServerPosts _server = new();

    public void Dispose() => _server.Dispose();

    FakeSteeringSocket Daemon(FakeSteeringSocket.Answer answer) {
        Daemons.CreateDir(Name);

        return new(Daemons.Store.SteeringSocketPath(Name), answer);
    }

    FakeSteeringSocket Replying(int status, string body) {
        Daemons.CreateDir(Name);

        return FakeSteeringSocket.Replying(Daemons.Store.SteeringSocketPath(Name), status, body);
    }

    PermissionRequestCommand Command(HostedAgent? hosted = null) {
        var profiles = Resolutions.Of(new Profile { ServerUrl = "https://server.test", Daemon = new DaemonSettings { Name = Name } });
        var http     = new RecordingCapacitorHttpClient(_server);

        return new(Config.Root, profiles, hosted ?? HostedAgent.Terminal, http, TestWatchers.For(Config.Root, profiles, http), TimeProvider.System,
            new SteeringSocketClient(Daemons.Store, profiles));
    }

    // No transcript_path, so the watcher self-heal starts nothing.
    static async Task<(int Exit, string Stdout)> RunAsync(
            PermissionRequestCommand command, bool excluded = false, string tool = "Bash", string input = """{"command":"ls"}""") {
        var stdout = new StringWriter();
        var exit   = await command.Handle(
            $$"""{"hook_event_name":"PermissionRequest","session_id":"{{Sid}}","tool_name":"{{tool}}","tool_input":{{input}},"tool_use_id":"toolu_01X","cwd":"/repo"}""",
            selfHealWatcher: !excluded, stdout);

        return (exit, stdout.ToString());
    }

    /// <summary>The owner answered remotely: the hook prints the answer, which closes Claude's dialog, and records
    /// nothing, since the daemon raised the prompt itself. The answer is held back long enough for a client that
    /// closed its side after sending to show it, which the daemon would read as the terminal's deny.</summary>
    [Test]
    public async Task A_remote_answer_is_printed_and_not_recorded() {
        await using var daemon = Daemon(async (_, _, ct) => {
            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);

            return (200, $$"""{"taken":true,"output":{{Allowed}}}""");
        });

        var (exit, stdout) = await RunAsync(Command());

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEqualTo(Allowed);
        await Assert.That(_server.Paths).IsEmpty();
        await Assert.That(daemon.ClosedBeforeAnswer).IsFalse();

        var (path, body) = daemon.Requests.Single();
        var sent         = JsonNode.Parse(body)!;
        await Assert.That(path).IsEqualTo("/permission");
        await Assert.That(sent["session_id"]!.GetValue<string>()).IsEqualTo(Sid.Replace("-", ""));
        await Assert.That(sent["tool_name"]!.GetValue<string>()).IsEqualTo("Bash");
        await Assert.That(sent["tool_input"]!.ToJsonString()).IsEqualTo("""{"command":"ls"}""");
        await Assert.That(sent["tool_use_id"]!.GetValue<string>()).IsEqualTo("toolu_01X");
        await Assert.That(sent["cwd"]!.GetValue<string>()).IsEqualTo("/repo");
        await Assert.That(sent["agent_id"]).IsNull();
    }

    /// <summary>The terminal answered first, and the daemon withdrew the prompt: the hook prints nothing, which leaves
    /// Claude with the answer it already has.</summary>
    [Test]
    public async Task A_terminal_answer_prints_nothing() {
        await using var daemon = Replying(200, """{"taken":true}""");

        var (exit, stdout) = await RunAsync(Command());

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEmpty();
        await Assert.That(_server.Paths).IsEmpty();
    }

    /// <summary>The daemon hands the prompt back: it holds no such session or its server takes no remote answers, it is
    /// too old for the route, it failed, or its answer can't be read.</summary>
    [Test]
    [Arguments(200, """{"taken":false}""")]
    [Arguments(404, """{"error":"not_found"}""")]
    [Arguments(500, """{"error":"internal_error"}""")]
    [Arguments(200, "taken")]
    public async Task A_prompt_handed_back_is_recorded(int status, string reply) {
        await using var daemon = Replying(status, reply);

        var (exit, stdout) = await RunAsync(Command());

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEmpty();
        await Assert.That(daemon.Requests.Count).IsEqualTo(1);
        await Assert.That(_server.Paths).IsEquivalentTo(new[] { "/hooks/permission-record" });
    }

    [Test]
    public async Task A_wait_the_daemon_drops_is_recorded() {
        await using var daemon = Daemon((_, _, _) => Task.FromResult<(int, string)?>(null));

        var (exit, stdout) = await RunAsync(Command());

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEmpty();
        await Assert.That(daemon.Requests.Count).IsEqualTo(1);
        await Assert.That(_server.Paths).IsEquivalentTo(new[] { "/hooks/permission-record" });
    }

    [Test]
    public async Task Without_a_steering_socket_the_prompt_is_recorded() {
        var (exit, stdout) = await RunAsync(Command());

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEmpty();
        await Assert.That(_server.Paths).IsEquivalentTo(new[] { "/hooks/permission-record" });
    }

    /// <summary>A daemon that died with steering on leaves its socket file behind. A closed socket unlinks the file it
    /// bound, so the file is moved out from under it first.</summary>
    [Test]
    public async Task A_socket_nothing_listens_on_records_the_prompt() {
        Daemons.CreateDir(Name);
        var path = Daemons.Store.SteeringSocketPath(Name);

        using (var dead = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) {
            dead.Bind(new UnixDomainSocketEndPoint(path + ".bound"));
            File.Move(path + ".bound", path);
        }

        var (exit, stdout) = await RunAsync(Command());

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEmpty();
        await Assert.That(_server.Paths).IsEquivalentTo(new[] { "/hooks/permission-record" });
    }

    /// <summary>A hosted session's prompts belong to the daemon hosting it, and an excluded session's are never
    /// raised.</summary>
    [Test]
    public async Task Hosted_and_excluded_sessions_are_not_steered() {
        await using var daemon = Replying(200, $$"""{"taken":true,"output":{{Allowed}}}""");

        var hosted   = await RunAsync(Command(new HostedAgent("agent-1", IsRendered: false, DaemonBridge.None)));
        var excluded = await RunAsync(Command(), excluded: true);

        await Assert.That(daemon.Requests).IsEmpty();
        await Assert.That(hosted.Stdout).IsEmpty();
        await Assert.That(excluded.Stdout).IsEmpty();
        await Assert.That(_server.Paths.Count).IsEqualTo(2);
    }

    /// <summary>A question is answered only at the terminal: the hook records it and never asks the daemon to hold it, so
    /// the terminal's answer cannot reach the server as a deny.</summary>
    [Test]
    public async Task A_question_is_recorded_without_asking_the_daemon() {
        await using var daemon = Replying(200, $$"""{"taken":true,"output":{{Allowed}}}""");

        var (exit, stdout) = await RunAsync(Command(), tool: "AskUserQuestion",
            input: """{"questions":[{"question":"Which?","header":"Pick","options":[{"label":"A"},{"label":"B"}],"multiSelect":false}]}""");

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout).IsEmpty();
        await Assert.That(daemon.Requests).IsEmpty();
        await Assert.That(_server.Paths).IsEquivalentTo(new[] { "/hooks/permission-record" });
    }
}
