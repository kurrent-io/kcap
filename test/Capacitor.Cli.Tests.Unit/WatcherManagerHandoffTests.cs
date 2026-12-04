using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Tests.Unit;

/// <summary>A terminal session's hook asks the daemon its own profile names to record the session, over a real socket.
/// Any answer but a take, and no answer in the hook's budget, leaves the session to a watcher as it always was. A daemon
/// that took it is left alone through a restart inside the grace; past it the session moves to a watcher for good.</summary>
[ExcludeOn(OS.Windows)] // Unix-domain socket path
public class WatcherManagerHandoffTests {
    const string Session   = "0123456789abcdef0123456789abcdef";
    const string OwnDaemon = "daemon-a";
    const string Url       = "http://127.0.0.1:1";

    static readonly ProcessIncarnation Claude = new(4242, "test:claude");

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 7, 12, 0, 0, TimeSpan.Zero));

    WatcherPaths Paths => field ??= new(Config.CreateDir("watchers"));

    RecorderClaims Claims => field ??= new(Paths.Directory, _time);

    FakeWatcherSpawner Spawner => field ??= new();

    string Transcript => field ??= Config.CreateFile("t.jsonl", "{}\n");

    /// <summary>A hook on <paramref name="profile"/>, whose daemon name that profile supplies.</summary>
    WatcherManager Hook(string daemonName = OwnDaemon, string profile = "default") => new(
        Config.Root, Resolutions.At(Url, Config.Root), new FixedCapacitorHttpClient(), SystemProcessStarter.Instance, Paths, Spawner, _time,
        new LocalDaemonRecording(Daemons.Store, HostedAgent.Terminal, daemonName: null,
            new TerminalHandOff(daemonName, profile, Url, Config.Root.Directory, Paths.Directory, _ => "/home/claude", Follow), _time),
        HostedAgent.Terminal);

    static ProcessIncarnation Follow(string vendor, int? follows) => follows is { } pid ? new ProcessIncarnation(pid, "test:followed") : Claude;

    /// <summary>A hook inside an agent that <see cref="OwnDaemon"/> hosts.</summary>
    WatcherManager HostedHook() {
        var hosted = new HostedAgent("agent-1", false, DaemonBridge.None);

        return new(
            Config.Root, Resolutions.At(Url, Config.Root), new FixedCapacitorHttpClient(), SystemProcessStarter.Instance, Paths, Spawner, _time,
            new LocalDaemonRecording(Daemons.Store, hosted, daemonName: OwnDaemon, time: _time), hosted);
    }

    /// <summary>A daemon on its socket, which has written its recording marker as one with recording on does at boot.</summary>
    FakeRecordingDaemon Daemon(string name, params string[] capabilities) {
        DaemonRecordingMarker.Sync(Daemons.Store, name, recording: true);

        return new FakeRecordingDaemon(Daemons.Store.SocketPath(name), capabilities) { Answer = RecordingIpc.Recording };
    }

    Task Ensure(WatcherManager hook) => hook.EnsureWatcherRunning(Session, Transcript, agentId: null, cwd: "/repo");

    [Test]
    public async Task A_hook_hands_a_terminal_session_to_its_daemon() {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);

        await Ensure(Hook());

        await Assert.That(Spawner.Keys).IsEmpty();
        await Assert.That(daemon.ReceivedTypes).IsEquivalentTo([FrameType.Hello, FrameType.RecordTerminalSource]);

        var sent = JsonSerializer.Deserialize(daemon.Received[^1].Text, RecordingIpcJsonContext.Default.RecordTerminalSourceDto)!;
        await Assert.That((sent.SessionId, sent.Profile, sent.ServerUrl, sent.ConfigDir, sent.WatcherDir, sent.ProcessId, sent.ProcessToken))
            .IsEqualTo((Session, "default", Url, Config.Root.Directory, Paths.Directory, Claude.Pid, Claude.StartToken));
    }

    /// <summary>A successor armed for a session resumed in another process follows that process, which is the one whose
    /// exit ends the session there.</summary>
    [Test]
    public async Task A_successor_follows_the_process_it_names() {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);

        await Hook().EnsureWatcherRunning(Session, Transcript, agentId: null, skipTitle: true, parentPid: 777);

        var sent = JsonSerializer.Deserialize(daemon.Received[^1].Text, RecordingIpcJsonContext.Default.RecordTerminalSourceDto)!;
        await Assert.That((sent.ProcessId, sent.ProcessToken, sent.SkipTitle)).IsEqualTo((777, "test:followed", true));
    }

    /// <summary>A Cursor session goes to the daemon as a Claude one does, and one the daemon refuses, as a daemon that
    /// records no Cursor session does, gets a watcher.</summary>
    [Test]
    [Arguments(RecordingIpc.Recording, 0)]
    [Arguments(RecordingIpc.Refused, 1)]
    public async Task A_cursor_session_goes_to_its_daemon_or_else_to_a_watcher(string answer, int watchers) {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);
        daemon.Answer = answer;

        await Hook().EnsureWatcherRunning(Session, Transcript, agentId: null, vendor: "cursor");

        var sent = JsonSerializer.Deserialize(daemon.Received[^1].Text, RecordingIpcJsonContext.Default.RecordTerminalSourceDto)!;
        await Assert.That((sent.Vendor, sent.ClaudeHome)).IsEqualTo(("cursor", (string?)null));
        await Assert.That(Spawner.Keys.Count).IsEqualTo(watchers);
    }

    /// <summary>Profile B's hook asks the daemon profile B names, which isn't running, and A's daemon hears nothing. A
    /// daemon both profiles name refuses on the profile the frame carries, which the daemon's own tests pin.</summary>
    [Test]
    public async Task A_hook_on_another_profile_spawns_a_watcher() {
        await using var daemonA = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);

        await Ensure(Hook(daemonName: "daemon-b", profile: "b"));

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
        await Assert.That(daemonA.Received).IsEmpty();
        await Assert.That(Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    [Test]
    public async Task No_daemon_spawns_a_watcher_as_today() {
        await Ensure(Hook());

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
    }

    /// <summary>One from before terminal sessions, one recording hosted sessions only, or one with recording off: each
    /// hears a hello and nothing it couldn't decode.</summary>
    [Test]
    [Arguments("status/1")]
    [Arguments(RecordingIpc.Capability)]
    public async Task An_older_daemon_spawns_a_watcher(string capability) {
        await using var daemon = Daemon(OwnDaemon, capability);

        await Ensure(Hook());

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
        await Assert.That(daemon.ReceivedTypes).IsEquivalentTo([FrameType.Hello]);
    }

    /// <summary>A daemon from before terminal sessions holds only hosted claims and reads a finish's whole text as the key,
    /// so a hosted claim's finish is the bare key. Only a terminal claim's names the process the hook runs under.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_a_terminal_claims_finish_names_the_hooks_process(bool hosted) {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);
        daemon.Answer = RecordingIpc.Finished;
        Claims.TryTake(Session, OwnDaemon, isHosted: hosted);

        await (hosted ? HostedHook() : Hook()).InlineDrainAsync(Session, Transcript, agentId: null, from: Claude);

        await Assert.That(daemon.Received.Single(frame => frame.Type == FrameType.FinishSource).Text)
            .IsEqualTo(hosted ? Session : $"{Session}\n{Claude.Pid}\n{Claude.StartToken}");
    }

    [Test]
    public async Task A_daemon_that_declines_gets_a_watcher_beside_it() {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);
        daemon.Answer = RecordingIpc.Refused;

        await Ensure(Hook());

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
    }

    /// <summary>The daemon was killed with the session running and is on its way back: its claim is fresh with nobody on
    /// the socket, and the hook neither asks nor spawns.</summary>
    [Test]
    public async Task A_daemon_restart_within_grace_spawns_no_watcher() {
        Claims.TryTake(Session, OwnDaemon, isHosted: false);
        _time.Advance(RecorderClaims.Grace - TimeSpan.FromSeconds(1));

        await Ensure(Hook());

        await Assert.That(Spawner.Keys).IsEmpty();
        await Assert.That(Claims.Read(Session)).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    /// <summary>Every hook of a session the daemon holds reads one claim and stops there, without the spawn lock the
    /// daemon takes to claim a source.</summary>
    [Test]
    public async Task A_fresh_claim_takes_no_spawn_lock() {
        Claims.TryTake(Session, OwnDaemon, isHosted: false);

        await Ensure(Hook());

        await Assert.That(File.Exists(Paths.SpawnLockFile(Session))).IsFalse();
    }

    /// <summary>Past the grace the hook takes the claim and starts a watcher, and from then the watcher holds the session:
    /// later hooks find it alive and never ask the daemon that came back, and its end stops the watcher with no daemon
    /// asked to finish anything.</summary>
    [Test]
    public async Task A_daemon_gone_past_grace_spawns_a_watcher_and_keeps_it_until_the_session_ends() {
        using var watcher = DummyProcess.StartSleep(60);
        var spawner = new FakeWatcherSpawner(request => {
            File.WriteAllText(Paths.PidFile(request.Key), $"{watcher.Pid}\n{PidIdentity.Capture(watcher.Pid)}");
            WatcherHeartbeat.Touch(Paths.StartedFile(request.Key), _time.GetUtcNow());
            WatcherHeartbeat.Touch(Paths.HeartbeatFile(request.Key), _time.GetUtcNow());

            return Task.CompletedTask;
        });
        var hook = new WatcherManager(
            Config.Root, Resolutions.At(Url, Config.Root), new FixedCapacitorHttpClient(), SystemProcessStarter.Instance, Paths, spawner, _time,
            new LocalDaemonRecording(Daemons.Store, HostedAgent.Terminal, daemonName: null,
                new TerminalHandOff(OwnDaemon, "default", Url, Config.Root.Directory, Paths.Directory, _ => "/home/claude", (_, _) => Claude), _time),
            HostedAgent.Terminal);

        Claims.TryTake(Session, OwnDaemon, isHosted: false);
        _time.Advance(RecorderClaims.Grace + TimeSpan.FromSeconds(1));

        await Ensure(hook);

        await Assert.That(spawner.Keys).IsEquivalentTo([Session]);
        await Assert.That(Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);

        await using var back = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);
        await Ensure(hook);
        await Ensure(hook);

        await Assert.That(spawner.Keys).IsEquivalentTo([Session]);
        await Assert.That(back.Received).IsEmpty();

        await Assert.That(await hook.KillWatcher(Session, TextWriter.Null)).IsTrue();
        await Assert.That(watcher.WaitForExit(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(back.Received).IsEmpty();
    }

    /// <summary>A daemon that takes the connection and never answers costs the hook its hand-off budget and no more, and
    /// the hook then spawns behind the spawn lock as it always did.</summary>
    [Test]
    public async Task A_failed_handoff_never_blocks_the_hook_past_its_budget() {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);
        daemon.Answer = null;

        var hook = Ensure(Hook());
        await daemon.Asked.WithinDeadlineAsync("the hook to ask the daemon");
        _time.Advance(WatcherManager.HandOffBudget);
        await hook.WithinDeadlineAsync("the hook's way past the daemon");

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
    }

    /// <summary>A daemon stopped, starved or swapped out takes the connection and says nothing. One that is up answers a
    /// hello in well under a millisecond, so the hello gets a fraction of the hand-off, not all of it.</summary>
    [Test]
    public async Task A_daemon_silent_on_its_hello_costs_the_hook_only_the_hellos_wait() {
        DaemonRecordingMarker.Sync(Daemons.Store, OwnDaemon, recording: true);
        using var silent = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        silent.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(Daemons.Store.SocketPath(OwnDaemon)));
        silent.Listen(4);
        var accepted = silent.AcceptAsync();

        var hook = Ensure(Hook());
        using var connection = await accepted.WithinDeadlineAsync("the hook to connect");
        _time.Advance(RecordingIpc.TerminalHelloWait);
        await hook.WithinDeadlineAsync("the hook's way past the daemon");

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
    }

    /// <summary>With recording off the daemon writes no marker, and every terminal session's start then spawns its
    /// watcher with no socket opened, even with the daemon up and listening.</summary>
    [Test]
    public async Task With_recording_off_a_terminal_hook_opens_no_socket() {
        await using var daemon = new FakeRecordingDaemon(Daemons.Store.SocketPath(OwnDaemon), "status/1");

        await Ensure(Hook());

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
        await Assert.That(daemon.Received).IsEmpty();
    }

    /// <summary>A hung daemon with its marker present costs at most what the caller can spare past the spawn, here well
    /// under the full hand-off budget.</summary>
    [Test]
    public async Task A_hung_daemon_costs_a_hook_no_more_than_it_can_spare() {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);
        daemon.Answer = null;
        var within = WatcherManager.SpawnReserve + TimeSpan.FromMilliseconds(700);

        var hook = Hook().EnsureWatcherRunning(Session, Transcript, agentId: null, handOffWithin: within);
        await daemon.Asked.WithinDeadlineAsync("the hook to ask the daemon");
        _time.Advance(TimeSpan.FromMilliseconds(700));
        await hook.WithinDeadlineAsync("the hook's way past the daemon at its cap");

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
    }

    /// <summary>A hook down to its spawn reserve asks nothing and starts its watcher.</summary>
    [Test]
    public async Task A_hook_with_nothing_to_spare_past_its_spawn_asks_no_daemon() {
        await using var daemon = Daemon(OwnDaemon, RecordingIpc.TerminalCapability);

        await Hook().EnsureWatcherRunning(Session, Transcript, agentId: null, handOffWithin: WatcherManager.SpawnReserve);

        await Assert.That(Spawner.Keys).IsEquivalentTo([Session]);
        await Assert.That(daemon.Received).IsEmpty();
    }
}
