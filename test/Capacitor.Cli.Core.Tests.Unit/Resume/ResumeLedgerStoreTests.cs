using System.Diagnostics.CodeAnalysis;
using Capacitor.Cli.Core.LocalIpc;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core.Resume;
using Microsoft.Extensions.Time.Testing;

[assembly: SuppressMessage("Naming", "CA1716", Scope = "namespace", Target = "~N:Capacitor.Cli.Core.Tests.Unit.Resume", Justification = "The namespace mirrors the Resume directory it tests.")]

namespace Capacitor.Cli.Core.Tests.Unit.Resume;

public partial class ResumeLedgerStoreTests {
    static readonly DateTimeOffset T0 = new(2026, 10, 17, 8, 0, 0, TimeSpan.Zero);

    static ResumeLedgerEntry Entry(string agentId, int schema = ResumeLedgerEntry.CurrentSchemaVersion) => new(
        schema, agentId, "daemon-1", T0, T0, "claude", "pty", "session-1", "vendor-1",
        new ResumeLaunchDescriptor(
            "do it", "opus", "high", "/repo", "/repo/wt", WorkLocation.OwnedWorktree, "sub/dir", "sandbox", "never",
            "preset", "/mcp.json", "title", true, "server", "user-1", "User One", "owner", "2026-10-17T08:00:00Z",
            "flow-1", "reviewer", WorktreeBranch: "capacitor/wt", WorktreeIsStandalone: false, WorktreeSourceRepo: "/repo",
            PermissionMode: "plan", InactivityBoundSeconds: 600,
            AccountDirectory: "/home/u/.claude-work", AccountId: "a1b2", WorktreeOwnsBranch: false, AccountLabel: "Work"),
        ResumeState.Running, 2, "err", "pred-1", T0.AddMinutes(1), DaemonInstanceId: "instance-1", AwaitingInput: true);

    [Test]
    public async Task Write_then_TryRead_round_trips_every_field() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        var       entry = Entry("agent-1");

        store.Write(entry);

