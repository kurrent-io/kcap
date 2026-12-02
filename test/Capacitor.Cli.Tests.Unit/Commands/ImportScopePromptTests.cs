using Capacitor.Cli.Commands;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class ImportScopePromptTests {
    // --- BuildRepoChoices ---

    [Test]
    public async Task BuildRepoChoices_orders_current_first_then_alphabetical() {
        var choices = ImportScopePrompt.BuildRepoChoices(
            currentRepo: ("EventStore", "kcap"),
            discoveredRepos: [
                ("EventStore", "kurrentdb"),
                ("EventStore", "kcap"), // dup with current
                ("alexeyzimarev", "scratchpad"),
            ]
        );

        await Assert.That(choices)
            .IsEquivalentTo(
                [
                    "EventStore/kcap (current)",
                    "alexeyzimarev/scratchpad",
                    "EventStore/kurrentdb"
                ]
            );
    }

    [Test]
    public async Task BuildRepoChoices_no_current_repo_just_sorts_alphabetically() {
        var choices = ImportScopePrompt.BuildRepoChoices(
            currentRepo: null,
            discoveredRepos: [("Z-org", "z"), ("A-org", "a"), ("M-org", "m")]
        );

        await Assert.That(choices).IsEquivalentTo(["A-org/a", "M-org/m", "Z-org/z"]);
    }

    [Test]
    public async Task BuildRepoChoices_deduplicates_discovered_set() {
        var choices = ImportScopePrompt.BuildRepoChoices(
            currentRepo: null,
            discoveredRepos: [("A", "x"), ("A", "x"), ("A", "y")]
        );

        await Assert.That(choices).IsEquivalentTo(new[] { "A/x", "A/y" });
    }

    // --- BuildOrgChoices ---

    [Test]
    public async Task BuildOrgChoices_distinct_owners_sorted() {
        var owners = ImportScopePrompt.BuildOrgChoices(
            [
                ("EventStore", "kurrentdb"),
                ("EventStore", "kcap"),       // same owner, different repo
                ("alexeyzimarev", "scratchpad"),
            ]
        );

        await Assert.That(owners).IsEquivalentTo(new[] { "alexeyzimarev", "EventStore" });
    }

    // A repository with no remote belongs to no organization, and its owner is a hash.
    [Test]
    public async Task BuildOrgChoices_offers_no_local_owner() {
        var owners = ImportScopePrompt.BuildOrgChoices([("EventStore", "kcap"), ("local~0123456789abcdef0123", "demo")]);

        await Assert.That(owners).IsEquivalentTo(new[] { "EventStore" });
    }

    [Test]
    public async Task BuildOrgChoices_deduplicates_case_insensitively() {
        var owners = ImportScopePrompt.BuildOrgChoices(
            [("EventStore", "a"), ("eventstore", "b")]
        );

        await Assert.That(owners.Length).IsEqualTo(1);
    }

    [Test]
    public async Task BuildOrgChoices_empty_when_no_repos() {
        var owners = ImportScopePrompt.BuildOrgChoices([]);
        await Assert.That(owners).IsEmpty();
    }

    // --- FormatSummary ---

    static ImportConfirmationCounts Counts(int inRepos, string[] repos, int outside = 0, int excluded = 0, int before = 0, DateOnly? since = null) =>
        new(inRepos, repos, outside, excluded, before, since);

    [Test]
    public async Task FormatSummary_All_scope() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: null,
            counts: Counts(47, ["EventStore/kcap", "EventStore/kurrentdb"]),
            visibilityDescription: "org_public (from profile)"
        );

        await Assert.That(s).Contains("scope:   everything");
        await Assert.That(s).Contains("matched: 47 sessions");
        await Assert.That(s).Contains("visibility: org_public (from profile)");
    }

    /// <summary>Pins the label with the block rather than on its own: the label is what sat at column 0
    /// while its own rows were indented, so an indent that reaches the rows and not the label leaves
    /// exactly the raggedness the shift exists to remove.</summary>
    [Test]
    public async Task FormatSummary_indent_shifts_the_label_with_the_rows_under_it() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: null,
            counts: Counts(47, ["EventStore/kcap"]),
            visibilityDescription: "org_public (from profile)",
            indent: "  "
        );

        await Assert.That(s.Split(Environment.NewLine)[0]).IsEqualTo("  About to import:");
        await Assert.That(s).Contains("    scope:   everything");
        await Assert.That(s).Contains("    matched: 47 sessions");
        await Assert.That(s).Contains("    visibility: org_public (from profile)");
    }

    [Test]
    public async Task FormatSummary_Org_includes_org_name() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.Org("EventStore"),
            skip: null,
            counts: Counts(5, ["EventStore/kcap"]),
            visibilityDescription: "private (--private)"
        );

        await Assert.That(s).Contains("org repos only (EventStore)");
        await Assert.That(s).Contains("visibility: private (--private)");
    }

    [Test]
    public async Task FormatSummary_Repo_includes_owner_name() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.Repo("EventStore", "kcap"),
            skip: null,
            counts: Counts(3, ["EventStore/kcap"]),
            visibilityDescription: "org_public (from profile)"
        );

        await Assert.That(s).Contains("repository EventStore/kcap");
    }

    [Test]
    public async Task FormatSummary_multi_repo_names_what_was_asked_for_not_just_a_count() {
        // The `repos:` line lists what MATCHED, so a repo that was requested and found nothing appears
        // nowhere else — and with --yes this text is the only record of the run.
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.Repo([("EventStore", "kcap"), ("EventStore", "gaffer")]),
            skip: null,
            counts: Counts(3, ["EventStore/kcap"]),
            visibilityDescription: "org_public (from profile)"
        );

        await Assert.That(s).Contains("2 repositories");
        await Assert.That(s).Contains("EventStore/gaffer");
    }

    [Test]
    public async Task FormatSummary_caps_repo_samples_at_5() {
        var samples = Enumerable.Range(1, 9).Select(i => $"EventStore/r{i}").ToArray();

        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: null,
            counts: Counts(50, samples),
            visibilityDescription: "org_public (from profile)"
        );

        await Assert.That(s).Contains("EventStore/r1");
        await Assert.That(s).Contains("EventStore/r5");
        await Assert.That(s).DoesNotContain("EventStore/r6");
        await Assert.That(s).Contains("+4 more");
    }

    [Test]
    public async Task FormatSummary_names_what_a_skip_leaves_out_of_everything() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: new ImportSkip([], ["secret-project"]),
            counts: Counts(2, ["acme/shop"]),
            visibilityDescription: "the server's default"
        );

        await Assert.That(s).Contains("scope:   everything except secret-project");
    }

    [Test]
    public async Task FormatSummary_names_a_skip_after_a_narrower_scope() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.Org("acme"),
            skip: new ImportSkip([("acme", "legacy")], []),
            counts: Counts(2, ["acme/shop"]),
            visibilityDescription: "the server's default"
        );

        await Assert.That(s).Contains("scope:   org repos only (acme), except acme/legacy");
    }

    [Test]
    public async Task FormatSummary_counts_a_session_outside_any_repository_apart() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: null,
            counts: Counts(2, ["acme/shop"], outside: 1),
            visibilityDescription: "the server's default"
        );

        await Assert.That(s).Contains("matched: 3 sessions: 2 across 1 repo, 1 outside any repository");
    }

    [Test]
    public async Task FormatSummary_says_when_every_session_is_outside_a_repository() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: null,
            counts: Counts(0, [], outside: 2),
            visibilityDescription: "the server's default"
        );

        await Assert.That(s).Contains("matched: 2 sessions, all outside any repository");
    }

    [Test]
    public async Task FormatSummary_names_what_settings_and_since_leave_out() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: null,
            counts: Counts(3, ["acme/shop"], excluded: 1, before: 4, since: new DateOnly(2026, 11, 16)),
            visibilityDescription: "the server's default"
        );

        await Assert.That(s).Contains("left out: 1 excluded by your settings, 4 started before 2026-11-16");
    }

    [Test]
    public async Task FormatSummary_has_no_left_out_line_when_nothing_is_left_out() {
        var s = ImportScopePrompt.FormatSummary(
            scope: new ImportScope.All(),
            skip: null,
            counts: Counts(3, ["acme/shop"], since: new DateOnly(2026, 11, 16)),
            visibilityDescription: "the server's default"
        );

        await Assert.That(s).DoesNotContain("left out:");
    }
}
