using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Sqlite.Harness.Antigravity;
using static Capacitor.Tests.Helpers.ProtobufBytes;

namespace Capacitor.Cli.Sqlite.Tests.Unit.Harness.Antigravity;

public class AgyConversationDbTests {
    [TempDir] public required TempDir Tmp { get; init; }

    string Db => Tmp.PathTo("8fd8071d-fe3d-46b6-aeb2-e5ccf8b7eb48.db");

    [Test]
    public async Task LatestModel_is_the_newest_generations_model_id() {
        AgyConversationDbFile.Build(Db, [AgyGeneration("gemini-4-carbon"), AgyGeneration("claude-sonnet-5-5-low")]);

        await Assert.That(AgyConversationDb.LatestModel(Db)).IsEqualTo("claude-sonnet-5-5-low");
    }

    /// <summary>A display label is never taken for an id; the newest generation that names an id does.</summary>
    [Test]
    public async Task LatestModel_passes_over_a_generation_with_only_a_label() {
        AgyConversationDbFile.Build(Db, [AgyGeneration("gemini-4-carbon"), AgyGeneration(null, "Gemini 4 Carbon (Medium)")]);

        await Assert.That(AgyConversationDb.LatestModel(Db)).IsEqualTo("gemini-4-carbon");
    }

    [Test]
    public async Task ToolResultText_reads_the_step_by_its_index() {
        AgyConversationDbFile.Build(Db, [],
            new Dictionary<long, byte[]> { [2] = AgyToolStep("Showing lines 1-3 of 3\n1: a"), [6] = AgyToolStep("Showing lines 2-3 of 5\n2: c2\n3: c3") });

        await Assert.That(AgyConversationDb.ToolResultText(Db, 6)).IsEqualTo("Showing lines 2-3 of 5\n2: c2\n3: c3");
        await Assert.That(AgyConversationDb.ToolResultText(Db, 4)).IsNull();
    }

    /// <summary>During a turn agy holds the database, and what it has committed sits in the <c>-wal</c>.</summary>
    [Test]
    public async Task Reads_what_a_writer_still_holding_the_database_committed() {
        await using var writer = AgyConversationDbFile.Open(Db);
        AgyConversationDbFile.Insert(writer, [AgyGeneration("gemini-4-carbon")], new Dictionary<long, byte[]> { [3] = AgyToolStep("held") });

        await Assert.That(File.Exists($"{Db}-wal")).IsTrue();
        await Assert.That(AgyConversationDb.LatestModel(Db)).IsEqualTo("gemini-4-carbon");
        await Assert.That(AgyConversationDb.ToolResultText(Db, 3)).IsEqualTo("held");
    }

    /// <summary>The database is named for its conversation, which is how a parent naming the conversation itself
    /// reads as none.</summary>
    [Test]
    public async Task Lineage_reads_the_parent_the_trajectory_metadata_names() {
        const string parent = "b3890ea7-36d2-4bd3-b7cf-186efc4a971e";
        var root = Tmp.PathTo($"{parent}.db");
        AgyConversationDbFile.BuildWithTrajectoryMetadata(Db, AgyTrajectoryMetadata("8fd8071d-fe3d-46b6-aeb2-e5ccf8b7eb48", parent));
        AgyConversationDbFile.BuildWithTrajectoryMetadata(root, AgyTrajectoryMetadata(parent, parent));

        await Assert.That(AgyConversationDb.Lineage(Db)?.ParentConversationId).IsEqualTo(parent);
        await Assert.That(AgyConversationDb.Lineage(root)).IsEqualTo(new AntigravityLineage((string?)null));
    }

    [Test]
    public async Task Lineage_reads_null_until_the_metadata_row_is_written() {
        AgyConversationDbFile.Build(Db, [AgyGeneration("gemini-4-carbon")]);

        await Assert.That(AgyConversationDb.Lineage(Db)).IsNull();
    }

    [Test]
    public async Task A_missing_or_unrecognised_database_reads_null() {
        await Assert.That(AgyConversationDb.LatestModel(Db)).IsNull();
        await Assert.That(AgyConversationDb.Lineage(Db)).IsNull();

        File.WriteAllText(Db, "not a database");

        await Assert.That(AgyConversationDb.LatestModel(Db)).IsNull();
        await Assert.That(AgyConversationDb.ToolResultText(Db, 0)).IsNull();
    }
}
