using Capacitor.App.Services;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;

namespace Capacitor.App.Tests.Unit.Services;

public class AgentResumeCheckTests {
    const string Name = "daemon-a";

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    readonly FakeDaemonClientService _service = new();

    AgentResumeCheck Check() => new(Daemons.Store, Name, _service.Status, TimeProvider.System, _service.Snapshots);

    void Write(string id, ResumeState state) => ResumeLedgerStore.For(Daemons.Store, Name).Write(ResumeLedgerEntries.For(id, state));

    void Attach(params AgentStatusDto[] agents) {
        _service.StatusSubject.OnNext(new AttachStatus(AttachState.Connected, null, []));
        _service.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap() with { Agents = [.. agents] });
    }

    void WriteTitled(string id, ResumeState state, DateTimeOffset updatedAt) {
        var entry = ResumeLedgerEntries.For(id, state);
        ResumeLedgerStore.For(Daemons.Store, Name).Write(entry with { UpdatedAt = updatedAt, Launch = entry.Launch with { Title = id } });
    }

    static AgentStatusDto Agent(string id, string status = "Running", string kind = "agent") =>
        new(id, kind, "claude", "/src/repo", status, null, null, null, DateTime.UnixEpoch, null, null, Title: id);

    /// The next start tries every entry that is not interrupted, so only an interrupted or missing one is lost.
    [Test]
    [Arguments(ResumeState.Resuming, false)]
    [Arguments(ResumeState.Running, false)]
    [Arguments(ResumeState.Interrupted, true)]
    [Arguments(null, true)]
    public async Task An_agent_is_lost_when_no_entry_will_bring_it_back(ResumeState? after, bool lost) {
        Attach(Agent("a"));
        using var check = Check();
        check.BeforeStop();
        if (after is { } state) Write("a", state);

        var result = check.AfterStop();

        await Assert.That(result.Names).IsEquivalentTo(lost ? ["a"] : Array.Empty<string>());
        await Assert.That(result.Certain).IsTrue();
    }

    [Test]
    public async Task An_agent_that_was_not_running_is_not_reported() {
        Attach(Agent("old", "Interrupted"), Agent("done", "Completed"));
        using var check = Check();
        check.BeforeStop();

        await Assert.That(check.AfterStop().Names).IsEmpty();
    }

    /// Its flow may still resume a parked reviewer, which leaves no entry.
    [Test]
    public async Task A_reviewer_without_an_entry_is_reported_as_uncertain() {
        Attach(Agent("r", kind: "review-flow"));
        using var check = Check();
        check.BeforeStop();

        var result = check.AfterStop();

        await Assert.That(result.Names).IsEquivalentTo(["r"]);
        await Assert.That(result.Certain).IsFalse();
    }

    [Test]
    public async Task A_retry_with_the_daemon_gone_still_reports_what_the_first_attempt_ended() {
        Attach(Agent("a"));
        using var check = Check();
        check.BeforeStop();
        Write("a", ResumeState.Interrupted);
        _service.StatusSubject.OnNext(new AttachStatus(AttachState.Unreachable, "daemon_unreachable", null));

        check.BeforeStop();

        await Assert.That(check.AfterStop().Names).IsEquivalentTo(["a"]);
    }

    [Test]
    [Arguments(ResumeState.Running)]
    [Arguments(ResumeState.Resuming)]
    public async Task Without_an_attached_daemon_the_records_say_what_was_running(ResumeState before) {
        Write("a", before);
        using var check = Check();
        check.BeforeStop();
        Write("a", ResumeState.Interrupted);

        await Assert.That(check.AfterStop().Names).IsEquivalentTo(["Claude Code in repo"]);
    }

    /// The daemon outlived the first attempt, which had already interrupted one agent; another ended on its own since.
    [Test]
    public async Task A_retry_with_the_daemon_attached_still_reports_what_the_first_attempt_interrupted() {
        Attach(Agent("lost"), Agent("ended"), Agent("kept"));
        using var check = Check();
        check.BeforeStop();
        Write("lost", ResumeState.Interrupted);
        Write("kept", ResumeState.Running);
        Attach(Agent("lost", "Interrupted"), Agent("kept"));

        check.BeforeStop();
        Write("kept", ResumeState.Resuming);

        await Assert.That(check.AfterStop().Names).IsEquivalentTo(["lost"]);
    }

    [Test]
    public async Task An_agent_launched_after_the_last_snapshot_is_still_reported() {
        Attach();
        WriteTitled("older", ResumeState.Interrupted, DateTimeOffset.UnixEpoch);
        using var check = Check();
        check.BeforeStop();
        WriteTitled("new", ResumeState.Interrupted, DateTimeOffset.UtcNow);

        var result = check.AfterStop();

        await Assert.That(result.Names).IsEquivalentTo(["new"]);
        await Assert.That(result.Certain).IsTrue();
    }

    /// Records that cannot be read before the stop must not pass for nothing running.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Unreadable_records_before_the_stop_leave_the_result_uncertain(bool readableAfter) {
        // An exclusive hold fails the read on every platform.
        Write("held", ResumeState.Running);
        var held = new FileStream(ResumeLedgerStore.For(Daemons.Store, Name).EntryPath("held"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        await using var release = held;
        using var check = Check();
        check.BeforeStop();
        if (readableAfter) {
            await held.DisposeAsync();
            WriteTitled("new", ResumeState.Interrupted, DateTimeOffset.UtcNow);
            WriteTitled("older", ResumeState.Interrupted, DateTimeOffset.UnixEpoch);
        }

        var result = check.AfterStop();

        await Assert.That(result.Certain).IsFalse();
        await Assert.That(result.Names).IsEquivalentTo(readableAfter ? ["new"] : Array.Empty<string>());
    }
}
