using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Reactive.Subjects;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Tests.Unit.Ide;

/// <summary>The host over a live loop: requests go in one line at a time and every message it writes is read back in order.</summary>
public partial class IdeHostTests {
    const string CliVersion = "9.8.7";
    const string MachineHere = "mach-here";
    const string ServerUrl = "https://kcap.example.com";
    // The host refuses a root that is not fully qualified, and on Windows that needs a drive.
    static readonly string App = OperatingSystem.IsWindows() ? @"C:\src\app" : "/src/app";
    static readonly string Lib = OperatingSystem.IsWindows() ? @"C:\src\lib" : "/src/lib";

    internal sealed class Requests : TextReader {
        readonly Channel<string> _lines = Channel.CreateUnbounded<string>();

        public void Send(string line) => _lines.Writer.TryWrite(line);

        public void End() => _lines.Writer.TryComplete();

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await _lines.Reader.WaitToReadAsync(cancellationToken) && _lines.Reader.TryRead(out var line) ? line : null;
    }

    internal sealed class Messages : TextWriter {
        readonly Channel<JsonObject> _messages = Channel.CreateUnbounded<JsonObject>();

        public override Encoding Encoding => Encoding.UTF8;

        /// <summary>Runs inside the loop's write, before the message can be read back.</summary>
        public Action<JsonObject>? OnWrite { get; set; }

        public override Task WriteAsync(string? value) {
            foreach (var line in value!.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
                var message = JsonNode.Parse(line)!.AsObject();
                OnWrite?.Invoke(message);
                _messages.Writer.TryWrite(message);
            }

            return Task.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<JsonObject> NextAsync(string step) => _messages.Reader.ReadAsync().AsTask().WithinDeadlineAsync(step);

        public bool AnyUnread => _messages.Reader.TryPeek(out _);
    }

    sealed class Host : IDisposable {
        readonly IdeRpcLoop _loop;
        readonly Task _run;

        /// <param name="origin">The origin remote of every git root the host resolves.</param>
        public Host(string? origin = null) {
            Ide = new IdeHost(
                Daemon, Lane, Sessions, Directory, WakeUps, Permissions, new RepoIdentityResolver(_ => origin),
                root => { OnResolveRoot?.Invoke(); return root; }, MachineHere, ServerUrl, () => Reconnect(), Time, CliVersion);
            _loop = new IdeRpcLoop(Input, Output);
            Messages = new AgentMessages(
                Lane.PendingInputSubject, Lane.HeldMessagesSubject, Lane.Status, Directory.SessionAgents, Ide.WatchedAccess, Established, Held);
            Ide.Messages = Messages.Changes;
            Ide.RemoteDaemons = RemoteAgents.Daemons;
            Ide.Attach(_loop);
            Launches = new LaunchHost(
                Ide, Daemon, Lane, Launch, Uploader, Directory, Sessions, () => { OnListRepositories?.Invoke(); return Task.FromResult(KnownRepositories); }, root => root,
                new RepoIdentityResolver(_ => origin), MachineHere, ServerUrl, (request, _) => ProbeResume(request), (id, _) => ReadSession(id), NextWork, Time,
                (request, _) => ProbeHandoff(request), Probes,
                (vendor, id) => new(Accounts.GetValueOrDefault((vendor, id)), null), path => Origins.GetValueOrDefault(path),
                new LocalCheckoutFinder(new RepoIdentityResolver(path => Origins.GetValueOrDefault(path)), path => path));
            Launches.Attach(_loop);
            Control = new AgentControlHost(Ide, Ops, Lane, RemoteAgents, Daemon.Status, (id, key, ct) => PressKey(id, key, ct), Held, Messages.Decided, Probes);
            Control.Attach(_loop);
            _run = _loop.RunAsync(CancellationToken.None);
        }

        public FakeDaemonClientService Daemon { get; } = new();
        public FakeServerLane Lane { get; } = new();
        public FakeHeldMessagesApi Held { get; } = new();
        /// <summary>The sessions whose join stands, every test session by default.</summary>
        public BehaviorSubject<IReadOnlySet<string>> Established { get; } = new(new HashSet<string> { "a1", "a2", "r1" });
        public AgentMessages Messages { get; }
        public FakeServerSessionsService Sessions { get; } = new();
        public FakeAgentDirectory Directory { get; } = new();
        public FakePermissionService Permissions { get; } = new();
        public BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>> WakeUps { get; } = new(FrozenDictionary<string, SessionWakeUps>.Empty);
        public FakeTimeProvider Time { get; } = new();
        public Requests Input { get; } = new();
        public Messages Output { get; } = new();
        public IdeHost Ide { get; }
        public LaunchHost Launches { get; }
        public AgentControlHost Control { get; }
        public ScriptedLocalControlOps Ops { get; } = new();
        /// <summary>What the coding tools on this machine list, by the directory asked about.</summary>
        public Func<string, ResolvedAccount?, IReadOnlyList<HostedAgentCommand>> ProbeCommands { get; set; } = (_, _) => [];
        public Dictionary<(HarnessId Vendor, string Id), ResolvedAccount> Accounts { get; } = [];
        HarnessCommandProbes Probes => field ??= new(
            new[] { HarnessId.Claude, HarnessId.Codex }.ToDictionary(
                harness => harness, HarnessCommandProbes.Probe (_) => (directory, account, _) => Task.FromResult(ProbeCommands(directory, account))),
            CancellationToken.None);
        public FakeRemoteAgents RemoteAgents { get; } = new();
        public ScriptedLaunchClient Launch { get; } = new();
        public ScriptedUploader Uploader { get; } = new();
        public string[] KnownRepositories { get; set; } = [];
        public Action? OnResolveRoot { get; set; }
        public Func<Task> Reconnect { get; set; } = () => Task.CompletedTask;
        public ScriptedNextWork NextWork { get; } = new();
        /// <summary>Presses a key in a local agent's terminal; null once written.</summary>
        public LocalKeyPress PressKey { get; set; } = (_, _, _) => Task.FromResult<string?>(null);
        public Dictionary<string, string> Origins { get; } = [];
        public Action? OnListRepositories { get; set; }
        public Func<HandoffProbeRequestDto, Task<HandoffProbeReplyDto?>> ProbeHandoff { get; set; } =
            _ => Task.FromResult<HandoffProbeReplyDto?>(null);
        public Func<string, Task<SessionRowFetch>> ReadSession { get; set; } =
            _ => Task.FromResult(new SessionRowFetch(ServerReadOutcome.Ok, null));
        public Func<ResumeProbeRequestDto, Task<ResumeProbeReplyDto?>> ProbeResume { get; set; } =
            _ => Task.FromResult<ResumeProbeReplyDto?>(new ResumeProbeReplyDto(null));

