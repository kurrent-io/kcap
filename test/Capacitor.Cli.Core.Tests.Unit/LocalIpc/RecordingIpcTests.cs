using System.Text.Json;
using Capacitor.Cli.Core.LocalIpc;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Core.Tests.Unit.LocalIpc;

/// <summary>A hook arranges a recorder whatever happens here, so every way of getting no answer reads as no.</summary>
[ExcludeOn(OS.Windows)] // Unix-domain socket path
public class RecordingIpcTests {
    const string DaemonName = "daemon-a";

    static readonly RecordSourceDto Source = new("agent-7", "session-1", "sub-1", "/t.jsonl", "claude", "/repo", true);

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    Task<RecordingHandOver> Record(CancellationToken ct = default) => RecordingIpc.RecordAsync(Daemons.Store, DaemonName, Source, ct);

    Task<RecordingFinish> Finish(CancellationToken ct = default) => RecordingIpc.FinishAsync(Daemons.Store, DaemonName, "session-1", from: null, ct);

    static readonly RecordTerminalSourceDto Terminal = new(
        "session-1", null, "/t.jsonl", "claude", "/repo", false, "default", "https://kcap.example", "/config", "/config/watchers", "/home/claude", 4242, "test:claude");

    int _described;

    Task<RecordingHandOver> RecordTerminal(RecordTerminalSourceDto? source = null, CancellationToken ct = default, TimeProvider? time = null) =>
        RecordingIpc.RecordTerminalAsync(Daemons.Store, DaemonName, () => {
            _described++;

            return source ?? Terminal;
        }, time ?? TimeProvider.System, ct);

    Task<RecordingDisableAnswer> Disable(CancellationToken ct = default) => RecordingIpc.DisableAsync(Daemons.Store, DaemonName, "session-1", ct);

    FakeRecordingDaemon Daemon(params string[] capabilities) => new(Daemons.Store.SocketPath(DaemonName), capabilities);

    /// <summary>Down is how a daemon restarts, so a hook can't read this as a daemon that won't come back for its claim.</summary>
    [Test]
    public async Task No_daemon_listening_is_no_answer() {
        await Assert.That(await Record()).IsEqualTo(RecordingHandOver.Unanswered);
        await Assert.That(await RecordTerminal()).IsEqualTo(RecordingHandOver.Unanswered);
    }

    /// <summary>For a finish the difference is what a hook ending a session acts on: a holder nothing listens for has gone,
    /// and no later hook would find its claim stale.</summary>
    [Test]
    public async Task No_daemon_listening_is_unreachable_to_a_finish() {
        await Assert.That(await Finish()).IsEqualTo(RecordingFinish.Unreachable);
    }

    [Test]
    public async Task A_finish_carries_the_process_the_hook_runs_under() {
        var claude = new ProcessIncarnation(4242, "mac:1:2");

        await Assert.That(RecordingIpc.ReadFinish(RecordingIpc.FinishText("session-1", claude))).IsEqualTo(("session-1", (ProcessIncarnation?)claude));
        await Assert.That(RecordingIpc.ReadFinish(RecordingIpc.FinishText("session-1", null))).IsEqualTo(("session-1", (ProcessIncarnation?)null));
    }

    /// <summary>A process that doesn't read back is no process, and the key still names the source.</summary>
    [Test]
    [Arguments("session-1\n1\nmac:1:2")]
    [Arguments("session-1\nnot-a-pid\nmac:1:2")]
    [Arguments("session-1\n4242\n")]
    [Arguments("session-1\n4242")]
    public async Task A_finish_naming_no_whole_process_names_only_its_key(string text) =>
        await Assert.That(RecordingIpc.ReadFinish(text)).IsEqualTo(("session-1", (ProcessIncarnation?)null));

