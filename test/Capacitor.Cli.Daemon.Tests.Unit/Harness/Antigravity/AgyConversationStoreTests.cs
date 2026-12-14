using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Sqlite;
using static Capacitor.Tests.Helpers.ProtobufBytes;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

/// <summary>The store reads through the engine the daemon chooses: on macOS the operating system's own SQLite, which
/// refuses a plain read-only open of a WAL database whose writer has closed it. This suite carries no e_sqlite3
/// bundle, so nothing but the daemon's own choice sets the engine.</summary>
public class AgyConversationStoreTests {
    const string Conversation = "8fd8071d-fe3d-46b6-aeb2-e5ccf8b7eb48";

    [TempDir] public required TempDir Home { get; init; }

    [Before(Test)]
    public async Task ChooseTheEngine() => await Assert.That(SqliteEngine.TryUsePlatformLibrary(TimeProvider.System)).IsTrue();

    string Db(string conversation) {
        Home.CreateDir(".gemini", "antigravity-cli", "conversations");
        return Home.PathTo(".gemini", "antigravity-cli", "conversations", $"{conversation}.db");
    }

    /// <summary>agy's exit closes the database and removes its <c>-wal</c> and <c>-shm</c>, which is when a turn's
    /// model is read.</summary>
    [Test]
    public async Task Reads_the_conversation_agy_closed_on_exit_under_the_launch_home() {
        var db = AgyConversationDbFile.Build(Db(Conversation), [AgyGeneration("gemini-4-carbon")],
            new Dictionary<long, byte[]> { [2] = AgyToolStep("Showing lines 1-1 of 1\n1: x") });
        await Assert.That(File.Exists($"{db}-wal") || File.Exists($"{db}-shm")).IsFalse();

        var store = new AgyConversationStore(Home.Path, TimeProvider.System);

        await Assert.That(store.LatestModel(Conversation)).IsEqualTo("gemini-4-carbon");
        await Assert.That(store.ToolResultText(Conversation, 2)).IsEqualTo("Showing lines 1-1 of 1\n1: x");
    }

    [Test]
    public async Task An_id_not_shaped_as_agys_names_no_file() {
        await Assert.That(new AgyConversationStore(Home.Path, TimeProvider.System).LatestModel("../../escape")).IsNull();
    }
}