        /// <summary>Notifications read while waiting for something else, in the order they arrived.</summary>
        public List<JsonObject> Seen { get; } = [];

        public int LastId { get; private set; }

        public async Task<JsonObject> CallAsync(string method, JsonNode? parameters) {
            var id      = ++LastId;
            var request = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null) request["params"] = parameters.DeepClone();
            Input.Send(request.ToJsonString());

            return await UntilAsync(m => m["id"]?.GetValue<int>() == id, $"the reply to {method}");
        }

        public async Task<JsonObject> UntilAsync(Func<JsonObject, bool> wanted, string step) {
            while (true) {
                var message = await Output.NextAsync(step);
                if (wanted(message)) return message;

                Seen.Add(message);
            }
        }

        /// <summary>The <c>connection/changed</c> that follows the reply.</summary>
        public async Task<JsonObject> InitializeAsync() {
            await CallAsync("initialize", Fixture("initialize.request.json")["params"]);

            return await Output.NextAsync("connection/changed after initialize");
        }

        /// <summary>The subscription's snapshot.</summary>
        public Task<JsonObject> SubscribeAsync(string subscriptionId, params string[] roots) =>
            SubscribeToAsync("sessions", subscriptionId, Roots(roots));

        /// <summary>The snapshot of a subscription naming no git roots.</summary>
        public Task<JsonObject> SubscribeToEveryRootAsync(string subscriptionId) => SubscribeToAsync("sessions", subscriptionId, null);

        /// <summary>The agents subscription's snapshot.</summary>
        public Task<JsonObject> SubscribeAgentsAsync(string subscriptionId, params string[] roots) =>
            SubscribeToAsync("agents", subscriptionId, Roots(roots));

        /// <summary>The snapshot of an agents subscription naming no git roots.</summary>
        public Task<JsonObject> SubscribeAgentsToEveryRootAsync(string subscriptionId) => SubscribeToAsync("agents", subscriptionId, null);

        async Task<JsonObject> SubscribeToAsync(string stream, string subscriptionId, JsonArray? roots) {
            var parameters = new JsonObject { ["subscription_id"] = subscriptionId };
            if (roots is not null) parameters["git_roots"] = roots;
            var reply = await CallAsync($"{stream}/subscribe", parameters);
            await Assert.That(reply["result"]!.ToJsonString()).IsEqualTo("{}");

            return await UntilAsync(m => Method(m) == $"{stream}/snapshot" && Subscription(m) == subscriptionId, $"the {stream} snapshot of {subscriptionId}");
        }

        /// <summary>Everything the host queued before this call, written: a scope announcement goes through the same
        /// queue, after it.</summary>
        public async Task<List<JsonObject>> SettleAsync() {
            await CallAsync("sessions/set_scope", new JsonObject { ["scope"] = Sessions.Scope == RailScope.Team ? "team" : "mine" });
            await UntilAsync(m => Method(m) == "sessions/scope_changed", "the scope announcement");
            List<JsonObject> seen = [.. Seen];
            Seen.Clear();

            return seen;
        }

        public Task EndAsync() {
            Input.End();

            return _run.WithinDeadlineAsync("the loop to end");
        }

        public void Dispose() {
            Input.End();
            Launches.Dispose();
            RemoteAgents.Dispose();
            Ide.Dispose();
            Messages.Dispose();
            _loop.Dispose();
            Directory.Dispose();
            Sessions.Dispose();
            WakeUps.Dispose();
            Permissions.Dispose();
        }
    }

    static JsonObject Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-fixtures", "ide-protocol", name)))!.AsObject();

    static JsonArray Roots(string[] roots) => new([.. roots.Select(JsonNode? (root) => JsonValue.Create(root))]);

    static string? Method(JsonObject message) => message["method"]?.GetValue<string>();

    static string? Subscription(JsonObject message) => message["params"]?["subscription_id"]?.GetValue<string>();

    static IEnumerable<JsonObject> Changes(IEnumerable<JsonObject> messages, string subscriptionId) =>
        messages.Where(m => Method(m) == "sessions/changed" && Subscription(m) == subscriptionId);

    static IEnumerable<JsonObject> AgentChanges(IEnumerable<JsonObject> messages, string subscriptionId) =>
        messages.Where(m => Method(m) == "agents/changed" && Subscription(m) == subscriptionId);

    static string[] Ids(JsonNode? rows) => [.. rows!.AsArray().Select(r => r!["id"]!.GetValue<string>()).Order()];

    static string[] Strings(JsonNode? values) => [.. values!.AsArray().Select(v => v!.GetValue<string>()).Order()];