    [Test]
    public async Task A_socket_nobody_listens_on_is_unreachable_to_a_finish() {
        using (var dead = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified)) {
            dead.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Daemons.Store.SocketPath(DaemonName)));
        }

        await Assert.That(await Finish()).IsEqualTo(RecordingFinish.Unreachable);
    }

    [Test]
    public async Task A_terminal_source_goes_whole_to_a_daemon_that_takes_terminal_sessions() {
        await using var daemon = Daemon(RecordingIpc.TerminalCapability);
        daemon.Answer = RecordingIpc.Recording;

        await Assert.That(await RecordTerminal()).IsEqualTo(RecordingHandOver.Taken);

        await Assert.That(daemon.ReceivedTypes).IsEquivalentTo([FrameType.Hello, FrameType.RecordTerminalSource]);
        await Assert.That(JsonSerializer.Deserialize(daemon.Received[^1].Text, RecordingIpcJsonContext.Default.RecordTerminalSourceDto)).IsEqualTo(Terminal);
    }

    /// <summary>The hosted capability is no promise about terminal sessions, and a hook outside an agent learns nothing it
    /// has to read its process table for until the daemon says it takes one.</summary>
    [Test]
    [Arguments("status/1")]
    [Arguments(RecordingIpc.Capability)]
    public async Task A_daemon_that_takes_no_terminal_session_declines_before_the_hook_describes_one(string capability) {
        await using var daemon = Daemon(capability);
        daemon.Answer = RecordingIpc.Recording;

        await Assert.That(await RecordTerminal()).IsEqualTo(RecordingHandOver.Declined);

        await Assert.That(daemon.ReceivedTypes).IsEquivalentTo([FrameType.Hello]);
        await Assert.That(_described).IsEqualTo(0);
    }

    /// <summary>A hello is the whole of what a daemon with recording off costs a hook, so it is bounded on its own, well
    /// inside the hook's hand-off.</summary>
    [Test]
    public async Task A_hello_nobody_answers_is_given_up_at_its_own_wait() {
        using var silent = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        silent.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Daemons.Store.SocketPath(DaemonName)));
        silent.Listen(4);
        var accepted = silent.AcceptAsync();
        var time     = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();

        var record = RecordTerminal(time: time);
        using var connection = await accepted.WithinDeadlineAsync("the hook to connect");
        time.Advance(RecordingIpc.TerminalHelloWait);

        await Assert.That(await record.WithinDeadlineAsync("the hello's wait")).IsEqualTo(RecordingHandOver.Unanswered);
        await Assert.That(_described).IsEqualTo(0);
    }

    [Test]
    [Arguments(RecordingIpc.Refused, RecordingHandOver.Declined)]
    [Arguments(RecordingIpc.NotYet, RecordingHandOver.Unanswered)]
    [Arguments("an_answer_from_a_newer_daemon", RecordingHandOver.Unanswered)]
    public async Task A_terminal_answer_reads_as_a_hosted_one_does(string answer, RecordingHandOver read) {
        await using var daemon = Daemon(RecordingIpc.TerminalCapability);
        daemon.Answer = answer;

        await Assert.That(await RecordTerminal()).IsEqualTo(read);
    }

    /// <summary>An older daemon can't decode the frame at all, so it is never sent one. Up without the capability is a
    /// daemon that won't record: nothing of it is coming for a claim.</summary>
    [Test]
    public async Task A_daemon_without_the_capability_declines_and_is_never_sent_the_frame() {
        await using var daemon = Daemon("status/1");
        daemon.Answer = RecordingIpc.Recording;

        await Assert.That(await Record()).IsEqualTo(RecordingHandOver.Declined);
        await Assert.That(daemon.ReceivedTypes).IsEquivalentTo([FrameType.Hello]);
    }

    [Test]
    public async Task A_daemon_that_records_takes_the_source_whole() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = RecordingIpc.Recording;

        await Assert.That(await Record()).IsEqualTo(RecordingHandOver.Taken);

        var sent = JsonSerializer.Deserialize(daemon.Received[^1].Text, RecordingIpcJsonContext.Default.RecordSourceDto);
        await Assert.That(sent).IsEqualTo(Source);
    }

    /// <summary>Its server's answer went with a dropped connection, and its sources are still recording. A stale claim on
    /// one of them is what a sleep leaves, so a hook reading this as a decline would start a second recorder.</summary>
    [Test]
    public async Task A_daemon_between_answers_gives_no_answer() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = RecordingIpc.NotYet;

        await Assert.That(await Record()).IsEqualTo(RecordingHandOver.Unanswered);
    }

    [Test]
    public async Task A_refusal_declines() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = RecordingIpc.Refused;

        await Assert.That(await Record()).IsEqualTo(RecordingHandOver.Declined);
    }

    /// <summary>A decline lets a hook take the claim and start a recorder, and an answer this build can't read says
    /// nothing of the kind: the daemon that gave it may be recording.</summary>
    [Test]
    public async Task An_answer_it_does_not_know_is_no_answer() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = "an_answer_from_a_newer_daemon";

        await Assert.That(await Record()).IsEqualTo(RecordingHandOver.Unanswered);
    }

    [Test]
    public async Task A_source_that_is_not_the_agents_is_disowned() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = RecordingIpc.NotTheAgents;

        await Assert.That(await Record()).IsEqualTo(RecordingHandOver.Disowned);
    }

    /// <summary>The budget ran out with the daemon quiet, which says nothing about whether it would have taken it.</summary>
    [Test]
    public async Task A_hand_over_cut_short_is_no_answer() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        using var cts = new CancellationTokenSource();

        var record = Record(cts.Token);
        await daemon.Asked.WithinDeadlineAsync("the frame to reach the daemon");
        await cts.CancelAsync();

        await Assert.That(await record).IsEqualTo(RecordingHandOver.Unanswered);
    }

    [Test]
    public async Task A_finished_source_says_so() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = RecordingIpc.Finished;

        await Assert.That(await Finish()).IsEqualTo(RecordingFinish.Finished);
        await Assert.That(daemon.Received[^1].Text).IsEqualTo("session-1");
    }

    [Test]
    public async Task A_source_the_daemon_does_not_hold_is_not_finished() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = RecordingIpc.NotHeld;

        await Assert.That(await Finish()).IsEqualTo(RecordingFinish.NotHeld);
    }

    /// <summary>A hook asks only of a daemon with a claim. One that has since stopped taking new sources still holds that
    /// one, and only it can finish it.</summary>
    [Test]
    public async Task A_finish_needs_no_capability() {
        await using var daemon = Daemon("status/1");
        daemon.Answer = RecordingIpc.Finished;

        await Assert.That(await Finish()).IsEqualTo(RecordingFinish.Finished);
        await Assert.That(daemon.ReceivedTypes).IsEquivalentTo([FrameType.FinishSource]);
    }

    /// <summary>The caller's budget ran out: the asking is done, and a hook has to move on. A daemon that took the frame
    /// is up, though, and may be draining the source.</summary>
    [Test]
    public async Task A_wait_cut_short_is_unanswered() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        using var cts = new CancellationTokenSource();

        var finish = Finish(cts.Token);
        await daemon.Asked.WithinDeadlineAsync("the frame to reach the daemon");
        await cts.CancelAsync();

        await Assert.That(await finish).IsEqualTo(RecordingFinish.Unanswered);
    }

    static string Ack(string status, bool agentLive = false, string? server = null, bool historyLeft = false, bool markFailed = false) =>
        JsonSerializer.Serialize(new DisableSessionAckDto(status, agentLive, server, historyLeft, markFailed), RecordingIpcJsonContext.Default.DisableSessionAckDto);

    [Test]
    [Arguments(RecordingIpc.Stopped, RecordingDisable.Stopped)]
    [Arguments(RecordingIpc.SendInFlight, RecordingDisable.SendInFlight)]
    [Arguments(RecordingIpc.NotHeld, RecordingDisable.NotHeld)]
    [Arguments(RecordingIpc.StillStopping, RecordingDisable.StillStopping)]
    public async Task A_disable_reads_the_daemons_answer(string answer, RecordingDisable read) {
        await using var daemon = Daemon(RecordingIpc.DisableCapability);
        daemon.Answer = Ack(answer);

        await Assert.That((await Disable()).Outcome).IsEqualTo(read);
        await Assert.That(daemon.Received[^1].Text).IsEqualTo("session-1");
    }

    /// <summary>Both of these end up in what the command prints.</summary>
    [Test]
    public async Task A_disable_carries_the_live_agent_and_the_daemons_server() {
        await using var daemon = Daemon(RecordingIpc.DisableCapability);
        daemon.Answer = Ack(RecordingIpc.NotHeld, agentLive: true, server: "https://other.example");

        await Assert.That(await Disable()).IsEqualTo(new RecordingDisableAnswer(RecordingDisable.NotHeld, AgentLive: true, Server: "https://other.example"));
    }

    /// <summary>The command can't call the stop confirmed when the daemon's agents can record the session again.</summary>
    [Test]
    public async Task A_disable_carries_a_mark_the_daemon_could_not_make() {
        await using var daemon = Daemon(RecordingIpc.DisableCapability);
        daemon.Answer = Ack(RecordingIpc.Stopped, markFailed: true);

        await Assert.That(await Disable()).IsEqualTo(new RecordingDisableAnswer(RecordingDisable.Stopped, MarkFailed: true));
    }

    [Test]
    public async Task A_disable_carries_history_the_daemon_could_not_delete() {
        await using var daemon = Daemon(RecordingIpc.DisableCapability);
        daemon.Answer = Ack(RecordingIpc.Stopped, historyLeft: true);

        await Assert.That(await Disable()).IsEqualTo(new RecordingDisableAnswer(RecordingDisable.Stopped, HistoryLeft: true));
    }

    [Test]
    public async Task An_answer_with_no_word_of_the_mark_says_it_was_made() {
        await using var daemon = Daemon(RecordingIpc.DisableCapability);
        daemon.Answer = """{"status":"stopped","agent_live":false,"server":null}""";

        await Assert.That(await Disable()).IsEqualTo(new RecordingDisableAnswer(RecordingDisable.Stopped));
    }

    /// <summary>The command tells a person what this says, so an answer it can't read says nothing, from a daemon that is
    /// there.</summary>
    [Test]
    [Arguments("not json")]
    [Arguments("""{"status":"an_answer_from_a_newer_daemon","agent_live":false,"server":null}""")]
    public async Task A_disable_answer_it_does_not_know_is_silence(string answer) {
        await using var daemon = Daemon(RecordingIpc.DisableCapability);
        daemon.Answer = answer;

        await Assert.That((await Disable()).Outcome).IsEqualTo(RecordingDisable.Silent);
    }

    [Test]
    public async Task A_daemon_without_the_disable_capability_is_never_sent_the_frame() {
        await using var daemon = Daemon(RecordingIpc.Capability);
        daemon.Answer = Ack(RecordingIpc.Stopped);

        await Assert.That((await Disable()).Outcome).IsEqualTo(RecordingDisable.NoSocket);
        await Assert.That(daemon.ReceivedTypes).IsEquivalentTo([FrameType.Hello]);
    }

    [Test]
    public async Task No_daemon_listening_is_no_daemon_to_a_disable() =>
        await Assert.That((await Disable()).Outcome).IsEqualTo(RecordingDisable.NoSocket);

    /// <summary>A daemon that died leaves its socket file behind, and nothing answers on it.</summary>
    [Test]
    public async Task A_socket_nobody_listens_on_is_no_daemon_to_a_disable() {
        using (var dead = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified)) {
            dead.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Daemons.Store.SocketPath(DaemonName)));
        }

        await Assert.That((await Disable()).Outcome).IsEqualTo(RecordingDisable.NoSocket);
    }

    /// <summary>A daemon that is up with nothing on its socket yet is starting or restarting, and what it restores next can
    /// be the session asked about. One that is down says nothing, which is most machines.</summary>
    [Test]
    [Arguments(true, RecordingDisable.Silent)]
    [Arguments(false, RecordingDisable.NoSocket)]
    public async Task A_daemon_up_with_nothing_on_its_socket_is_silent_to_a_disable(bool up, RecordingDisable read) =>
        await Assert.That((await RecordingIpc.DisableAsync(Daemons.Store, DaemonName, "session-1", CancellationToken.None, isUp: () => up)).Outcome).IsEqualTo(read);

    /// <summary>A daemons directory deep enough leaves a socket path no socket can be opened on, and nothing can be
    /// listening there.</summary>
    [Test]
    public async Task A_socket_path_too_long_to_open_is_no_daemon_to_a_disable() {
        var deep = new DaemonStore(Path.Combine(Daemons.Store.Directory, new string('d', 200)));

        await Assert.That((await RecordingIpc.DisableAsync(deep, DaemonName, "session-1", CancellationToken.None)).Outcome).IsEqualTo(RecordingDisable.NoSocket);
    }

    /// <summary>One that took the connection and holds the frame may be running what it was asked to stop.</summary>
    [Test]
    public async Task A_daemon_that_never_answers_is_silent() {
        await using var daemon = Daemon(RecordingIpc.DisableCapability);
        using var cts = new CancellationTokenSource();

        var disable = Disable(cts.Token);
        await daemon.Asked.WithinDeadlineAsync("the frame to reach the daemon");
        await cts.CancelAsync();

        await Assert.That((await disable).Outcome).IsEqualTo(RecordingDisable.Silent);
    }

}
