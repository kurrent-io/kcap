using System.Runtime.Versioning;
using Capacitor.Cli.Core.SharedWorkspaces;
using Capacitor.Cli.Daemon.Services.SharedWorkspaces;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services.SharedWorkspaces;

public class SharedWorkspaceHoldsTests {
    [TempDir] public required TempDir Tmp { get; init; }

    FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));

    SharedWorkspaceHolds Loaded() {
        var holds = new SharedWorkspaceHolds(Tmp.Path, Time);
        holds.Load();
        return holds;
    }

    [Test]
    public async Task Holds_survive_a_new_instance() {
        var a = Loaded();
        a.Adopt("g1", Tmp.CreateDir("w"), "host");
        a.AddHolder("g1", "guest");

        var b = new SharedWorkspaceHolds(Tmp.Path, Time);

        await Assert.That(b.Load()).IsTrue();
        await Assert.That(b.Find("g1")!.Agents).IsEquivalentTo(["host", "guest"]);
        await Assert.That(b.IsHeld(Tmp.PathTo("w"))).IsTrue();
    }

    [Test]
    public async Task A_missing_store_reads_as_known_and_empty() {
        var holds = new SharedWorkspaceHolds(Tmp.Path, Time);

        await Assert.That(holds.Load()).IsTrue();
        await Assert.That(holds.HeldPaths()).IsEmpty();
    }

    [Test]
    public async Task An_unreadable_store_reads_as_unknown_not_empty() {
        Tmp.CreateFile(SharedWorkspaceHolds.FileName, "{not json");

        await Assert.That(new SharedWorkspaceHolds(Tmp.Path, Time).Load()).IsFalse();
    }

    /// <summary>A write after an unreadable load must not turn the unknown holds into a known-empty set,
    /// or the next boot would sweep what the lost file held.</summary>
    [Test]
    public async Task An_unreadable_store_stays_unknown_after_a_write() {
        Tmp.CreateFile(SharedWorkspaceHolds.FileName, "{not json");
        Loaded().Adopt("g1", Tmp.CreateDir("w"), "host");

        var next = new SharedWorkspaceHolds(Tmp.Path, Time);

        await Assert.That(next.Load()).IsFalse();
        await Assert.That(next.IsHeld(Tmp.PathTo("w"))).IsTrue();
    }

    [Test]
    public async Task Adopting_twice_is_one_hold() {
        var holds = Loaded();
        var w     = Tmp.CreateDir("w");
        holds.Adopt("g1", w, "host");
        holds.Adopt("g1", w, "host");

        await Assert.That(holds.Find("g1")!.Agents).IsEquivalentTo(["host"]);
        await Assert.That(holds.HeldPaths()).Count().IsEqualTo(1);
    }

    [Test]
    public async Task A_path_is_found_through_a_symlinked_spelling() {
        var holds = Loaded();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");
        Directory.CreateSymbolicLink(Tmp.PathTo("link"), Tmp.PathTo("w"));

        await Assert.That(holds.FindByPath(Tmp.PathTo("link"))?.WorkspaceId).IsEqualTo("g1");
    }

    [Test]
    public async Task The_last_holder_leaving_after_release_empties_the_hold() {
        var holds = Loaded();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");
        holds.AddHolder("g1", "guest");

        var released = holds.ReleaseWorkspace("g1");

        await Assert.That(released!.WorkspaceHeld).IsFalse();
        await Assert.That(released.Agents).IsNotEmpty();
        await Assert.That(holds.RemoveHolder("host")).IsNull();
        await Assert.That(holds.RemoveHolder("guest")?.WorkspaceId).IsEqualTo("g1");
        await Assert.That(holds.IsHeld(Tmp.PathTo("w"))).IsFalse();
    }

    [Test]
    public async Task Agents_leaving_a_held_workspace_do_not_empty_it() {
        var holds = Loaded();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");

        await Assert.That(holds.RemoveHolder("host")).IsNull();
        await Assert.That(holds.IsHeld(Tmp.PathTo("w"))).IsTrue();
    }

    [Test]
    public async Task Releasing_an_unknown_workspace_answers_null() =>
        await Assert.That(Loaded().ReleaseWorkspace("nope")).IsNull();

    [Test]
    public async Task A_finished_workspace_answers_its_outcome_and_holds_nothing() {
        var holds = Loaded();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");

        holds.Finish("g1", SharedWorkspaceOutcomes.KeptUnsaved);

        await Assert.That(holds.Find("g1")!.FinalOutcome).IsEqualTo(SharedWorkspaceOutcomes.KeptUnsaved);
        await Assert.That(holds.IsHeld(Tmp.PathTo("w"))).IsFalse();
        await Assert.That(new SharedWorkspaceHolds(Tmp.Path, Time).Find("g1")!.FinalOutcome).IsEqualTo(SharedWorkspaceOutcomes.KeptUnsaved);
    }

    [Test]
    public async Task Finishing_a_finished_workspace_keeps_its_first_outcome() {
        var holds = Loaded();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");
        holds.Finish("g1", SharedWorkspaceOutcomes.KeptUnsaved);
        var first = holds.Find("g1")!;
        Time.Advance(TimeSpan.FromMinutes(1));

        holds.Finish("g1", SharedWorkspaceOutcomes.Released);

        await Assert.That(holds.Find("g1")).IsEqualTo(first);
    }

    [Test]
    public async Task Adopting_a_finished_workspace_re_arms_it() {
        var holds = Loaded();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");
        holds.Finish("g1", SharedWorkspaceOutcomes.KeptUnsaved);

        var hold = holds.Adopt("g1", Tmp.PathTo("w"), "host");

        await Assert.That(hold.FinalOutcome).IsNull();
        await Assert.That(hold.Agents).IsEquivalentTo(["host"]);
        await Assert.That(new SharedWorkspaceHolds(Tmp.Path, Time).IsHeld(Tmp.PathTo("w"))).IsTrue();
    }

    [Test]
    public async Task Adopting_a_released_workspace_its_guests_still_hold_re_arms_it() {
        var holds = Loaded();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");
        holds.AddHolder("g1", "guest");
        holds.RemoveHolder("host");
        holds.ReleaseWorkspace("g1");

        var hold = holds.Adopt("g1", Tmp.PathTo("w"), "host");

        await Assert.That(hold.WorkspaceHeld).IsTrue();
        await Assert.That(hold.Agents).IsEquivalentTo(["guest", "host"]);
    }

    [Test]
    public async Task Tombstones_are_capped_oldest_first() {
        var holds = Loaded();
        var w     = Tmp.CreateDir("w");
        for (var n = 0; n <= SharedWorkspaceHolds.TombstoneCapacity; n++) {
            holds.Adopt($"g{n}", w, "host");
            holds.Finish($"g{n}", SharedWorkspaceOutcomes.Released);
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        await Assert.That(holds.Find("g0")).IsNull();
        await Assert.That(holds.Find("g1")).IsNotNull();
    }

    /// <summary>A change the file never took is not kept in memory either, so the store answers what a restart reads.</summary>
    [Test]
    [ExcludeOn(OS.Windows)] // the write is failed through the directory's mode
    [UnsupportedOSPlatform("windows")]
    public async Task A_failed_write_leaves_the_holds_as_they_were() {
        var state = Tmp.CreateDir("state");
        var holds = new SharedWorkspaceHolds(state, Time);
        holds.Load();
        holds.Adopt("g1", Tmp.CreateDir("w"), "host");
        var before = holds.Find("g1");

        File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try {
            await Assert.That(() => holds.Adopt("g2", Tmp.CreateDir("w2"), "host2")).Throws<UnauthorizedAccessException>();
            await Assert.That(() => holds.AddHolder("g1", "guest")).Throws<UnauthorizedAccessException>();
            await Assert.That(() => holds.ReleaseWorkspace("g1")).Throws<UnauthorizedAccessException>();
            await Assert.That(() => holds.Finish("g1", SharedWorkspaceOutcomes.Released)).Throws<UnauthorizedAccessException>();
        } finally {
            File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await Assert.That(holds.Find("g2")).IsNull();
        await Assert.That(holds.Find("g1")).IsEqualTo(before);
    }

    [Test]
    public async Task Only_a_readable_store_is_complete() {
        var known = Loaded();
        Tmp.CreateFile(["other", SharedWorkspaceHolds.FileName], "{not json");
        var unknown = new SharedWorkspaceHolds(Tmp.PathTo("other"), Time);

        await Assert.That(known.IsComplete).IsTrue();
        await Assert.That(unknown.IsComplete).IsFalse();
    }
}
