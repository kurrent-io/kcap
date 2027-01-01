using System.Reactive.Linq;
using Capacitor.App.ViewModels;
using DynamicData;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class SessionRailFilterTests {
    static SessionRailViewModel Build(
            FakeAgentDirectory directory, bool scopeLocked = false, RailPreferences? preferences = null,
            Action<RailPreferences>? persist = null) =>
        new(directory, _ => { }, _ => { }, TimeProvider.System, preferences: preferences, persistPreferences: persist, scopeLocked: scopeLocked);

    static AgentRow Row(string id, string vendor) =>
        AgentRow.FromLocal(new(id, "agent", vendor, "/repo", "Running", null, null, null, DateTime.UtcNow, null, null),
            new RepoIdentity("path:/repo", "repo"));

    static string Shown(SessionRailViewModel rail) =>
        string.Join(",", rail.Groups.SelectMany(g => g.Sessions).Select(s => s.Id).Order(StringComparer.Ordinal));

    static RailHarnessOption Option(SessionRailViewModel rail, string vendor) => rail.Harnesses.Single(h => h.Vendor == vendor);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Settings_differ_when_any_control_differs_from_the_defaults() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = Build(directory);
            var raised = 0;
            rail.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SessionRailViewModel.FiltersDiffer)) raised++; };
            await Assert.That(rail.FiltersDiffer).IsFalse();

            rail.Scope = RailScope.Team;
            await Assert.That(rail.FiltersDiffer).IsTrue();
            rail.Scope = RailScope.Mine;
            await Assert.That(rail.FiltersDiffer).IsFalse();

            rail.State = RailState.Live;
            await Assert.That(rail.FiltersDiffer).IsTrue();
            rail.State = RailState.All;
            await Assert.That(rail.FiltersDiffer).IsFalse();

            rail.Grouping = RailGrouping.Date;
            await Assert.That(rail.FiltersDiffer).IsTrue();
            rail.Grouping = RailGrouping.Repository;
            await Assert.That(rail.FiltersDiffer).IsFalse();

            rail.Sort = RailSort.Title;
            await Assert.That(rail.FiltersDiffer).IsTrue();
            rail.Sort = RailSort.LastUpdated;
            await Assert.That(rail.FiltersDiffer).IsFalse();

            rail.Descending = false;
            await Assert.That(rail.FiltersDiffer).IsTrue();
            rail.Descending = true;
            await Assert.That(rail.FiltersDiffer).IsFalse();

            await Assert.That(raised).IsEqualTo(10);
        });
    }

    /// The pills name what changes which sessions are listed; Reset also covers how they are listed.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Only_filters_count_as_active_and_reset_clears_every_setting() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = Build(directory);
            rail.Sort = RailSort.Title;
            await Assert.That(rail.HasActiveFilters).IsFalse();
            await Assert.That(rail.CanResetFilters).IsTrue();

            rail.Scope = RailScope.Team;
            await Assert.That(rail.HasActiveFilters).IsTrue();
            rail.Scope = RailScope.Mine;
            Option(rail, "codex").IsChecked = false;
            await Assert.That(rail.HasActiveFilters).IsTrue();

            rail.ResetFiltersCommand.Execute().Subscribe();
            await Assert.That(rail.HasActiveFilters).IsFalse();
            await Assert.That(rail.CanResetFilters).IsFalse();
            await Assert.That(rail.Sort).IsEqualTo(RailSort.LastUpdated);
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Locked_scope_with_defaults_has_no_custom_settings() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = Build(directory, scopeLocked: true, preferences: RailPreferences.Default with { Scope = RailScope.Team });
            await Assert.That(rail.Scope).IsEqualTo(RailScope.Mine);
            await Assert.That(rail.FiltersDiffer).IsFalse();
        });
    }

    /// A grouping stored as Work item, which older versions wrote, reads as the default Repository and is not a custom setting.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_stored_work_item_grouping_reads_as_repository() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            using var rail = Build(directory, preferences: RailPreferences.Default with { Grouping = RailGrouping.WorkItem });
            await Assert.That(rail.Grouping).IsEqualTo(RailGrouping.Repository);
            await Assert.That(rail.FiltersDiffer).IsFalse();
        });
    }

    /// Unchecking a harness hides its rows; the All row brings every harness back, and from all shown
    /// it hides every one.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Harness_checks_narrow_the_rows_and_all_toggles_every_harness() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([Row("c1", "claude"), Row("x1", "codex"), Row("g1", "grok")]);
            using var rail = Build(directory);
            await Assert.That(rail.AllHarnessesChecked).IsTrue();
            await Assert.That(rail.HarnessLabel).IsEqualTo("All harnesses");
            await Assert.That(rail.HarnessMark).IsNull();

            Option(rail, "codex").IsChecked = false;
            await Assert.That(Shown(rail)).IsEqualTo("c1,g1");
            await Assert.That(rail.AllHarnessesChecked).IsNull();
            await Assert.That(rail.IsHarnessNarrowed).IsTrue();
            await Assert.That(Option(rail, "codex").IsChecked).IsFalse();

            await rail.ToggleAllHarnessesCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("c1,g1,x1");
            await Assert.That(rail.AllHarnessesChecked).IsTrue();

            await rail.ToggleAllHarnessesCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("");
            await Assert.That(rail.AllHarnessesChecked).IsFalse();
            await Assert.That(rail.HarnessLabel).IsEqualTo("No harnesses");
            await Assert.That(rail.Harnesses.Any(h => h.IsChecked)).IsFalse();

            await rail.ToggleAllHarnessesCommand.Execute();
            await Assert.That(rail.Harnesses.All(h => h.IsChecked)).IsTrue();
        });
    }

    /// Only shows its harness alone, and the trigger carries its mark; with several shown it counts them.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Only_shows_one_harness_and_the_trigger_names_or_counts_the_shown_ones() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([Row("c1", "claude"), Row("x1", "codex"), Row("m1", "muse")]);
            using var rail = Build(directory);

            await Option(rail, "muse").OnlyCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("m1");
            await Assert.That(rail.HarnessLabel).IsEqualTo("Muse Code");
            await Assert.That(rail.HarnessMark).IsEqualTo("muse");
            await Assert.That(rail.HarnessTip).IsEqualTo("Harness: Muse Code");

            Option(rail, "claude").IsChecked = true;
            Option(rail, "codex").IsChecked = true;
            Option(rail, "grok").IsChecked = true;
            await Assert.That(rail.HarnessLabel).IsEqualTo("4 harnesses");
            await Assert.That(rail.HarnessMark).IsNull();
        });
    }

    /// Clearing what hides sessions keeps the scope and the arrangement the user chose, and saves once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Clearing_the_hiding_filters_keeps_scope_grouping_and_sort() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate(Row("c1", "claude"));
            var saved = new List<RailPreferences>();
            using var rail = new SessionRailViewModel(directory, _ => { }, _ => { }, TimeProvider.System, persistPreferences: saved.Add);
            rail.Scope = RailScope.Team;
            rail.Grouping = RailGrouping.Date;
            rail.Sort = RailSort.Title;
            await Assert.That(rail.HasHidingFilters).IsFalse();
            rail.State = RailState.Ended;
            rail.SetAllHarnessesShown(false);
            await Assert.That(rail.HasHidingFilters).IsTrue();
            await Assert.That(Shown(rail)).IsEqualTo("");
            saved.Clear();

            await rail.ClearHidingFiltersCommand.Execute();

            await Assert.That(Shown(rail)).IsEqualTo("c1");
            await Assert.That(rail.HasHidingFilters).IsFalse();
            await Assert.That(saved).Count().IsEqualTo(1);
            await Assert.That((rail.Scope, rail.Grouping, rail.Sort)).IsEqualTo((RailScope.Team, RailGrouping.Date, RailSort.Title));
        });
    }

    /// A vendor the registry does not list shows while every harness does, and hides once the list is narrowed.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_unlisted_vendor_shows_only_while_every_harness_does() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([Row("c1", "claude"), Row("u1", "someday")]);
            using var rail = Build(directory);
            await Assert.That(Shown(rail)).IsEqualTo("c1,u1");

            Option(rail, "codex").IsChecked = false;
            await Assert.That(Shown(rail)).IsEqualTo("c1");
        });
    }

    /// Counts are per harness over what scope and state admit, and ignore the harness filter itself.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Harness_counts_follow_the_state_and_ignore_the_harness_filter() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([Row("c1", "claude"), Row("c2", "claude"), Row("x1", "codex")]);
            using var rail = Build(directory);
            await Assert.That(Option(rail, "claude").Count).IsEqualTo(2);
            await Assert.That(Option(rail, "codex").Count).IsEqualTo(1);
            await Assert.That(Option(rail, "grok").Count).IsEqualTo(0);

            Option(rail, "claude").IsChecked = false;
            await Assert.That(Option(rail, "claude").Count).IsEqualTo(2);

            rail.State = RailState.Ended;
            await Assert.That(Option(rail, "claude").Count).IsEqualTo(0);
        });
    }

    /// The hidden harnesses persist, count as custom settings, and come back from a saved set.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Hidden_harnesses_persist_and_apply() {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            var persisted = new List<RailPreferences>();
            using var rail = Build(directory, persist: persisted.Add);

            Option(rail, "codex").IsChecked = false;
            Option(rail, "claude").IsChecked = false;
            await Assert.That(rail.FiltersDiffer).IsTrue();
            await Assert.That(persisted[^1].HiddenHarnesses).IsEquivalentTo(["claude", "codex"]);

            await rail.ToggleAllHarnessesCommand.Execute();
            await Assert.That(rail.FiltersDiffer).IsFalse();
            await Assert.That(persisted[^1]).IsEqualTo(RailPreferences.Default);

            rail.ApplyPreferences(RailPreferences.Default with { HiddenHarnesses = ["Grok", "not-a-harness"] });
            await Assert.That(Option(rail, "grok").IsChecked).IsFalse();
            await Assert.That(rail.Preferences.HiddenHarnesses).IsEquivalentTo(["cursor", "grok"]);

            using var reopened = Build(directory, preferences: rail.Preferences);
            await Assert.That(Option(reopened, "grok").IsChecked).IsFalse();
            await Assert.That(reopened.AllHarnessesChecked).IsNull();
        });
    }

    /// Cursor and Grok sessions sit behind one Cursor/Grok Build option: it counts both, hiding it hides both,
    /// and a set saved with either token alone reads as hidden and is written back with both.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("grok")]
    [Arguments("cursor")]
    public async Task One_option_filters_both_cursor_and_grok_sessions(string stored) {
        await AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var directory = new FakeAgentDirectory();
            directory.Rows.AddOrUpdate([Row("c1", "claude"), Row("u1", "cursor"), Row("g1", "grok")]);
            var persisted = new List<RailPreferences>();
            using var rail = Build(directory, persist: persisted.Add);
            var option = rail.Harnesses.Single(h => h.Label == "Cursor/Grok Build");

            await Assert.That(rail.Harnesses.Count(h => h.Vendors.Contains("cursor") || h.Vendors.Contains("grok"))).IsEqualTo(1);
            await Assert.That(option.Count).IsEqualTo(2);

            option.IsChecked = false;
            await Assert.That(Shown(rail)).IsEqualTo("c1");
            await Assert.That(persisted[^1].HiddenHarnesses).IsEquivalentTo(["cursor", "grok"]);

            await option.OnlyCommand.Execute();
            await Assert.That(Shown(rail)).IsEqualTo("g1,u1");

            using var reopened = Build(directory, preferences: RailPreferences.Default with { HiddenHarnesses = [stored] });
            await Assert.That(reopened.Harnesses.Single(h => h.Label == "Cursor/Grok Build").IsChecked).IsFalse();
            await Assert.That(Shown(reopened)).IsEqualTo("c1");
            await Assert.That(reopened.Preferences.HiddenHarnesses).IsEquivalentTo(["cursor", "grok"]);
        });
    }
}