    static AgentRow Row(string id, string repoPath, string? title = null) => new(
        Key: $"local:{id}", Origin: AgentOrigin.Local, Id: id, SessionId: id, Kind: "agent", Vendor: "claude", Status: "Running",
        CreatedAt: new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), RepoPath: repoPath, Title: title, Model: null,
        RequesterDisplay: null, WorktreePath: null, WorkLocation: null, BorrowedFrom: null, MachineBadge: null,
        RepoGroupKey: $"path:{repoPath}", RepoGroupLabel: Path.GetFileName(repoPath), CheckoutKey: repoPath, CheckoutLabel: "",
        KcapSessionId: id);

    static AgentRow ServerRow(string id, string repoGroupKey, string repoPath, string recordedOn) => Row(id, repoPath) with {
        Key = $"server:{id}", Origin = AgentOrigin.Server, Kind = "session", RepoGroupKey = repoGroupKey,
        Recording = new RepoSessionRecordingDto { MachineId = recordedOn },
    };

    /// <summary>The same envelope and the same <c>params</c> members as the fixture.</summary>
    static async Task ShapedLikeAsync(JsonObject message, string fixture) {
        var expected = Fixture(fixture);
        await Assert.That(message.Select(p => p.Key)).IsEquivalentTo(expected.Select(p => p.Key));
        await Assert.That(message["params"]!.AsObject().Select(p => p.Key)).IsEquivalentTo(expected["params"]!.AsObject().Select(p => p.Key));
    }

    [Test]
    public async Task Initialize_answers_version_and_capabilities() {
        using var host = new Host();

        var reply = await host.CallAsync("initialize", Fixture("initialize.request.json")["params"]);

        var expected = Fixture("initialize.result.json");
        expected["result"]!["cli_version"] = CliVersion;
        await Assert.That(JsonNode.DeepEquals(reply, expected)).IsTrue();
    }

    [Test]
    public async Task Initialize_reports_the_current_scope() {
        using var host = new Host();
        host.Sessions.Scope = RailScope.Team;

        var reply = await host.CallAsync("initialize", Fixture("initialize.request.json")["params"]);

        await Assert.That(reply["result"]!["scope"]!.GetValue<string>()).IsEqualTo("team");
    }

    [Test]
    public async Task Initialize_with_another_protocol_version_is_refused() {
        using var host = new Host();
        var parameters = Fixture("initialize.request.json")["params"]!;
        parameters["protocol_version"] = 2;

        var reply = await host.CallAsync("initialize", parameters);

        var expected = Fixture("initialize.error.unsupported.json");
        expected["error"]!["data"]!["cli_version"] = CliVersion;
        await Assert.That(JsonNode.DeepEquals(reply, expected)).IsTrue();
    }

    [Test]
    public async Task A_method_before_initialize_is_refused_with_32002() {
        using var host = new Host();

        host.Input.Send(Fixture("sessions.subscribe.request.json").ToJsonString());
        var reply = await host.UntilAsync(m => m.ContainsKey("id"), "the reply to the subscribe");

        await Assert.That(JsonNode.DeepEquals(reply, Fixture("error.not_initialized.json"))).IsTrue();
        await Assert.That(host.Seen).IsEmpty();
    }

    [Test]
    public async Task Connection_state_follows_initialize() {
        using var host = new Host();
        host.Daemon.StatusSubject.OnNext(new(AttachState.Unreachable, "daemon_unreachable", null));

        var reply = await host.CallAsync("initialize", Fixture("initialize.request.json")["params"]);
        var next  = await host.Output.NextAsync("the message after the reply");

        await Assert.That(reply["result"]).IsNotNull();
        await Assert.That(host.Seen).IsEmpty();
        await Assert.That(Method(next)).IsEqualTo("connection/changed");
        await Assert.That(next["params"]!.ToJsonString()).IsEqualTo(
            """{"daemon":{"state":"unreachable","name":"daemon-a","detail":"daemon_unreachable"},"server":{"state":"dormant","url":"https://kcap.example.com:443"}}""");
    }

    [Test]
    public async Task Status_changes_after_initialize_are_announced() {
        using var host = new Host();
        host.Daemon.DaemonName = "dev-laptop";
        await host.InitializeAsync();

        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, null));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Retrying, "connection refused"));
        var seen = await host.SettleAsync();

        var announced = seen.Where(m => Method(m) == "connection/changed").ToList();
        await Assert.That(announced.Count).IsEqualTo(2);
        await Assert.That(JsonNode.DeepEquals(announced[^1], Fixture("connection.changed.json"))).IsTrue();
    }

    [Test]
    public async Task The_signed_in_user_is_named_only_while_connected() {
        using var host = new Host();
        await host.InitializeAsync();

        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Subject: "user_01J8Z3VQ4M8R2T6W9Y3B5D7F"));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Retrying, "reconnecting", Subject: "user_01J8Z3VQ4M8R2T6W9Y3B5D7F"));
        var seen = await host.SettleAsync();

        var servers = seen.Where(m => Method(m) == "connection/changed").Select(m => m["params"]!["server"]!).ToList();
        await Assert.That(servers.Count).IsEqualTo(2);
        await Assert.That(servers[0]["user_id"]!.GetValue<string>()).IsEqualTo("user_01J8Z3VQ4M8R2T6W9Y3B5D7F");
        await Assert.That(servers[1].AsObject().ContainsKey("user_id")).IsFalse();
    }

    [Test]
    public async Task Subscribe_sends_a_snapshot_of_the_projects_rows_only() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("a2", Path.Combine(App, "src")), Row("l1", Lib)]);
        await host.InitializeAsync();

        var snapshot = await host.SubscribeAsync("sub-1", App);

        await ShapedLikeAsync(snapshot, "sessions.snapshot.json");
        await Assert.That(Ids(snapshot["params"]!["rows"])).IsEquivalentTo(["a1", "a2"]);
    }

    /// <summary>A row the server has not listed names its owner, and only the viewer's ids say whether that is the viewer.</summary>
    [Test]
    public async Task A_row_is_sent_again_when_the_viewers_ids_say_it_is_theirs() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { OwnerUserId = "github:5" });
        await host.InitializeAsync();
        var snapshot = await host.SubscribeAsync("sub-1", App);

        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string> { "user_01J8Z3VQ4M8R2T6W9Y3B5D7F", "github:5" });
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var upserts = Changes(await host.SettleAsync(), "sub-1").SelectMany(c => c["params"]!["upserts"]!.AsArray()).ToList();

        await Assert.That(snapshot["params"]!["rows"]![0]!.AsObject().ContainsKey("owner_is_viewer")).IsFalse();
        await Assert.That(upserts.Count).IsEqualTo(1);
        await Assert.That(upserts[0]!["owner_is_viewer"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task A_row_of_another_repository_is_never_sent() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        host.Directory.Rows.AddOrUpdate(Row("l1", Lib));
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var seen = await host.SettleAsync();

        await Assert.That(seen.Where(m => Method(m) == "sessions/changed")).IsEmpty();
    }

    /// <summary>The session recorded here under another repository name is the control: it shares the path and the key.</summary>
    [Test]
    public async Task A_foreign_session_at_the_same_path_on_another_machine_is_not_sent() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([
            ServerRow("there", "repo:acme/other", App, recordedOn: "mach-there"),
            ServerRow("here", "repo:acme/other", App, recordedOn: MachineHere),
        ]);
        await host.InitializeAsync();

        var snapshot = await host.SubscribeAsync("sub-1", App);

        await Assert.That(Ids(snapshot["params"]!["rows"])).IsEquivalentTo(["here"]);
    }

    [Test]
    public async Task An_updated_row_arrives_as_an_upsert_and_a_removed_one_as_a_remove() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("a2", App)]);
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        host.Directory.Rows.AddOrUpdate(Row("a1", App, title: "Renamed"));
        host.Directory.Rows.RemoveKey("local:a2");
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var changed = Changes(await host.SettleAsync(), "sub-1").Single();

        await ShapedLikeAsync(changed, "sessions.changed.json");
        await Assert.That(Ids(changed["params"]!["upserts"])).IsEquivalentTo(["a1"]);
        await Assert.That(changed["params"]!["upserts"]![0]!["title"]!.GetValue<string>()).IsEqualTo("Renamed");
        await Assert.That(Strings(changed["params"]!["removes"])).IsEquivalentTo(["a2"]);
    }

    /// A session that moves lane, as a finished agent's row gives way to the server's, is the same row to the client.
    [Test]
    public async Task A_session_that_changes_lane_keeps_its_id() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        host.Directory.Rows.RemoveKey("local:a1");
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Key = "server:a1", Origin = AgentOrigin.Server, Status = "Completed" });
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var changed = Changes(await host.SettleAsync(), "sub-1").Single();

        await Assert.That(Ids(changed["params"]!["upserts"])).IsEquivalentTo(["a1"]);
        await Assert.That(changed["params"]!["upserts"]![0]!["origin"]!.GetValue<string>()).IsEqualTo("server");
        await Assert.That(changed["params"]!["removes"]!.AsArray().Count).IsEqualTo(0);
    }

    /// Two agents can claim one session: a resumed one beside the failed agent it replaced, or a twin the merge could not
    /// prove. The client gets one row: a live agent over an ended one, then this machine's over another's.
    [Test]
    [Arguments("Failed", "Running", AgentOrigin.Local, AgentOrigin.Local, "after")]
    [Arguments("Running", "Running", AgentOrigin.Remote, AgentOrigin.Local, "after")]
    [Arguments("Running", "Completed", AgentOrigin.Local, AgentOrigin.Local, "before")]
    public async Task Rows_that_claim_one_session_show_once(string firstStatus, string secondStatus, AgentOrigin firstOrigin, AgentOrigin secondOrigin, string shown) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([
            Row("before", App) with { KcapSessionId = "s1", Status = firstStatus, Origin = firstOrigin, Key = "first" },
            Row("after", App) with { KcapSessionId = "s1", Status = secondStatus, Origin = secondOrigin, Key = "second" },
        ]);
        await host.InitializeAsync();
        var snapshot = await host.SubscribeAsync("sub-1", App);

        var rows = snapshot["params"]!["rows"]!.AsArray();
        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0]!["agent_id"]!.GetValue<string>()).IsEqualTo(shown);
    }

    [Test]
    public async Task A_row_that_leaves_the_project_arrives_as_a_remove() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        host.Directory.Rows.AddOrUpdate(Row("a1", Lib));
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var changed = Changes(await host.SettleAsync(), "sub-1").Single();

        await Assert.That(changed["params"]!["upserts"]!.AsArray()).IsEmpty();
        await Assert.That(Strings(changed["params"]!["removes"])).IsEquivalentTo(["a1"]);
    }

    [Test]
    public async Task An_update_that_changes_nothing_on_the_wire_is_not_sent() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { CheckoutKey = "elsewhere" });
        host.Time.Advance(TimeSpan.FromMilliseconds(100));

        await Assert.That(Changes(await host.SettleAsync(), "sub-1")).IsEmpty();
    }

    [Test]
    public async Task Two_subscriptions_each_get_their_own_rows() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("l1", Lib)]);
        await host.InitializeAsync();

        var app = await host.SubscribeAsync("sub-app", App);
        var lib = await host.SubscribeAsync("sub-lib", Lib);
        host.Directory.Rows.AddOrUpdate([Row("a2", App), Row("l2", Lib)]);
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var seen = await host.SettleAsync();

        await Assert.That(Ids(app["params"]!["rows"])).IsEquivalentTo(["a1"]);
        await Assert.That(Ids(lib["params"]!["rows"])).IsEquivalentTo(["l1"]);
        await Assert.That(Ids(Changes(seen, "sub-app").Single()["params"]!["upserts"])).IsEquivalentTo(["a2"]);
        await Assert.That(Ids(Changes(seen, "sub-lib").Single()["params"]!["upserts"])).IsEquivalentTo(["l2"]);
    }

    [Test]
    public async Task Unsubscribe_stops_changes() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        var reply = await host.CallAsync("sessions/unsubscribe", Fixture("sessions.unsubscribe.request.json")["params"]);
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var seen = await host.SettleAsync();

        await Assert.That(reply["result"]!.ToJsonString()).IsEqualTo("{}");
        await Assert.That(seen.Where(m => Method(m) == "sessions/changed")).IsEmpty();
    }

    [Test]
    public async Task Unsubscribe_drops_a_batch_already_pending() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Time.Advance(TimeSpan.FromMilliseconds(50));
        await host.CallAsync("sessions/unsubscribe", new JsonObject { ["subscription_id"] = "sub-1" });
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var seen = await host.SettleAsync();

        await Assert.That(Changes(seen, "sub-1")).IsEmpty();
    }

    [Test]
    public async Task A_relative_git_root_is_refused() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        var reply = await host.CallAsync("sessions/subscribe", new JsonObject {
            ["subscription_id"] = "sub-1",
            ["git_roots"]       = new JsonArray(App, Path.Combine("src", "app")),
        });

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Seen.Where(m => Method(m) == "sessions/snapshot")).IsEmpty();
    }

    [Test]
    public async Task A_blank_git_root_is_ignored() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        var snapshot = await host.SubscribeAsync("sub-1", "", "  ", App);

        await Assert.That(Ids(snapshot["params"]!["rows"])).IsEquivalentTo(["a1"]);
    }

    [Test, RunOn(OS.Windows)]
    public async Task A_forward_slash_root_is_accepted_on_windows() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        var snapshot = await host.SubscribeAsync("sub-1", App.Replace('\\', '/'));

        await Assert.That(Ids(snapshot["params"]!["rows"])).IsEquivalentTo(["a1"]);
    }

    [Test]
    public async Task Unsubscribe_of_an_unknown_id_answers_an_empty_result() {
        using var host = new Host();
        await host.InitializeAsync();

        var reply = await host.CallAsync("sessions/unsubscribe", new JsonObject { ["subscription_id"] = "never" });

        await Assert.That(reply["result"]!.ToJsonString()).IsEqualTo("{}");
    }

    [Test]
    public async Task Changes_within_100_ms_arrive_as_one_message() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Time.Advance(TimeSpan.FromMilliseconds(50));
        var early = await host.SettleAsync();
        host.Directory.Rows.AddOrUpdate(Row("a2", App));
        host.Time.Advance(TimeSpan.FromMilliseconds(50));
        var changed = Changes(await host.SettleAsync(), "sub-1").Single();

        await Assert.That(Changes(early, "sub-1")).IsEmpty();
        await Assert.That(Ids(changed["params"]!["upserts"])).IsEquivalentTo(["a1", "a2"]);
    }

    [Test]
    public async Task Local_rows_are_listed_while_the_server_is_signed_out() {
        using var host = new Host();
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.SignedOut, "signed out"));
        host.Directory.Rows.AddOrUpdate(Row("a1", App));

        var connection = await host.InitializeAsync();
        var snapshot   = await host.SubscribeAsync("sub-1", App);

        await Assert.That(connection["params"]!["server"]!["state"]!.GetValue<string>()).IsEqualTo("signed_out");
        await Assert.That(Ids(snapshot["params"]!["rows"])).IsEquivalentTo(["a1"]);
        await Assert.That(snapshot["params"]!["rows"]![0]!["origin"]!.GetValue<string>()).IsEqualTo("local");
    }

    [Test]
    public async Task Subscribe_with_no_git_roots_sends_an_empty_snapshot() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();

        var snapshot = await host.SubscribeAsync("sub-1");

        await Assert.That(snapshot["params"]!["rows"]!.AsArray()).IsEmpty();
    }

    [Test]
    public async Task Subscribe_naming_no_git_roots_sends_every_root() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("l1", Lib)]);
        await host.InitializeAsync();

        var snapshot = await host.SubscribeToEveryRootAsync("sub-1");
        host.Directory.Rows.AddOrUpdate(Row("l2", Lib));
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var changed = Changes(await host.SettleAsync(), "sub-1").Single();

        await Assert.That(Ids(snapshot["params"]!["rows"])).IsEquivalentTo(["a1", "l1"]);
        await Assert.That(Ids(changed["params"]!["upserts"])).IsEquivalentTo(["l2"]);
    }

    [Test]
    public async Task Subscribing_again_under_the_same_id_replaces_the_subscription() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("l1", Lib)]);
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);

        var again = await host.SubscribeAsync("sub-1", Lib);
        host.Directory.Rows.AddOrUpdate([Row("a2", App), Row("l2", Lib)]);
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var changed = Changes(await host.SettleAsync(), "sub-1").Single();

        await Assert.That(Ids(again["params"]!["rows"])).IsEquivalentTo(["l1"]);
        await Assert.That(Ids(changed["params"]!["upserts"])).IsEquivalentTo(["l2"]);
    }

    [Test]
    [Arguments(null)]
    [Arguments("""{"git_roots":["/src/app"]}""")]
    [Arguments("""{"subscription_id":1,"git_roots":[]}""")]
    [Arguments("""{"subscription_id":"sub-1","git_roots":"/src/app"}""")]
    [Arguments("""{"subscription_id":"sub-1","git_roots":[null]}""")]
    [Arguments("""{"subscription_id":"sub-1","git_roots":[1]}""")]
    public async Task Subscribe_with_missing_or_wrong_params_answers_32602(string? parameters) {
        using var host = new Host();
        await host.InitializeAsync();

        var reply = await host.CallAsync("sessions/subscribe", parameters is null ? null : JsonNode.Parse(parameters));

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
    }

    [Test]
    public async Task Set_scope_sets_the_service_scope_and_announces_it() {
        using var host = new Host();
        await host.InitializeAsync();

        var reply = await host.CallAsync("sessions/set_scope", Fixture("sessions.set_scope.request.json")["params"]);
        var next  = await host.Output.NextAsync("the scope announcement");

        await Assert.That(reply["result"]!.ToJsonString()).IsEqualTo("{}");
        await Assert.That(host.Sessions.Scope).IsEqualTo(RailScope.Team);
        await Assert.That(JsonNode.DeepEquals(next, Fixture("sessions.scope_changed.json"))).IsTrue();
    }

    [Test]
    public async Task Set_scope_with_an_unknown_scope_answers_32602() {
        using var host = new Host();
        await host.InitializeAsync();

        var reply = await host.CallAsync("sessions/set_scope", new JsonObject { ["scope"] = "everyone" });

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Sessions.Scope).IsEqualTo(RailScope.Mine);
    }

    /// <summary>One row lands while the subscription's roots are resolved, another while its reply is being written:
    /// each must reach the client in the snapshot or in a later change.</summary>
    [Test]
    public async Task A_row_added_while_subscribing_is_not_lost() {
        using var host = new Host();
        await host.InitializeAsync();
        host.OnResolveRoot = () => host.Directory.Rows.AddOrUpdate(Row("during-resolve", App));
        var subscribeId = host.LastId + 1;
        host.Output.OnWrite = m => {
            if (m["id"]?.GetValue<int>() == subscribeId) host.Directory.Rows.AddOrUpdate(Row("during-reply", App));
        };

        var snapshot = await host.SubscribeAsync("sub-1", App);
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var seen = await host.SettleAsync();

        string[] sent = [
            .. Ids(snapshot["params"]!["rows"]),
            .. Changes(seen, "sub-1").SelectMany(m => Ids(m["params"]!["upserts"])),
        ];
        await Assert.That(sent).Contains("during-resolve");
        await Assert.That(sent).Contains("during-reply");
    }

    [Test]
    [Arguments(null)]
    [Arguments("{}")]
    public async Task Retry_answers_then_asks_the_host_to_reconnect(string? parameters) {
        using var host = new Host();
        await host.InitializeAsync();
        var order = new ConcurrentQueue<string>();
        var retryId = host.LastId + 1;
        host.Output.OnWrite = m => {
            if (m["id"]?.GetValue<int>() == retryId) order.Enqueue("reply");
        };
        host.Reconnect = () => {
            order.Enqueue("reconnect");
            return Task.CompletedTask;
        };

        var reply = await host.CallAsync("connection/retry", parameters is null ? null : JsonNode.Parse(parameters));
        // The follow-up runs before the next request is read, so this reply means it has run.
        await host.CallAsync("sessions/unsubscribe", new JsonObject { ["subscription_id"] = "never" });

        await Assert.That(reply["result"]!.ToJsonString()).IsEqualTo("{}");
        await Assert.That(order).IsEquivalentTo(["reply", "reconnect"], CollectionOrdering.Matching);
        await Assert.That(host.Seen.Where(m => Method(m) == "connection/changed")).IsEmpty();
    }

    [Test]
    public async Task Retry_before_initialize_is_refused_with_32002() {
        using var host = new Host();
        var calls = 0;
        host.Reconnect = () => {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        };

        var reply = await host.CallAsync("connection/retry", null);
        await host.CallAsync("sessions/unsubscribe", new JsonObject { ["subscription_id"] = "never" });

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.NotInitialized);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task A_failing_reconnect_does_not_end_the_loop() {
        using var host = new Host();
        await host.InitializeAsync();
        var calls = 0;
        host.Reconnect = () => {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("reconnect failed");
        };

        var retry = await host.CallAsync("connection/retry", null);
        var next  = await host.CallAsync("sessions/unsubscribe", new JsonObject { ["subscription_id"] = "never" });

        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(retry["result"]!.ToJsonString()).IsEqualTo("{}");
        await Assert.That(next["result"]!.ToJsonString()).IsEqualTo("{}");
    }

    [Test]
    public async Task Dispose_stops_all_notifications() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.SubscribeAsync("sub-1", App);
        host.Directory.Rows.AddOrUpdate(Row("a1", App));

        host.Launches.Dispose();
        host.Ide.Dispose();
        host.Messages.Dispose();
        host.Directory.Rows.AddOrUpdate(Row("a2", App));
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, null));
        host.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected));
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        await host.CallAsync("sessions/unsubscribe", new JsonObject { ["subscription_id"] = "never" });
        await host.EndAsync();

        await Assert.That(host.Seen).IsEmpty();
        await Assert.That(host.Output.AnyUnread).IsFalse();
        await Assert.That(host.Daemon.StatusSubject.HasObservers).IsFalse();
        await Assert.That(host.Lane.StatusSubject.HasObservers).IsFalse();
    }

    [Test]
    public async Task Agents_subscribe_sends_a_snapshot_of_the_projects_agents_only() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([
            Row("a1", App), Row("l1", Lib), ServerRow("s1", $"path:{App}", App, recordedOn: MachineHere),
            Row("p1", App) with { Key = "pending:p1", Origin = AgentOrigin.Pending, Status = "Starting", KcapSessionId = null },
        ]);
        await host.InitializeAsync();

        var snapshot = await host.SubscribeAgentsAsync("agents-1", App);

        await ShapedLikeAsync(snapshot, "agents.snapshot.json");
        await Assert.That(Ids(snapshot["params"]!["agents"])).IsEquivalentTo(["a1", "p1"]);
    }

    [Test]
    public async Task Agents_subscribe_naming_no_git_roots_sends_every_projects_agents() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("l1", Lib)]);
        await host.InitializeAsync();

        var snapshot = await host.SubscribeAgentsToEveryRootAsync("agents-1");

        await Assert.That(Ids(snapshot["params"]!["agents"])).IsEquivalentTo(["a1", "l1"]);
    }

    /// <summary>A local agent runs on the viewer's own daemon; a remote one carries what the server grants. A remote agent's
    /// checkout is on another machine, so it matches the project by its repository alone.</summary>
    [Test]
    public async Task An_agent_carries_its_attention_and_the_viewers_rights() {
        using var host = new Host("git@github.com:acme/app.git");
        var dialog = new TerminalDialogDto("Trust this MCP server?", "", ["Yes", "No"], 0, "");
        host.Directory.Rows.AddOrUpdate([
            Row("a1", App) with { AwaitingInput = false },
            Row("r1", App) with {
                Key = "remote:r1", Origin = AgentOrigin.Remote, RepoGroupKey = "repo:acme/app", TerminalDialog = dialog, DaemonName = "build-box",
                ViewerRights = new AgentViewerRightsDto { Reaches = true, AnswerQuestions = true },
            },
            Row("r2", App) with { Key = "remote:r2", Origin = AgentOrigin.Remote, RepoGroupKey = "repo:acme/app", DaemonName = "build-box" },
        ]);
        await host.InitializeAsync();

        var agents = (await host.SubscribeAgentsAsync("agents-1", App))["params"]!["agents"]!.AsArray()
            .ToDictionary(a => a!["id"]!.GetValue<string>(), a => a!.AsObject());

        await Assert.That(agents["a1"]["attention"]!.GetValue<string>()).IsEqualTo("working");
        await Assert.That(agents["a1"]["daemon_name"]!.GetValue<string>()).IsEqualTo("daemon-a");
        await Assert.That(agents["a1"]["viewer_rights"]!.AsObject().All(p => p.Value!.GetValue<bool>())).IsTrue();
        await Assert.That(agents["r1"]["attention"]!.GetValue<string>()).IsEqualTo("needs_you");
        await Assert.That(agents["r1"]["terminal_dialog"]!["options"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(agents["r1"]["viewer_rights"]!["is_owner"]!.GetValue<bool>()).IsFalse();
        await Assert.That(agents["r1"]["viewer_rights"]!["answer_questions"]!.GetValue<bool>()).IsTrue();
        await Assert.That(agents["r2"].ContainsKey("viewer_rights")).IsFalse();
    }

    /// <summary>Until the twin is proven the directory lists one agent on both lanes.</summary>
    [Test]
    public async Task An_agent_on_both_lanes_is_one_entry_from_this_machine() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("a1", App) with { Key = "remote:a1", Origin = AgentOrigin.Remote }]);
        await host.InitializeAsync();

        var agents = (await host.SubscribeAgentsAsync("agents-1", App))["params"]!["agents"]!.AsArray();

        await Assert.That(agents.Count).IsEqualTo(1);
        await Assert.That(agents[0]!["origin"]!.GetValue<string>()).IsEqualTo("local");
    }

    /// <summary>The daemon spells a GUID id without dashes and the server with them.</summary>
    [Test]
    public async Task An_agent_whose_lanes_spell_its_id_differently_is_one_entry() {
        using var host = new Host("git@github.com:acme/app.git");
        var id = Guid.NewGuid();
        host.Directory.Rows.AddOrUpdate([
            Row(id.ToString("N"), App),
            Row(id.ToString("D"), App) with { Key = $"remote:{id:D}", Origin = AgentOrigin.Remote, RepoGroupKey = "repo:acme/app" },
        ]);
        await host.InitializeAsync();

        var agents = (await host.SubscribeAgentsAsync("agents-1", App))["params"]!["agents"]!.AsArray();

        await Assert.That(agents.Count).IsEqualTo(1);
        await Assert.That(agents[0]!["id"]!.GetValue<string>()).IsEqualTo(id.ToString("N"));
    }

    /// <summary>The same rule as a session's twin rows, so the two streams agree on the agent's status.</summary>
    [Test]
    public async Task A_live_claim_outranks_this_machines_ended_one() {
        using var host = new Host("git@github.com:acme/app.git");
        host.Directory.Rows.AddOrUpdate([
            Row("a1", App) with { Status = "Completed" },
            Row("a1", App) with { Key = "remote:a1", Origin = AgentOrigin.Remote, RepoGroupKey = "repo:acme/app" },
        ]);
        await host.InitializeAsync();

        var agents = (await host.SubscribeAgentsAsync("agents-1", App))["params"]!["agents"]!.AsArray();
        var sessions = (await host.SubscribeAsync("sub-1", App))["params"]!["rows"]!.AsArray();

        await Assert.That(agents.Count).IsEqualTo(1);
        await Assert.That(agents[0]!["origin"]!.GetValue<string>()).IsEqualTo("remote");
        await Assert.That(agents[0]!["status"]!.GetValue<string>()).IsEqualTo(sessions[0]!["status"]!.GetValue<string>());
    }

    [Test]
    public async Task An_agents_wake_ups_arrive_as_an_upsert() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        var snapshot = await host.SubscribeAgentsAsync("agents-1", App);
        var fireAt = new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.Zero);

        host.WakeUps.OnNext(new Dictionary<string, SessionWakeUps> {
            ["a1"] = new([new PendingWakeUp(Guid.NewGuid(), fireAt, "Check CI", Claimed: false)], fireAt.AddHours(-1)),
        });
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var seen = await host.SettleAsync();
        var upserts = AgentChanges(seen, "agents-1").SelectMany(c => c["params"]!["upserts"]!.AsArray()).ToList();

        await Assert.That(snapshot["params"]!["agents"]![0]!.AsObject().ContainsKey("wake_ups")).IsFalse();
        await Assert.That(upserts.Count).IsEqualTo(1);
        await Assert.That(upserts[0]!["wake_ups"]![0]!["prompt"]!.GetValue<string>()).IsEqualTo("Check CI");
        await Assert.That(seen.Where(m => Method(m) == "sessions/changed")).IsEmpty();
    }

    [Test]
    public async Task An_agents_question_arrives_as_an_upsert_and_asks_for_an_answer() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        await host.InitializeAsync();
        var snapshot = await host.SubscribeAgentsAsync("agents-1", App);

        host.Permissions.Add(PermissionEntries.Question(requestId: "q1", agentId: "a1"));
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var upsert = AgentChanges(await host.SettleAsync(), "agents-1").SelectMany(c => c["params"]!["upserts"]!.AsArray()).Single()!;
        var interrupt = upsert["interrupts"]![0]!;

        await Assert.That(snapshot["params"]!["agents"]![0]!.AsObject().ContainsKey("interrupts")).IsFalse();
        await Assert.That(upsert["attention"]!.GetValue<string>()).IsEqualTo("answer");
        await Assert.That(interrupt["id"]!.GetValue<string>()).IsEqualTo("q1");
        await Assert.That(interrupt["lane"]!.GetValue<string>()).IsEqualTo("local");
        await Assert.That(interrupt["kind"]!.GetValue<string>()).IsEqualTo("question");
        await Assert.That(interrupt["questions"]![0]!["options"]![1]!["label"]!.GetValue<string>()).IsEqualTo("B");
    }

    /// <summary>Each kind names what its answer takes: a tool permission its input, an ACP question or permission its
    /// options.</summary>
    [Test]
    public async Task Each_interrupt_kind_carries_what_its_answer_takes() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Permissions.Add(PermissionEntries.Entry(requestId: "p1", agentId: "a1", vendor: "codex"));
        host.Permissions.Add(PermissionEntries.AcpQuestion(requestId: "q1", isMultiSelect: true).OnAgent("a1"));
        host.Permissions.Add(PermissionEntries.AcpPermission(requestId: "o1").OnAgent("a1"));
        await host.InitializeAsync();

        var interrupts = (await host.SubscribeAgentsAsync("agents-1", App))["params"]!["agents"]![0]!["interrupts"]!.AsArray()
            .ToDictionary(i => i!["id"]!.GetValue<string>());

        await Assert.That(interrupts["p1"]!["kind"]!.GetValue<string>()).IsEqualTo("permission");
        await Assert.That(interrupts["p1"]!["tool_input"]!["command"]!.GetValue<string>()).IsEqualTo("ls");
        await Assert.That(interrupts["p1"]!["can_allow_always"]!.GetValue<bool>()).IsFalse();
        await Assert.That(interrupts["q1"]!["kind"]!.GetValue<string>()).IsEqualTo("acp_question");
        await Assert.That(interrupts["q1"]!["lane"]!.GetValue<string>()).IsEqualTo("server");
        await Assert.That(interrupts["q1"]!["multi_select"]!.GetValue<bool>()).IsTrue();
        await Assert.That(interrupts["q1"]!["options"]![0]!["option_id"]!.GetValue<string>()).IsEqualTo("a");
        await Assert.That(interrupts["o1"]!["kind"]!.GetValue<string>()).IsEqualTo("acp_permission");
        await Assert.That(interrupts["o1"]!["options"]![0]!["kind"]!.GetValue<string>()).IsEqualTo("allow_once");
    }

    [Test]
    [Arguments(PermissionResolveKind.Applied, "applied")]
    [Arguments(PermissionResolveKind.AlreadyDecided, "already_decided")]
    public async Task Allowing_a_permission_resolves_it_on_its_lane(PermissionResolveKind kind, string outcome) {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.Entry(requestId: "p1", agentId: "a1"));
        host.Permissions.Queue(kind);
        await host.InitializeAsync();

        var reply = await host.CallAsync("interrupts/answer", Answer("a1", "p1", "allow"));

        await Assert.That(reply["result"]!["outcome"]!.GetValue<string>()).IsEqualTo(outcome);
        await Assert.That(host.Permissions.Resolved).IsEquivalentTo([("p1", PermissionAnswer.Allow)]);
    }

    [Test]
    public async Task An_answer_that_fails_to_send_says_why() {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.Entry(requestId: "p1", agentId: "a1"));
        host.Permissions.Queue(PermissionResolveKind.TransportFailure, "daemon_down");
        await host.InitializeAsync();

        var error = (await host.CallAsync("interrupts/answer", Answer("a1", "p1", "deny")))["error"]!;

        await Assert.That(error["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.AnswerFailed);
        await Assert.That(error["data"]!["reason"]!.GetValue<string>()).IsEqualTo("daemon_down");
    }

    /// <summary>An interrupt is named by its agent too: the same id on another agent is not the one answered.</summary>
    [Test]
    public async Task An_interrupt_the_agent_is_not_waiting_on_is_not_found() {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.Entry(requestId: "p1", agentId: "a1"));
        await host.InitializeAsync();

        var error = (await host.CallAsync("interrupts/answer", Answer("a2", "p1", "allow")))["error"]!;

        await Assert.That(error["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InterruptNotFound);
        await Assert.That(host.Permissions.Resolved).IsEmpty();
    }

    [Test]
    [Arguments("allow")]
    [Arguments("allow_always")]
    [Arguments("choose")]
    public async Task An_action_a_question_does_not_take_is_refused(string action) {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.Question(requestId: "q1", agentId: "a1"));
        await host.InitializeAsync();

        var error = (await host.CallAsync("interrupts/answer", Answer("a1", "q1", action)))["error"]!;

        await Assert.That(error["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Permissions.Resolved).IsEmpty();
    }

    [Test]
    public async Task Allow_always_is_refused_where_the_permission_does_not_offer_it() {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.Entry(requestId: "p1", agentId: "a1", vendor: "codex"));
        await host.InitializeAsync();

        var error = (await host.CallAsync("interrupts/answer", Answer("a1", "p1", "allow_always")))["error"]!;

        await Assert.That(error["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
    }

    [Test]
    public async Task A_question_is_answered_by_its_text_and_labels() {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.Question(requestId: "q1", agentId: "a1"));
        host.Permissions.Queue(PermissionResolveKind.Applied);
        await host.InitializeAsync();
        var parameters = Answer("a1", "q1", "answer");
        parameters["answers"] = new JsonArray(new JsonObject { ["question"] = "Pick", ["selected"] = new JsonArray("B") });

        await host.CallAsync("interrupts/answer", parameters);

        var (id, answers) = host.Permissions.Answered.Single();
        await Assert.That(id).IsEqualTo("q1");
        await Assert.That(answers.Single().SelectedLabels).IsEquivalentTo(["B"]);
    }

    [Test]
    public async Task An_acp_question_is_answered_by_option_ids_and_an_acp_permission_by_its_choice() {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.AcpQuestion(requestId: "q1").OnAgent("a1"));
        host.Permissions.Add(PermissionEntries.AcpPermission(requestId: "o1").OnAgent("a1"));
        host.Permissions.Queue(PermissionResolveKind.Applied);
        host.Permissions.Queue(PermissionResolveKind.Applied);
        await host.InitializeAsync();
        var answer = Answer("a1", "q1", "answer");
        answer["option_ids"] = new JsonArray("b");
        var choice = Answer("a1", "o1", "choose");
        choice["option_id"] = "allow";

        await host.CallAsync("interrupts/answer", answer);
        await host.CallAsync("interrupts/answer", choice);

        await Assert.That(host.Permissions.AcpAnswered.Single().Answer.SelectedOptionIds).IsEquivalentTo(["b"]);
        await Assert.That(host.Permissions.Picked).IsEquivalentTo([("o1", "allow")]);
    }

    [Test]
    public async Task An_acp_answer_the_question_does_not_take_is_refused_before_it_is_sent() {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.AcpQuestion(requestId: "q1").OnAgent("a1"));
        await host.InitializeAsync();
        var answer = Answer("a1", "q1", "answer");
        answer["option_ids"] = new JsonArray("a", "b");

        var error = (await host.CallAsync("interrupts/answer", answer))["error"]!;

        await Assert.That(error["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Permissions.AcpAnswered).IsEmpty();
    }

    [Test]
    public async Task An_offered_option_with_an_empty_id_can_be_chosen() {
        using var host = new Host();
        host.Permissions.Add(PermissionEntries.AcpPermission(requestId: "o1", options: [new() { OptionId = "", Label = "Allow" }]).OnAgent("a1"));
        host.Permissions.Queue(PermissionResolveKind.Applied);
        await host.InitializeAsync();
        var choice = Answer("a1", "o1", "choose");
        choice["option_id"] = "";

        var reply = await host.CallAsync("interrupts/answer", choice);

        await Assert.That(reply["result"]!["outcome"]!.GetValue<string>()).IsEqualTo("applied");
        await Assert.That(host.Permissions.Picked).IsEquivalentTo([("o1", "")]);
    }

    /// <summary>Only the live agents a subscription shows are worth joining on the server, and none once it ends.</summary>
    [Test]
    public async Task The_watched_agents_are_the_live_ones_a_subscription_shows() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("a2", App) with { Status = "Completed" }, Row("a3", "/src/other")]);
        IReadOnlySet<string> watched = new HashSet<string>();
        using var _ = host.Ide.WatchedAgents.Subscribe(set => Volatile.Write(ref watched, set));
        await host.InitializeAsync();

        await host.SubscribeAgentsAsync("agents-1", App);
        await BoundedWait.UntilAsync(() => Volatile.Read(ref watched).Count > 0, "the shown agents");
        await Assert.That(Volatile.Read(ref watched)).IsEquivalentTo(["a1"]);

        await host.CallAsync("agents/unsubscribe", new JsonObject { ["subscription_id"] = "agents-1" });
        await BoundedWait.UntilAsync(() => Volatile.Read(ref watched).Count == 0, "none once unsubscribed");
    }

    static JsonObject Answer(string agentId, string interruptId, string action) =>
        new() { ["agent_id"] = agentId, ["interrupt_id"] = interruptId, ["action"] = action };

    [Test]
    public async Task An_updated_agent_arrives_as_an_upsert_and_an_unchanged_one_not_at_all() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate([Row("a1", App), Row("a2", App), Row("a3", App)]);
        await host.InitializeAsync();
        await host.SubscribeAgentsAsync("agents-1", App);

        host.Directory.Rows.AddOrUpdate(Row("a1", App, title: "Renamed"));
        host.Directory.Rows.AddOrUpdate(Row("a3", App));
        host.Directory.Rows.RemoveKey("local:a2");
        host.Time.Advance(TimeSpan.FromMilliseconds(100));
        var changed = AgentChanges(await host.SettleAsync(), "agents-1").Single();

        await ShapedLikeAsync(changed, "agents.changed.json");
        await Assert.That(Ids(changed["params"]!["upserts"])).IsEquivalentTo(["a1"]);
        await Assert.That(Strings(changed["params"]!["removes"])).IsEquivalentTo(["a2"]);
    }

    [Test]
    public async Task An_ended_agents_subscription_hears_nothing_more() {
        using var host = new Host();
        await host.InitializeAsync();
        await host.SubscribeAgentsAsync("agents-1", App);

        var reply = await host.CallAsync("agents/unsubscribe", new JsonObject { ["subscription_id"] = "agents-1" });
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        var seen = await host.SettleAsync();

        await Assert.That(reply["result"]).IsNotNull();
        await Assert.That(AgentChanges(seen, "agents-1")).IsEmpty();
    }
}
