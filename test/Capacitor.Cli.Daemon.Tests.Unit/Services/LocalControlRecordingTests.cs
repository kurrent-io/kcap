using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A terminal session's hook handing its session to the daemon. There is no agent to tie the session to, so the
/// daemon holds what the hook resolved against its own: profile, server, config and claims directories, where the vendor
/// keeps the transcript, and the agent's process still running. Whatever fails, the answer is a refusal, and the hook
/// starts a watcher.</summary>
public class LocalControlRecordingTests {
    const string Session = "0123456789abcdef0123456789abcdef";

    // Cursor names a transcript by the dashed id its hook sends without dashes.
    static readonly string Dashed = Guid.ParseExact(Session, "N").ToString("D");

    static readonly ProcessIncarnation Claude = new(4242, "test:claude");

    [TempDir] public required TempDir Tmp { get; init; }

    sealed class Fixture : IAsyncDisposable {
        public Fixture(bool on = true, bool? serverRecords = true, AccountStore? accounts = null, TimeProvider? time = null) {
            Orch = AgentOrchestratorHarness.BuildOrchestrator(
                new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
                configure: c => {
                    c.RecordHostedClaude = on;
                    c.Accounts           = accounts;
                },
                recorder: config => {
                    Config = config;
                    if (serverRecords is { } answer) Probe.Report(answer);

                    return Recorder = new DaemonRecorder(
                        config, new CapacitorServer(config.ServerUrl, config.ConfigRoot, Resolutions.None(config.ConfigRoot)), Probe, () => Transport,
                        (_, _, _, _) => new FakeRecorderHousekeeping(), time ?? TimeProvider.System, NullLogger<DaemonRecorder>.Instance, _ => Exited);
                });
        }

        AgentOrchestrator Orch { get; }
        public DaemonConfig Config { get; private set; } = null!;
        public DaemonRecorder Recorder { get; private set; } = null!;
        RecordingProbe Probe { get; } = new();
        public FakeRecorderTransport Transport { get; } = new() { IsConnected = true };

        public bool Exited { get; set; }

        /// <summary>The daemon's own Claude directory.</summary>
        string ClaudeHome => new ClaudePaths(Config.Home, null).Home;

        public string Projects => new ClaudePaths(Config.Home, ClaudeHome).Projects;

        public string WatcherDir => WatcherPaths.FromEnvironment(Config.ConfigRoot).Directory;

        public RecorderClaims Claims => new(WatcherDir, TimeProvider.System);

        public IReadOnlyList<RecordedSource> Listed => new RecordedSourceList(Config.Store.StateDirectory(Config.Name), NullLogger.Instance).Load();

        /// <summary>A transcript where Claude keeps one, under the account directory the hook resolved.</summary>
        public string Transcript(string session = Session, string? directory = null) {
            var project = Directory.CreateDirectory(directory ?? Path.Combine(Projects, "-repo")).FullName;
            var path    = Path.Combine(project, $"{session}.jsonl");
            File.WriteAllText(path, """{"type":"user","message":{"content":"Summarise the README"}}""" + "\n");

            return path;
        }

