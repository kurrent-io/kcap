using System.Collections.Frozen;
using System.Globalization;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class ImportCommandTests {
    // --- ExtractLastTimestamp ---

    [Test]
    public async Task ExtractLastTimestamp_returns_last_timestamp_from_jsonl() {
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);

        await File.WriteAllLinesAsync(path, [
            """{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"hello"}}""",
            """{"type":"assistant","timestamp":"2026-03-15T10:01:00Z","message":{"content":"hi"}}""",
            """{"type":"user","timestamp":"2026-03-15T10:05:00Z","message":{"content":"bye"}}""",
        ]);

        var result = ImportCommand.ExtractLastTimestamp(path);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value).IsEqualTo(DateTimeOffset.Parse("2026-03-15T10:05:00Z", CultureInfo.InvariantCulture));
    }

    [Test]
    public async Task ExtractLastTimestamp_skips_lines_without_timestamp() {
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);

        await File.WriteAllLinesAsync(path, [
            """{"type":"user","timestamp":"2026-03-15T10:00:00Z","message":{"content":"hello"}}""",
            """{"type":"file-history-snapshot","files":[]}""",
        ]);

        var result = ImportCommand.ExtractLastTimestamp(path);

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value).IsEqualTo(DateTimeOffset.Parse("2026-03-15T10:00:00Z", CultureInfo.InvariantCulture));
    }

    [Test]
    public async Task ExtractLastTimestamp_returns_null_for_empty_file() {
        using var tmp = new TempDir();
        var path = tmp.CreateFile("transcript.tmp");

        var result = ImportCommand.ExtractLastTimestamp(path);
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task ExtractLastTimestamp_returns_null_for_missing_file() {
        var result = ImportCommand.ExtractLastTimestamp($"/tmp/nonexistent-{Guid.NewGuid()}.jsonl");
        await Assert.That(result).IsNull();
    }

    // --- ExtractSessionMetadata ---

    [Test]
    public async Task ExtractSessionMetadata_extracts_first_timestamp() {
        using var tmp = TempDir.WithPathTo("transcript.tmp", out var path);

        await File.WriteAllLinesAsync(path, [
            """{"type":"user","timestamp":"2026-03-15T09:30:00Z","cwd":"/home/user/project","message":{"content":"hello"}}""",
            """{"type":"assistant","timestamp":"2026-03-15T09:31:00Z","message":{"model":"opus","content":"hi"}}""",
        ]);

        var meta = ImportCommand.ExtractSessionMetadata(path);

        await Assert.That(meta.FirstTimestamp).IsNotNull();
        await Assert.That(meta.FirstTimestamp!.Value).IsEqualTo(DateTimeOffset.Parse("2026-03-15T09:30:00Z", CultureInfo.InvariantCulture));
        await Assert.That(meta.Cwd).IsEqualTo("/home/user/project");
        await Assert.That(meta.Model).IsEqualTo("opus");
    }

    // --- ConfirmationCounts ---

    /// <summary>The bench's case: the summary counted every scoped session while the import considered only those
    /// the settings and the --since window kept.</summary>
    [Test]
    public async Task ConfirmationCounts_leaves_out_excluded_and_older_sessions_and_splits_out_the_ones_in_no_repository() {
        var since = new DateOnly(2026, 11, 16);
        var at    = new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);

        var counts = ImportCommand.ConfirmationCounts(
            [
                ("ignored", at),
                ("old", at.AddDays(-5)),
                ("undated", null),
                ("in-shop", at),
                ("in-shop-too", at),
                ("scratch", at),
            ],
            new HashSet<string>(StringComparer.Ordinal) { "ignored" },
            since,
            new Dictionary<string, (string Owner, string Name)?>(StringComparer.Ordinal) {
                ["ignored"]     = ("acme", "secret"),
                ["old"]         = ("acme", "shop"),
                ["undated"]     = ("acme", "billing"),
                ["in-shop"]     = ("acme", "shop"),
                ["in-shop-too"] = ("ACME", "Shop"),
                ["scratch"]     = null,
            });

        await Assert.That(counts.Matched).IsEqualTo(4);
        await Assert.That(counts.InRepos).IsEqualTo(3);
        await Assert.That(counts.Repos).IsEquivalentTo(["acme/billing", "acme/shop"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(counts.OutsideRepo).IsEqualTo(1);
        await Assert.That(counts.ExcludedBySettings).IsEqualTo(1);
        await Assert.That(counts.BeforeSince).IsEqualTo(1);
    }

    [Test]
    public async Task ConfirmationCounts_without_since_keeps_every_dated_session() {
        var counts = ImportCommand.ConfirmationCounts(
            [("a", DateTimeOffset.UnixEpoch)],
            new HashSet<string>(),
            null,
            new Dictionary<string, (string Owner, string Name)?>());

        await Assert.That(counts.Matched).IsEqualTo(1);
        await Assert.That(counts.OutsideRepo).IsEqualTo(1);
        await Assert.That(counts.BeforeSince).IsEqualTo(0);
    }

    // --- TooShortLines ---

    static ImportCommand.SessionClassification Short(string id, int lines, string? cwd = null,
        ImportCommand.ClassificationStatus status = ImportCommand.ClassificationStatus.TooShort) => new() {
        SessionId = id, FilePath = $"/tmp/{id}.jsonl", EncodedCwd = "-tmp", Status = status, TotalLines = lines,
        Meta = new SessionMetadata { Cwd = cwd },
    };

    [Test]
    public async Task TooShortLines_names_each_session_with_its_folder_and_lines_under_the_min_lines_that_imports_them() {
        var lines = ImportCommand.TooShortLines(
            [Short("m2", 6, cwd: "/work/billing-ui"), Short("m3", 9), Short("new", 40, status: ImportCommand.ClassificationStatus.New)],
            15,
            id => id == "m3" ? "/work/shop-api" : null,
            FrozenSet<string>.Empty);

        await Assert.That(lines).IsEquivalentTo([
            "Too short (under 15 lines; --min-lines 6 imports them):",
            "  m2 in /work/billing-ui, 6 lines",
            "  m3 in /work/shop-api, 9 lines",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task TooShortLines_caps_the_list_and_counts_the_rest_while_the_suggestion_covers_them_all() {
        var sessions = Enumerable.Range(1, 8).Select(i => Short($"s{i}", 10 - i)).ToList();

        var lines = ImportCommand.TooShortLines(sessions, 15, _ => null, FrozenSet<string>.Empty);

        await Assert.That(lines[0]).IsEqualTo("Too short (under 15 lines; --min-lines 2 imports them):");
        await Assert.That(lines.Count).IsEqualTo(7);
        await Assert.That(lines[5]).IsEqualTo("  s5, 5 lines");
        await Assert.That(lines[^1]).IsEqualTo("  and 3 more");
    }

    /// <summary>Pins that a short session the capture scope excludes is neither named nor allowed to set the
    /// suggested <c>--min-lines</c>: it is the shortest, so a suggestion of 2 would come from it.</summary>
    [Test]
    public async Task TooShortLines_leaves_out_a_session_the_capture_scope_excludes() {
        var lines = ImportCommand.TooShortLines(
            [Short("secret", 2, cwd: @"C:\work\secret-project"), Short("m2", 6, cwd: "/work/billing-ui")],
            15,
            _ => null,
            new HashSet<string>(StringComparer.Ordinal) { "secret" });

        await Assert.That(lines).IsEquivalentTo([
            "Too short (under 15 lines; --min-lines 6 imports it):",
            "  m2 in /work/billing-ui, 6 lines",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>Pins the dashed id, the one the session's file is named by and the Loading lines print.</summary>
    [Test]
    public async Task TooShortLines_names_a_guid_session_by_its_dashed_id() {
        var lines = ImportCommand.TooShortLines(
            [Short("5eed5407000040008000000000000002", 6)], 15, _ => null, FrozenSet<string>.Empty);

        await Assert.That(lines[1]).IsEqualTo("  5eed5407-0000-4000-8000-000000000002, 6 lines");
    }

    [Test]
    public async Task TooShortLines_is_empty_when_every_too_short_session_is_excluded() =>
        await Assert.That(ImportCommand.TooShortLines(
            [Short("secret", 2)], 15, _ => null, new HashSet<string>(StringComparer.Ordinal) { "secret" })).IsEmpty();

    [Test]
    public async Task TooShortLines_is_empty_without_a_too_short_session() =>
        await Assert.That(ImportCommand.TooShortLines([Short("a", 40, status: ImportCommand.ClassificationStatus.New)], 15, _ => null, FrozenSet<string>.Empty)).IsEmpty();
}