        await Assert.That(store.TryRead("agent-1")).IsEqualTo(entry);
    }

    [Test]
    public async Task Inherited_agent_ids_round_trip_as_a_list() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");

        store.Write(Entry("agent-2") with { InheritedAgentIds = ["agent-0", "agent-1"] });

        await Assert.That(store.TryRead("agent-2")!.InheritedAgentIds).IsEquivalentTo(["agent-0", "agent-1"]);
    }

    [Test]
    public async Task An_entry_written_before_the_instance_worktree_permission_and_waiting_fields_reads_them_as_null() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));
        var path = store.EntryPath("agent-1");
        var json = NewerMembers().Replace(File.ReadAllText(path), "");
        await Assert.That(json).DoesNotContain("worktree_branch");
        await Assert.That(json).DoesNotContain("permission_mode");
        await Assert.That(json).DoesNotContain("inactivity_bound_seconds");
        await Assert.That(json).DoesNotContain("account_id");
        await Assert.That(json).DoesNotContain("awaiting_input");
        File.WriteAllText(path, json);

        var read = store.TryRead("agent-1")!;

        await Assert.That(read.DaemonInstanceId).IsNull();
        await Assert.That(read.Launch.WorktreeBranch).IsNull();
        await Assert.That(read.Launch.WorktreeIsStandalone).IsNull();
        await Assert.That(read.Launch.WorktreeSourceRepo).IsNull();
        await Assert.That(read.Launch.PermissionMode).IsNull();
        await Assert.That(read.Launch.InactivityBoundSeconds).IsNull();
        await Assert.That(read.AwaitingInput).IsNull();
        await Assert.That(read.Launch.AccountDirectory).IsNull();
        await Assert.That(read.Launch.AccountId).IsNull();
        await Assert.That(read.Launch.WorktreeOwnsBranch).IsNull();
        await Assert.That(read.Launch.AccountLabel).IsNull();
    }

    [Test]
    public async Task Context_tools_round_trip_and_an_entry_without_them_reads_them_as_null() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        var       entry = Entry("agent-1");

        store.Write(entry with { Launch = entry.Launch with { ContextTools = ["read_log"] } });
        await Assert.That(store.TryRead("agent-1")!.Launch.ContextTools!).IsEquivalentTo(["read_log"]);

        var path = store.EntryPath("agent-1");
        var json = File.ReadAllText(path).Replace(",\"context_tools\":[\"read_log\"]", "", StringComparison.Ordinal);
        await Assert.That(json).DoesNotContain("context_tools");
        File.WriteAllText(path, json);

        await Assert.That(store.TryRead("agent-1")!.Launch.ContextTools).IsNull();
    }

    [Test]
    public async Task Write_persists_enums_as_strings() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));

        var json = File.ReadAllText(store.EntryPath("agent-1"));

        await Assert.That(json).Contains("\"state\":\"running\"");
        await Assert.That(json).Contains("\"work\":\"OwnedWorktree\"");
    }

    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task Write_keeps_the_directory_and_entry_owner_only() {
        Skip.When(OperatingSystem.IsWindows(), "Unix file modes only");

        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));

        await Assert.That(File.GetUnixFileMode(tmp.Store.ResumeDirectory("d1")))
            .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await Assert.That(File.GetUnixFileMode(store.EntryPath("agent-1")))
            .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Test]
    public async Task Delete_removes_entry_and_ring_and_reports_absence() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));
        File.WriteAllText(store.RingPath("agent-1"), "ring");

        await Assert.That(store.Delete("agent-1")).IsTrue();
        await Assert.That(store.Delete("agent-1")).IsFalse();
        await Assert.That(File.Exists(store.EntryPath("agent-1"))).IsFalse();
        await Assert.That(File.Exists(store.RingPath("agent-1"))).IsFalse();
    }

    /// <summary>Every holder of an entry's lock must lock the same file; a delete that unlinked it would let
    /// a later opener lock a fresh file while an earlier holder still holds the old one.</summary>
    [Test]
    public async Task Delete_keeps_the_entry_lock_file() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));

        store.Delete("agent-1");

        await Assert.That(File.Exists(ResumeEntryLock.PathFor(store.EntryPath("agent-1")))).IsTrue();
    }

    /// <summary>A delete waits out a locked update in progress, so the update cannot write back the
    /// entry the delete removed.</summary>
    [Test]
    public async Task Delete_waits_for_a_locked_update_and_leaves_no_entry() {
        using var tmp     = new TempDaemonStore();
        var       store   = ResumeLedgerStore.For(tmp.Store, "d1");
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.Write(Entry("agent-1"));

        var update = Task.Run(() => store.TryUpdateUnderLock("agent-1", entry => {
            reading.Set();
            release.Wait();
            return entry with { LastError = "stamped" };
        }, TimeSpan.FromSeconds(5)));
        reading.Wait();
        var delete = Task.Run(() => store.Delete("agent-1"));
        await Task.Delay(100);
        release.Set();
        await Task.WhenAll(update, delete);

        await Assert.That(store.TryRead("agent-1")).IsNull();
    }

    [Test]
    public async Task TryRead_quarantines_an_unparseable_file() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        var       stem  = ResumeLedgerStore.FileStem("agent-1");
        tmp.CreateFile($"d1/resume/{stem}.json", "{not json");

        await Assert.That(store.TryRead("agent-1")).IsNull();
        await Assert.That(File.Exists(store.EntryPath("agent-1") + ".corrupt")).IsTrue();
    }

    /// <summary>An entry a newer writer added a value to is still that writer's record: a reader that cannot bind it
    /// leaves it in place, so the daemon that wrote it can still keep or resume its agent.</summary>
    [Test]
    public async Task TryRead_leaves_a_well_formed_entry_it_cannot_bind_in_place() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));
        var path = store.EntryPath("agent-1");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"work\":\"OwnedWorktree\"", "\"work\":\"Teleported\"", StringComparison.Ordinal));

        await Assert.That(store.TryRead("agent-1")).IsNull();
        await Assert.That(store.ReadAll()).IsEmpty();
        await Assert.That(File.Exists(path)).IsTrue();
        await Assert.That(File.Exists(path + ".corrupt")).IsFalse();
    }

    /// <summary>Hooks and watchers can run a kcap older than the daemon, and one that cannot bind a value reads the entry
    /// as absent: the shared location, added after the others, must stay bindable by a reader that predates it.</summary>
    [Test]
    public async Task A_shared_entry_binds_for_a_reader_that_predates_the_shared_location() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        var       entry = Entry("agent-1");
        store.Write(entry with { Launch = entry.Launch with { Work = WorkLocation.Shared } });

        var json = File.ReadAllText(store.EntryPath("agent-1"));

        await Assert.That(store.TryRead("agent-1")!.Launch.Work).IsEqualTo(WorkLocation.Shared);
        await Assert.That(System.Text.Json.JsonSerializer.Deserialize<OlderReaderEntry>(json, OlderReaderOptions)!.Launch.Work)
            .IsEqualTo((OlderWorkLocation) WorkLocation.Shared);
    }

    enum OlderWorkLocation { BorrowedCwd, OwnedWorktree, InPlace }

    sealed record OlderReaderLaunch(OlderWorkLocation Work);

    sealed record OlderReaderEntry(string AgentId, OlderReaderLaunch Launch);

    static readonly System.Text.Json.JsonSerializerOptions OlderReaderOptions = new() {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
        Converters           = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        TypeInfoResolver     = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    [Test]
    public async Task ReadAll_ignores_unknown_members() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));
        var path = store.EntryPath("agent-1");
        File.WriteAllText(path, File.ReadAllText(path).Replace("{", "{\"future\":1,", StringComparison.Ordinal));

        var all = store.ReadAll();

        await Assert.That(all.Count).IsEqualTo(1);
        await Assert.That(all[0]).IsEqualTo(Entry("agent-1"));
    }

    [Test]
    public async Task Newer_schema_reads_as_interrupted_with_reason() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1", schema: 2));

        var read = store.TryRead("agent-1");

        await Assert.That(read!.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(read.LastError).IsEqualTo("ledger_newer_than_daemon");
    }

    [Test]
    public async Task MarkInterrupted_rewrites_matching_entries_only() {
        using var tmp   = new TempDaemonStore();
        var       clock = new FakeTimeProvider(T0.AddHours(1));
        var       store = ResumeLedgerStore.For(tmp.Store, "d1", clock);
        store.Write(Entry("agent-1"));
        store.Write(Entry("agent-2"));

        var changed = store.MarkInterrupted("boom", e => e.AgentId == "agent-1");

        var one = store.TryRead("agent-1")!;
        var two = store.TryRead("agent-2")!;
        await Assert.That(changed).IsEqualTo(1);
        await Assert.That(one.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(one.LastError).IsEqualTo("boom");
        await Assert.That(one.UpdatedAt).IsEqualTo(T0.AddHours(1));
        await Assert.That(two).IsEqualTo(Entry("agent-2"));
    }

    [Test]
    public async Task MarkInterrupted_keeps_the_reason_of_an_entry_already_interrupted() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1", new FakeTimeProvider(T0.AddHours(1)));
        var       entry = Entry("agent-1") with { State = ResumeState.Interrupted, LastError = "too_old" };
        store.Write(entry);

        var changed = store.MarkInterrupted("stopped_by_operator");

        await Assert.That(changed).IsEqualTo(0);
        await Assert.That(store.TryRead("agent-1")).IsEqualTo(entry);
    }

    [Test]
    public async Task MarkInterrupted_leaves_a_newer_schema_file_untouched() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1", new FakeTimeProvider(T0.AddHours(1)));
        store.Write(Entry("agent-1", schema: ResumeLedgerEntry.CurrentSchemaVersion + 1));
        var before = await File.ReadAllBytesAsync(store.EntryPath("agent-1"));

        var changed = store.MarkInterrupted("stopped_by_operator");

        await Assert.That(changed).IsEqualTo(0);
        await Assert.That(await File.ReadAllBytesAsync(store.EntryPath("agent-1"))).IsEquivalentTo(before);
    }

    [Test]
    public async Task FindByAgentId_scans_every_daemon_directory() {
        using var tmp = new TempDaemonStore();
        tmp.CreateFile($"first/resume/{ResumeLedgerStore.FileStem("agent-1")}.json", "{not json");
        ResumeLedgerStore.For(tmp.Store, "second").Write(Entry("agent-1"));

        var found = ResumeLedgerStore.FindByAgentId(tmp.Store, "agent-1");

        await Assert.That(found).IsEqualTo(Entry("agent-1"));
        await Assert.That(ResumeLedgerStore.FindByAgentId(tmp.Store, "missing")).IsNull();
    }

    [Test]
    public async Task Participant_entries_are_invisible_to_the_interactive_store() {
        using var tmp = new TempDaemonStore();

        ResumeLedgerStore.ParticipantsFor(tmp.Store, "d1").Write(Entry("agent-1"));

        await Assert.That(ResumeLedgerStore.For(tmp.Store, "d1").ReadAll()).IsEmpty();
        await Assert.That(ResumeLedgerStore.ParticipantsFor(tmp.Store, "d1").ReadAll().Select(e => e.AgentId)).IsEquivalentTo(["agent-1"]);
    }

    [Test]
    public async Task FindByAgentId_sees_a_participant_entry() {
        using var tmp = new TempDaemonStore();

        ResumeLedgerStore.ParticipantsFor(tmp.Store, "d1").Write(Entry("agent-1"));

        await Assert.That(ResumeLedgerStore.FindByAgentId(tmp.Store, "agent-1")?.AgentId).IsEqualTo("agent-1");
    }

    [Test]
    public async Task Participant_and_fence_fields_round_trip() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.ParticipantsFor(tmp.Store, "d1");
        var certification = new ReviewerCertificationRequirement("claude", ">=2.1.0", "claude-v3", "rev-1", "", "");
        var participant = new ParticipantResume(
            LaunchKind.ReviewFlow, ["kcap-flow-result"], ["Read"], certification, 42, 90_000, "round 2: look again", T0.AddMinutes(3));

        store.Write(Entry("agent-1") with {
            Participant = participant, RunEpoch = "epoch-2", LaunchEpoch = "epoch-1",
            EndCommittedAt = T0.AddMinutes(4), EndCommittedEpoch = "epoch-2"
        });

        var read = store.TryRead("agent-1")!;

        await Assert.That(read.RunEpoch).IsEqualTo("epoch-2");
        await Assert.That(read.LaunchEpoch).IsEqualTo("epoch-1");
        await Assert.That(read.EndCommittedAt).IsEqualTo(T0.AddMinutes(4));
        await Assert.That(read.EndCommittedEpoch).IsEqualTo("epoch-2");
        await Assert.That(read.Participant!.Kind).IsEqualTo(LaunchKind.ReviewFlow);
        await Assert.That(read.Participant.McpAllowlist!).IsEquivalentTo(["kcap-flow-result"]);
        await Assert.That(read.Participant.Tools!).IsEquivalentTo(["Read"]);
        await Assert.That(read.Participant.Certification).IsEqualTo(certification);
        await Assert.That(read.Participant.ActivitySeq).IsEqualTo(42UL);
        await Assert.That(read.Participant.AgeMs).IsEqualTo(90_000UL);
        await Assert.That(read.Participant.LastRoundInput).IsEqualTo("round 2: look again");
        await Assert.That(read.Participant.LastRoundAt).IsEqualTo(T0.AddMinutes(3));
    }

    [Test]
    public async Task An_entry_written_without_the_participant_and_fence_fields_reads_them_as_null() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");

        store.Write(Entry("agent-1"));
        var json = File.ReadAllText(store.EntryPath("agent-1"));
        await Assert.That(json).DoesNotContain("participant\":{");

        var read = store.TryRead("agent-1")!;

        await Assert.That(read.Participant).IsNull();
        await Assert.That(read.RunEpoch).IsNull();
        await Assert.That(read.EndCommittedAt).IsNull();
    }

    [Test]
    public async Task TryUpdateUnderLock_rewrites_the_entry() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));

        var result = store.TryUpdateUnderLock("agent-1", e => e with { RunEpoch = "epoch-9" }, TimeSpan.FromSeconds(1));

        await Assert.That(result).IsEqualTo(LockedUpdate.Written);
        await Assert.That(store.TryRead("agent-1")!.RunEpoch).IsEqualTo("epoch-9");
    }

    [Test]
    public async Task TryUpdateUnderLock_times_out_while_another_holder_has_the_lock() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));
        using var held = ResumeEntryLock.TryAcquire(store.EntryPath("agent-1"), TimeSpan.FromSeconds(1));

        var result = store.TryUpdateUnderLock("agent-1", e => e with { RunEpoch = "epoch-9" }, TimeSpan.FromMilliseconds(50));

        await Assert.That(held).IsNotNull();
        await Assert.That(result).IsEqualTo(LockedUpdate.LockTimeout);
        await Assert.That(store.TryRead("agent-1")!.RunEpoch).IsNull();
    }

    [Test]
    public async Task TryUpdateUnderLock_reports_a_missing_entry_and_a_declined_change() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("agent-1"));

        await Assert.That(store.TryUpdateUnderLock("missing", e => e, TimeSpan.FromSeconds(1))).IsEqualTo(LockedUpdate.NoEntry);
        await Assert.That(store.TryUpdateUnderLock("agent-1", _ => null, TimeSpan.FromSeconds(1))).IsEqualTo(LockedUpdate.Unchanged);
    }

    /// <summary>A reader that keeps opening the entry is on it at the moment of some of these replaces, and none may
    /// cost its write.</summary>
    [Test]
    public async Task Every_write_lands_though_a_reader_keeps_opening_the_entry() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("a1"));

        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() => {
            while (!stop.IsCancellationRequested) store.TryRead("a1");
        });

        try {
            for (var i = 1; i <= 100; i++) {
                var replacement = Entry("a1") with { UpdatedAt = DateTimeOffset.UnixEpoch.AddDays(i) };
                store.Write(replacement);
                await Assert.That(store.TryRead("a1")!.UpdatedAt).IsEqualTo(replacement.UpdatedAt);
            }
        } finally {
            await stop.CancelAsync();
            await reader;
        }
    }

    /// <summary>The mark waits for a holder and reads afresh, so a snapshot from before the holder's update cannot
    /// replace it.</summary>
    [Test]
    public async Task MarkInterrupted_keeps_an_update_a_lock_holder_was_writing() {
        using var tmp   = new TempDaemonStore();
        var       store = ResumeLedgerStore.For(tmp.Store, "d1");
        store.Write(Entry("a1"));
        var committed = DateTimeOffset.UnixEpoch.AddDays(1);

        Task<int> mark;
        using (ResumeEntryLock.TryAcquire(store.EntryPath("a1"), TimeSpan.FromSeconds(1))) {
            mark = Task.Run(() => store.MarkInterrupted("stopped"));
            await Task.Delay(100);
            store.Write(Entry("a1") with { EndCommittedAt = committed });
        }

        await Assert.That(await mark).IsEqualTo(1);
        var entry = store.TryRead("a1")!;
        await Assert.That(entry.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(entry.EndCommittedAt).IsEqualTo(committed);
    }

    /// <summary>A write without the lock could lose what its holder commits, and an unmarked entry resumes at the next
    /// start, so the failure names it, after the other entries are marked.</summary>
    [Test]
    public async Task MarkInterrupted_marks_the_rest_and_reports_an_entry_whose_lock_stays_held() {
        using var tmp   = new TempDaemonStore();
        var       store = new ResumeLedgerStore(tmp.Store.ResumeDirectory("d1")) { MarkLockWait = TimeSpan.FromMilliseconds(100) };
        store.Write(Entry("held"));
        store.Write(Entry("free"));
        var before = store.TryRead("held")!.State;

        using (ResumeEntryLock.TryAcquire(store.EntryPath("held"), TimeSpan.FromSeconds(1))) {
            var failure = await Assert.That(() => store.MarkInterrupted("stopped")).Throws<IOException>();
            await Assert.That(failure!.Message).Contains("held");
        }

        await Assert.That(store.TryRead("held")!.State).IsEqualTo(before);
        await Assert.That(store.TryRead("free")!.State).IsEqualTo(ResumeState.Interrupted);
    }

    [GeneratedRegex(",\"(daemon_instance_id|worktree_branch|worktree_is_standalone|worktree_source_repo|permission_mode|inactivity_bound_seconds|awaiting_input|account_directory|account_id|worktree_owns_branch|account_label)\":(\"[^\"]*\"|true|false|[0-9]+)")]
    private static partial Regex NewerMembers();
}