        /// <summary>A transcript where Cursor files a session's own, at <paramref name="relative"/> under the home when given.</summary>
        public string CursorTranscript(string? relative = null) {
            var path = Path.Combine(Config.Home.Path, relative ?? Path.Combine(".cursor", "projects", "Users-me-repo", "agent-transcripts", Dashed, $"{Dashed}.jsonl"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"role":"user","message":{"content":[{"type":"text","text":"Summarise the README"}]}}""" + "\n");

            return path;
        }

        /// <summary>What Cursor's hook sends: no Claude directory, and the process is the editor's.</summary>
        public RecordTerminalSourceDto CursorSource(string? transcript = null) =>
            Source(transcript ?? CursorTranscript()) with { Vendor = "cursor", ClaudeHome = null };

        public RecordTerminalSourceDto Source(string? transcript = null) => new(
            Session, null, transcript ?? Transcript(), "claude", "/repo", false,
            Config.ProfileNameOrNull!, Config.ServerUrl, Config.ConfigRoot.Directory, WatcherDir, ClaudeHome, Claude.Pid, Claude.StartToken);

        public Task<string> HandOverAsync(RecordTerminalSourceDto source) =>
            HandOverAsync(JsonSerializer.Serialize(source, RecordingIpcJsonContext.Default.RecordTerminalSourceDto));

        public async Task<string> HandOverAsync(string payload) {
            using var stream = new MemoryStream();
            await Orch.HandleLocalRecordTerminalSourceAsync(payload, stream, CancellationToken.None);
            stream.Position = 0;

            var ack = await FrameCodec.ReadAsync(stream, CancellationToken.None);

            return ack!.Type == FrameType.RecordSourceAck ? ack.Text : $"unexpected {ack.Type}";
        }

        public async Task<string> FinishAsync(string key, ProcessIncarnation? from = null) {
            using var stream = new MemoryStream();
            await Orch.HandleLocalFinishSourceAsync(RecordingIpc.FinishText(key, from), stream, CancellationToken.None);
            stream.Position = 0;

            return (await FrameCodec.ReadAsync(stream, CancellationToken.None))!.Text;
        }

        public async ValueTask DisposeAsync() => await Orch.DisposeAsync();
    }

    [Test]
    public async Task A_terminal_hook_of_this_daemons_own_profile_is_recorded_under_a_terminal_claim() {
        await using var f = new Fixture();
        var transcript = f.Transcript();

        await Assert.That(await f.HandOverAsync(f.Source(transcript))).IsEqualTo(RecordingIpc.Recording);

        await WaitHarness.PollUntilAsync(() => f.Transport.Batches.Count > 0);
        await Assert.That(f.Recorder.ActiveKeys).IsEquivalentTo([Session]);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.DaemonFresh);
        await Assert.That(f.Claims.IsHosted(Session)).IsFalse();
        await Assert.That(f.Claims.Holder(Session)).IsEqualTo(f.Config.Name);
        await Assert.That(f.Listed.Single()).IsEqualTo(new RecordedSource(null, Session, null, CanonicalPath.Resolve(transcript), "claude", "/repo", false, Process: Claude));
    }

    /// <summary>Two profiles name one daemon, and the hook on the other profile would send to another server. Refused
    /// even for a source this daemon holds, which goes to its own server and not the hook's.</summary>
    [Test]
    public async Task A_hook_on_another_profile_is_refused_by_a_daemon_both_profiles_name() {
        await using var f = new Fixture();
        await f.HandOverAsync(f.Source());

        await Assert.That(await f.HandOverAsync(f.Source() with { Profile = "other" })).IsEqualTo(RecordingIpc.Refused);
    }

    [Test]
    public async Task A_hook_on_another_profile_takes_no_claim() {
        await using var f = new Fixture();

        await Assert.That(await f.HandOverAsync(f.Source() with { Profile = "other" })).IsEqualTo(RecordingIpc.Refused);

        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(f.Recorder.ActiveKeys).IsEmpty();
    }

    [Test]
    public async Task A_hook_sending_to_another_server_is_refused() {
        await using var f = new Fixture();

        await Assert.That(await f.HandOverAsync(f.Source() with { ServerUrl = "https://elsewhere.example" })).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    /// <summary>The same server written another way is the same server.</summary>
    [Test]
    public async Task A_hook_naming_this_daemons_server_another_way_is_recorded() {
        await using var f = new Fixture();

        await Assert.That(await f.HandOverAsync(f.Source() with { ServerUrl = f.Config.ServerUrl.ToUpperInvariant() + "/" })).IsEqualTo(RecordingIpc.Recording);
    }

    /// <summary>Its disable markers and its claims would be read somewhere this daemon never looks, so a watcher it started
    /// would never see this daemon's claim, and a disable it wrote would never stop this daemon.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_hook_reading_other_directories_is_refused(bool configDir) {
        await using var f = new Fixture();
        var elsewhere = Path.Combine(f.Config.Home.Path, "elsewhere");
        var source    = f.Source();

        await Assert.That(await f.HandOverAsync(configDir ? source with { ConfigDir = elsewhere } : source with { WatcherDir = elsewhere })).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    [Test]
    public async Task A_transcript_outside_the_claude_projects_the_hook_resolved_is_refused() {
        await using var f = new Fixture();
        var outside = f.Transcript(directory: Path.Combine(f.Config.Home.Path, "notes", "-repo"));

        await Assert.That(await f.HandOverAsync(f.Source(outside))).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    /// <summary>The daemon reads the transcript under the Claude directory the hook names, so that has to be one it would
    /// read itself: its own, or a registered Claude account's.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_hook_naming_a_claude_directory_no_claude_account_has_is_refused(bool registeredForCodex) {
        var accounts = new AccountStore(Tmp.PathTo("accounts"));
        await using var f = new Fixture(accounts: accounts);
        var work = Directory.CreateDirectory(Path.Combine(f.Config.Home.Path, ".claude-work")).FullName;
        if (registeredForCodex) Register(accounts, HarnessId.Codex, work);
        var transcript = f.Transcript(directory: Path.Combine(new ClaudePaths(f.Config.Home, work).Projects, "-repo"));

        await Assert.That(await f.HandOverAsync(f.Source(transcript) with { ClaudeHome = work })).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    [Test]
    public async Task A_hook_naming_a_registered_claude_accounts_directory_is_recorded() {
        var accounts = new AccountStore(Tmp.PathTo("accounts"));
        await using var f = new Fixture(accounts: accounts);
        var work = Directory.CreateDirectory(Path.Combine(f.Config.Home.Path, ".claude-work")).FullName;
        Register(accounts, HarnessId.Claude, work);
        var transcript = f.Transcript(directory: Path.Combine(new ClaudePaths(f.Config.Home, work).Projects, "-repo"));

        await Assert.That(await f.HandOverAsync(f.Source(transcript) with { ClaudeHome = work })).IsEqualTo(RecordingIpc.Recording);
    }

    static void Register(AccountStore accounts, HarnessId vendor, string directory) =>
        accounts.Mutate(r => (r with { Accounts = [.. r.Accounts, new VendorAccount($"{vendor}-work", vendor, AccountDirectory.Normalize(directory), "Work", DateTimeOffset.UnixEpoch)] }, 0));

    /// <summary>The record's types promise nothing about what a peer on the socket sends, and a field it leaves out
    /// arrives as null. The hand-over is refused before anything reads it.</summary>
    [Test]
    [Arguments("session_id")]
    [Arguments("transcript_path")]
    [Arguments("vendor")]
    [Arguments("profile")]
    [Arguments("server_url")]
    [Arguments("config_dir")]
    [Arguments("watcher_dir")]
    [Arguments("claude_home")]
    [Arguments("process_token")]
    public async Task A_hand_over_missing_a_field_is_refused(string field) {
        await using var f = new Fixture();
        var json = JsonSerializer.SerializeToNode(f.Source(), RecordingIpcJsonContext.Default.RecordTerminalSourceDto)!.AsObject();
        await Assert.That(json.ContainsKey(field)).IsTrue();
        json[field] = null;

        await Assert.That(await f.HandOverAsync(json.ToJsonString())).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    /// <summary>No process the source could end with: the hook's own lookup never names one of these.</summary>
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task A_hand_over_naming_no_process_to_follow_is_refused(int pid) {
        await using var f = new Fixture();

        await Assert.That(await f.HandOverAsync(f.Source() with { ProcessId = pid })).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    /// <summary>A link under the projects is how a path outside them reads as inside.</summary>
    [Test]
    public async Task A_transcript_linked_in_from_outside_the_projects_is_refused() {
        Skip.When(OperatingSystem.IsWindows(), "symlinks need a privilege on Windows");
        await using var f = new Fixture();
        var outside = f.Transcript(directory: Path.Combine(f.Config.Home.Path, "notes", "-repo"));
        Directory.CreateDirectory(f.Projects);
        Directory.CreateSymbolicLink(Path.Combine(f.Projects, "-linked"), Path.GetDirectoryName(outside)!);

        await Assert.That(await f.HandOverAsync(f.Source(Path.Combine(f.Projects, "-linked", $"{Session}.jsonl")))).IsEqualTo(RecordingIpc.Refused);
    }

    /// <summary>The server files what it gets under the session the hook names, so another session's file would land in
    /// the wrong one.</summary>
    [Test]
    public async Task A_transcript_named_for_another_session_is_refused() {
        await using var f = new Fixture();

        await Assert.That(await f.HandOverAsync(f.Source(f.Transcript("fedcba9876543210fedcba9876543210")))).IsEqualTo(RecordingIpc.Refused);
    }

    /// <summary>A source with no live process would have nothing to end it.</summary>
    [Test]
    public async Task A_hook_whose_claude_process_has_exited_is_refused() {
        await using var f = new Fixture();
        var source = f.Source();
        f.Exited = true;

        await Assert.That(await f.HandOverAsync(source)).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    [Test]
    public async Task A_disabled_session_is_refused() {
        await using var f = new Fixture();
        var source = f.Source();
        DisabledSessions.Mark(Session, f.Config.ConfigRoot);

        await Assert.That(await f.HandOverAsync(source)).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(f.Recorder.ActiveKeys).IsEmpty();
    }

    [Test]
    public async Task With_recording_off_a_terminal_hook_is_refused_and_nothing_is_claimed() {
        await using var f = new Fixture(on: false);

        await Assert.That(await f.HandOverAsync(f.Source())).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(f.Listed).IsEmpty();
    }

    /// <summary>The server hasn't said whether it can stop a source, so nothing is decided, and the hook starts a watcher.</summary>
    [Test]
    public async Task A_daemon_waiting_on_its_server_says_not_yet() {
        await using var f = new Fixture(serverRecords: null);

        await Assert.That(await f.HandOverAsync(f.Source())).IsEqualTo(RecordingIpc.NotYet);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    [Test]
    public async Task A_second_hook_of_a_held_session_is_answered_as_recording() {
        await using var f = new Fixture();
        var source = f.Source();

        await f.HandOverAsync(source);

        await Assert.That(await f.HandOverAsync(source)).IsEqualTo(RecordingIpc.Recording);
        await Assert.That(f.Recorder.ActiveKeys).IsEquivalentTo([Session]);
    }

    /// <summary>A terminal session's claim is beaten only while the daemon reaches its server. Cut off past the grace, the
    /// daemon refuses the session it still holds, so the hook takes the stale claim for a watcher, and the daemon's own
    /// recorder stops once that claim has gone: no final drain, and no claim written back.</summary>
    [Test]
    public async Task A_held_session_whose_claim_went_stale_in_an_outage_is_refused_and_left_to_the_hook() {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var f = new Fixture(time: time);
        var claims = new RecorderClaims(f.WatcherDir, time);
        var source = f.Source();
        await f.HandOverAsync(source);
        await WaitHarness.PollUntilAsync(() => f.Transport.Batches.Count > 0);

        f.Transport.IsConnected = false;
        await Stepping(time, () => claims.Read(Session) is RecorderClaimState.DaemonStale);

        await Assert.That(f.Recorder.Holds(Session)).IsTrue();
        await Assert.That(await f.HandOverAsync(source)).IsEqualTo(RecordingIpc.Refused);

        // What the hook's take of a stale claim does.
        claims.Release(Session);
        await Stepping(time, () => !f.Recorder.Holds(Session) && f.Recorder.ActiveKeys.Count == 0 && f.Listed.Count == 0);

        await Assert.That(claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(f.Transport.DrainCompletes).IsEqualTo(0);
    }

    /// <summary>Moves the clock a second at a time until <paramref name="condition"/> holds.</summary>
    static async Task Stepping(FakeTimeProvider time, Func<bool> condition) =>
        await WaitHarness.PollUntilAsync(() => {
            if (condition()) return true;

            time.Advance(TimeSpan.FromSeconds(1));

            return condition();
        });

    /// <summary>A subagent's transcript is its own source, filed under its session's directory.</summary>
    [Test]
    public async Task A_terminal_subagent_is_recorded_as_its_own_source() {
        await using var f = new Fixture();
        var parent = f.Transcript();
        var child  = ClaudeSubagentFiles.TranscriptPath(parent, "a1b2c3");
        Directory.CreateDirectory(Path.GetDirectoryName(child)!);
        await File.WriteAllTextAsync(child, "{}\n");

        await f.HandOverAsync(f.Source(parent));
        await Assert.That(await f.HandOverAsync(f.Source(child) with { SubagentId = "a1b2c3" })).IsEqualTo(RecordingIpc.Recording);

        await Assert.That(f.Recorder.ActiveKeys).IsEquivalentTo([Session, $"{Session}-a1b2c3"]);
    }

    /// <summary>A session-end hook finishes the source as it would a hosted one, and the claim goes with it.</summary>
    [Test]
    public async Task A_session_end_finishes_a_terminal_source() {
        await using var f = new Fixture();
        await f.HandOverAsync(f.Source());

        await Assert.That(await f.FinishAsync(Session)).IsEqualTo(RecordingIpc.Finished);

        await Assert.That(f.Recorder.ActiveKeys).IsEmpty();
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(f.Transport.DrainCompletes).IsEqualTo(1);
    }

    [Test]
    public async Task A_cursor_terminal_hook_is_recorded_under_a_terminal_claim() {
        await using var f = new Fixture();
        var transcript = f.CursorTranscript();

        await Assert.That(await f.HandOverAsync(f.CursorSource(transcript))).IsEqualTo(RecordingIpc.Recording);

        await WaitHarness.PollUntilAsync(() => f.Transport.Batches.Count > 0);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.DaemonFresh);
        await Assert.That(f.Claims.IsHosted(Session)).IsFalse();
        await Assert.That(f.Listed.Single()).IsEqualTo(new RecordedSource(null, Session, null, CanonicalPath.Resolve(transcript), "cursor", "/repo", false, Process: Claude));
    }

    /// <summary>The desktop app keeps its transcripts under its own directory, and writes one only when the first turn ends,
    /// so a hook hands over a file that is not there yet.</summary>
    [Test]
    public async Task A_desktop_transcript_is_recorded_once_it_is_written() {
        await using var f = new Fixture();
        var relative   = Path.Combine(".grok", "agent-host-daemon", "projects", "Users-me-repo", "agent-transcripts", Dashed, $"{Dashed}.jsonl");
        var transcript = Path.Combine(f.Config.Home.Path, relative);

        await Assert.That(await f.HandOverAsync(f.CursorSource(transcript))).IsEqualTo(RecordingIpc.Recording);
        await Assert.That(f.Transport.Batches).IsEmpty();

        f.CursorTranscript(relative);

        await WaitHarness.PollUntilAsync(() => f.Transport.Batches.Count > 0);
    }

    /// <summary>Only a session's own file under this daemon's Cursor projects is that session's transcript.</summary>
    [Test]
    [Arguments("flat")]
    [Arguments("other-directory")]
    [Arguments("not-agent-transcripts")]
    [Arguments("no-workspace")]
    [Arguments("outside-projects")]
    [Arguments("claude-projects")]
    public async Task A_cursor_transcript_not_filed_as_its_sessions_own_is_refused(string layout) {
        await using var f = new Fixture();
        var file = $"{Dashed}.jsonl";
        var transcript = layout == "claude-projects" ? f.Transcript() : f.CursorTranscript(layout switch {
            "flat"                  => Path.Combine(".cursor", "projects", "Users-me-repo", "agent-transcripts", file),
            "other-directory"       => Path.Combine(".cursor", "projects", "Users-me-repo", "agent-transcripts", "other", file),
            "not-agent-transcripts" => Path.Combine(".cursor", "projects", "Users-me-repo", "chats", Dashed, file),
            "no-workspace"          => Path.Combine(".cursor", "projects", "agent-transcripts", Dashed, file),
            _                       => Path.Combine("notes", "Users-me-repo", "agent-transcripts", Dashed, file),
        });

        await Assert.That(await f.HandOverAsync(f.CursorSource(transcript))).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
    }

    /// <summary>A Cursor subagent's transcript names nothing of its parent, so its source stays with a watcher.</summary>
    [Test]
    public async Task A_cursor_subagent_is_refused() {
        await using var f = new Fixture();

        await Assert.That(await f.HandOverAsync(f.CursorSource() with { SubagentId = "a1b2c3" })).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read($"{Session}-a1b2c3")).IsEqualTo(RecorderClaimState.None);
    }

    /// <summary>Cursor's session-end hook names no process, and its source finishes as Claude's does: the final drain,
    /// then the claim goes, ahead of the backfill and end post the hook makes after it.</summary>
    [Test]
    public async Task Cursor_session_end_finishes_through_the_daemon() {
        await using var f = new Fixture();
        await f.HandOverAsync(f.CursorSource());
        await WaitHarness.PollUntilAsync(() => f.Transport.Batches.Count > 0);

        await Assert.That(await f.FinishAsync(Session)).IsEqualTo(RecordingIpc.Finished);

        await Assert.That(f.Recorder.ActiveKeys).IsEmpty();
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.None);
        await Assert.That(f.Transport.DrainCompletes).IsEqualTo(1);
        await Assert.That(f.Listed).IsEmpty();
    }

    /// <summary>A Claude process that exits with no session-end hook still ends its source, as an agent's exit ends a
    /// hosted one. The claim stays through the grace its end waits out, so a late hook still finds the source here.</summary>
    [Test]
    public async Task A_terminal_source_whose_process_exits_is_finished() {
        await using var f = new Fixture();
        await f.HandOverAsync(f.Source());
        await WaitHarness.PollUntilAsync(() => f.Transport.Batches.Count > 0);

        f.Exited = true;
        f.Recorder.FinishExitedProcesses();

        await WaitHarness.PollUntilAsync(() => f.Recorder.ActiveKeys.Count == 0 && f.Transport.DrainCompletes == 1);
        await Assert.That(f.Claims.Read(Session)).IsEqualTo(RecorderClaimState.DaemonFresh);
        await Assert.That(await f.FinishAsync(Session)).IsEqualTo(RecordingIpc.Finished);
    }

    /// <summary>The hook names the process it runs under, and one from another process than the one that exited is a
    /// resumed run's, whose lines came after the exit's drain: they are drained for it.</summary>
    [Test]
    public async Task A_finish_from_another_process_after_the_exit_drains_the_resumed_runs_lines() {
        await using var f = new Fixture();
        var transcript = f.Transcript();
        await f.HandOverAsync(f.Source(transcript));
        await WaitHarness.PollUntilAsync(() => f.Transport.Batches.Count > 0);

        f.Exited = true;
        f.Recorder.FinishExitedProcesses();
        await WaitHarness.PollUntilAsync(() => f.Recorder.AwaitsEnd(Session));
        await File.AppendAllTextAsync(transcript, """{"type":"user","message":{"content":"And the tests"}}""" + "\n");

        await Assert.That(await f.FinishAsync(Session, new ProcessIncarnation(4343, "test:resumed"))).IsEqualTo(RecordingIpc.Finished);
        await Assert.That(f.Transport.Batches.Any(batch => batch.LineNumbers.Contains(1))).IsTrue();
    }

    /// <summary>The previous daemon left the source and this one hasn't picked it up: the host would return at once for a
    /// key it doesn't hold, and a finish answered from that would tell the hook a drain happened that didn't.</summary>
    [Test]
    public async Task A_finish_for_a_claimed_source_not_yet_picked_up_is_not_held() {
        await using var f = new Fixture();
        var source = new RecordedSource(null, Session, null, f.Transcript(), "claude", "/repo", false, Process: Claude);
        new RecordedSourceList(f.Config.Store.StateDirectory(f.Config.Name), NullLogger.Instance).TryAdd(source);
        Directory.CreateDirectory(f.WatcherDir);
        f.Claims.TryTake(Session, f.Config.Name, isHosted: false);

        await Assert.That(await f.FinishAsync(Session)).IsEqualTo(RecordingIpc.NotHeld);
        await Assert.That(f.Transport.DrainCompletes).IsEqualTo(0);
    }
}
