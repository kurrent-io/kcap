using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Harness.MistralVibe;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Harness.MistralVibe;

/// <summary>The subagents of a Vibe session a daemon hosts, whose parent no watcher follows.</summary>
public sealed class MistralVibeSubagentFollowerTests : IDisposable {
    const string Parent  = "43556837-5370-f44a-5a5d-c290406ac0da";
    const string Session = "435568375370f44a5a5dc290406ac0da";
    const string AgentId = "abc1";

    [TempDir]        public required TempDir        Tmp    { get; init; }
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly WireMockServer            _server  = WireMockServer.Start();
    readonly FakeTimeProvider          _time    = new(DateTimeOffset.UtcNow);
    readonly List<WatcherSpawnRequest> _spawned = [];
    readonly List<string>              _log     = [];

    public void Dispose() => _server.Stop();

    void Serve(int startStatus = 200, int? serverHolds = null, int transcriptStatus = 200) {
        _server.ResetMappings();
        _server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).RespondWith(serverHolds is { } line
            ? Response.Create().WithStatusCode(200).WithBody($$"""{"last_line_number":{{line}}}""")
            : Response.Create().WithStatusCode(404));
        _server.Given(Request.Create().WithPath("/hooks/subagent-start").UsingPost()).AtPriority(1).RespondWith(Response.Create().WithStatusCode(startStatus));
        _server.Given(Request.Create().WithPath("/hooks/transcript").UsingPost()).AtPriority(1).RespondWith(Response.Create().WithStatusCode(transcriptStatus));
        _server.Given(Request.Create().WithPath("/hooks/*").UsingPost()).AtPriority(2).RespondWith(Response.Create().WithStatusCode(200));
    }

    MistralVibeSubagentFollower Follower(int startStatus = 200, int? serverHolds = null) {
        Serve(startStatus, serverHolds);

        var profiles = Resolutions.At(_server.Url!, Config.Root);
        var http     = new FixedCapacitorHttpClient();

        return new(Config.Root, profiles, http, TestWatchers.For(Config.Root, profiles, http, new FakeWatcherSpawner(request => {
            _spawned.Add(request);

            return Task.CompletedTask;
        })), _time, Tmp.PathTo(Parent), model: "devstral", _log.Add);
    }

    static string Message(string id, string text) =>
        $$"""{"type":"projection_delta","payload":{"delta":[{"op":"append_entry","entry":{"id":"{{id}}","type":"message","role":"assistant","content":"{{text}}","generationStatus":"completed"} }]} }""";

    static string Spawn(string type) =>
        $$"""{"type":"projection_delta","payload":{"delta":[{"op":"append_entry","entry":{"id":"effect-1","type":"effect","generationStatus":"completed","detail":{"toolName":"agents.spawn","childSessionId":"child-{{AgentId}}","input":{"agent":"{{type}}"} },"state":{"status":"completed"} } }]} }""";

    void Parented(params string[] lines) => Tmp.CreateFile($"{Parent}/journal/1.jsonl", lines);

    void Child(string status, params string[] lines) {
        Tmp.CreateFile($"child-{AgentId}/journal/1.jsonl", lines);
        Tmp.CreateFile($"child-{AgentId}/listing-summary.json",
            $$"""{"entry":{"session":{"status":{"type":"{{status}}"} },"identity":{"kind":"subagent","root_session_id":"{{Parent}}","parent_session_id":"{{Parent}}"} } }""");
    }

    static void NeedsFileModes() =>
        Skip.Unless(!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess, "needs POSIX permissions and an unprivileged user");

    async Task RunAsync(MistralVibeSubagentFollower follower, int seconds) {
        for (var i = 0; i < seconds; i++) {
            await follower.TickAsync(CancellationToken.None);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    JsonNode[] Posted(string hook) =>
        [.. _server.LogEntries.Where(e => e.RequestMessage.Path == $"/hooks/{hook}").Select(e => JsonNode.Parse(e.RequestMessage.Body!)!)];

    string[] LinesSent() => [.. Posted("transcript").SelectMany(b => b["lines"]!.AsArray()).Select(l => l!.ToString())];

    [Test]
    public async Task A_subagent_is_registered_under_the_session_and_gets_a_watcher() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));

        await RunAsync(Follower(), seconds: 10);

        var start = Posted("subagent-start").Single();
        await Assert.That((string?)start["session_id"]).IsEqualTo(Session);
        await Assert.That((string?)start["agent_id"]).IsEqualTo(AgentId);
        await Assert.That((string?)start["agent_type"]).IsEqualTo("explore");

        var watcher = _spawned[0];
        await Assert.That((watcher.Key, watcher.AgentId, watcher.SessionIdOverride, watcher.Vendor)).IsEqualTo(($"{Session}-{AgentId}", AgentId, Session, "mistral-vibe"));
        await Assert.That(File.ReadAllText(watcher.TranscriptPath)).Contains("looking");
        await Assert.That(watcher.ParentPid).IsEqualTo(Environment.ProcessId);
        await Assert.That(Posted("subagent-stop")).IsEmpty();
    }

    /// <summary>The session's own recorder is its ACP stream, so a second one here would store the session twice.</summary>
    [Test]
    public async Task The_session_itself_gets_no_watcher_and_no_post() {
        Parented(Message("m1", "hello"));

        var follower = Follower();
        await RunAsync(follower, seconds: 10);
        await follower.FinishAllAsync();

        await Assert.That(_spawned).IsEmpty();
        await Assert.That(_server.LogEntries).IsEmpty();
    }

    [Test]
    public async Task A_refused_registration_is_tried_again_and_starts_no_watcher_before_it_holds() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower(startStatus: 400);

        await RunAsync(follower, seconds: 3);
        await Assert.That(_spawned).IsEmpty();

        Serve();
        await RunAsync(follower, seconds: 10);
        await Assert.That(_spawned).IsNotEmpty();
    }

    /// <summary>Starting a watcher can fail without an error, and one can die, with nothing new in the store to say so.</summary>
    [Test]
    public async Task A_subagent_left_without_a_watcher_gets_another() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower();

        await RunAsync(follower, seconds: 1);
        _spawned.Clear();
        await RunAsync(follower, seconds: 30);

        await Assert.That(_spawned).IsNotEmpty();
    }

    /// <summary>A hosted session can stay open for days, and a finished subagent must not look busy all that time.</summary>
    [Test]
    public async Task A_subagent_that_went_idle_is_finished_while_the_session_goes_on() {
        Parented(Spawn("explore"));
        Child("idle", Message("c1", "done"));
        var follower = Follower();

        await RunAsync(follower, seconds: 10);
        await Assert.That(Posted("subagent-stop")).IsEmpty();

        await RunAsync(follower, seconds: 60);
        await Assert.That(Posted("subagent-stop").Length).IsEqualTo(1);
        await Assert.That(LinesSent().Count(l => l.Contains("done"))).IsEqualTo(1);
    }

    /// <summary>A finished subagent is never looked at again, so one whose last lines were not taken must not count as one.</summary>
    [Test]
    public async Task A_subagent_whose_lines_were_not_taken_has_them_sent_again() {
        Parented(Spawn("explore"));
        Child("idle", Message("c1", "done"));
        var follower = Follower();
        Serve(transcriptStatus: 400);
        await RunAsync(follower, seconds: 60);
        await Assert.That(LinesSent()).IsNotEmpty();

        Serve();
        _server.ResetLogEntries();
        await RunAsync(follower, seconds: 60);

        await Assert.That(LinesSent().Count(l => l.Contains("done"))).IsEqualTo(1);
    }

    /// <summary>The copy gains nothing while another recorder holds it. One that lets go just before the drain leaves the
    /// drain nothing to fail on, and the newest entries unsent.</summary>
    [Test]
    public async Task A_subagent_whose_copy_was_held_by_another_writer_is_finished_later() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower();
        await RunAsync(follower, seconds: 5);

        Child("idle", Message("c1", "looking"), Message("c2", "last words"));
        await using var held = new FileStream(_spawned[0].TranscriptPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).AtPriority(-1).RespondWith(Response.Create().WithCallback(_ => {
            held.Dispose();

            return new WireMock.ResponseMessage { StatusCode = 404 };
        }));
        await RunAsync(follower, seconds: 90);

        await Assert.That(LinesSent().Any(l => l.Contains("last words"))).IsTrue();
    }

    /// <summary>A store that becomes readable again looks no different from outside, so a finish that missed part of it
    /// would never be looked at again.</summary>
    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_subagent_whose_store_could_not_be_read_is_finished_later() {
        NeedsFileModes();
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower();
        await RunAsync(follower, seconds: 5);

        Child("idle", Message("c1", "looking"), Message("c2", "last words"));
        var journal = Tmp.PathTo($"child-{AgentId}/journal/1.jsonl");
        File.SetUnixFileMode(journal, UnixFileMode.None);
        await RunAsync(follower, seconds: 60);

        File.SetUnixFileMode(journal, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await RunAsync(follower, seconds: 60);

        await Assert.That(LinesSent().Any(l => l.Contains("last words"))).IsTrue();
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task A_session_that_cannot_be_read_for_a_while_does_not_end_the_follower() {
        NeedsFileModes();
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower();
        var journal  = Tmp.PathTo($"{Parent}/journal");

        File.SetUnixFileMode(journal, UnixFileMode.None);
        try {
            await RunAsync(follower, seconds: 5);
            await follower.FinishAllAsync();
        } finally {
            File.SetUnixFileMode(journal, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await Assert.That(LinesSent().Any(l => l.Contains("looking"))).IsTrue();
        await Assert.That(_log.Count(l => l.Contains("cannot be read"))).IsEqualTo(1);
    }

    [Test]
    public async Task A_subagent_that_takes_up_work_again_is_followed_again_without_a_second_start() {
        Parented(Spawn("explore"));
        Child("idle", Message("c1", "done"));
        var follower = Follower();
        await RunAsync(follower, seconds: 60);
        _spawned.Clear();
        await RunAsync(follower, seconds: 60);
        await Assert.That(_spawned).IsEmpty();

        Child("running", Message("c1", "done"), Message("c2", "more"));
        await RunAsync(follower, seconds: 5);

        await Assert.That(_spawned).IsNotEmpty();
        await Assert.That(Posted("subagent-start").Length).IsEqualTo(1);
    }

    [Test]
    public async Task The_end_of_the_session_finishes_a_subagent_still_at_work() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower();
        await RunAsync(follower, seconds: 5);

        Child("running", Message("c1", "looking"), Message("c2", "last words"));
        await follower.FinishAllAsync();

        await Assert.That(LinesSent().Any(l => l.Contains("last words"))).IsTrue();
        await Assert.That(Posted("subagent-stop").Length).IsEqualTo(1);
    }

    /// <summary>A daemon restart reopens the session, and its old subagents are stored already.</summary>
    [Test]
    public async Task A_second_run_leaves_a_finished_subagent_alone_and_registers_none_twice() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "done"));
        var first = Follower();
        await RunAsync(first, seconds: 5);
        await first.FinishAllAsync();
        _server.ResetLogEntries();
        _spawned.Clear();

        await RunAsync(Follower(serverHolds: 0), seconds: 10);
        await Assert.That(_spawned).IsEmpty();
        await Assert.That(_server.LogEntries).IsEmpty();

        Child("running", Message("c1", "done"), Message("c2", "resumed"));
        await RunAsync(Follower(serverHolds: 0), seconds: 10);
        await Assert.That(_spawned).IsNotEmpty();
        await Assert.That(Posted("subagent-start")).IsEmpty();
    }

    /// <summary>Disabling deletes what the server holds, so a post that follows it would put part of the session back.</summary>
    [Test]
    public async Task A_session_disabled_while_a_subagent_is_being_stored_gets_no_further_post() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower();
        _server.Given(Request.Create().WithPath("/api/sessions/*/last-line").UsingGet()).AtPriority(-1).RespondWith(Response.Create().WithCallback(_ => {
            DisabledSessions.Mark(Session, Config.Root);

            return new WireMock.ResponseMessage { StatusCode = 404 };
        }));

        await follower.FinishAllAsync();

        await Assert.That(_server.LogEntries.Count(e => e.RequestMessage.Method == "POST")).IsEqualTo(0);
    }

    [Test]
    public async Task Nothing_more_is_sent_once_the_person_disables_the_session() {
        Parented(Spawn("explore"));
        Child("running", Message("c1", "looking"));
        var follower = Follower();
        DisabledSessions.Mark(Session, Config.Root);

        await RunAsync(follower, seconds: 10);
        await follower.FinishAllAsync();

        await Assert.That(_spawned).IsEmpty();
        await Assert.That(_server.LogEntries).IsEmpty();
    }
}
