using Capacitor.Cli.Core.Config;
namespace Capacitor.Cli.Core.Tests.Unit;

/// <summary>
/// Tests for <see cref="MachineId"/> — the stable per-machine id the daemon reports at
/// registration (distinct from <see cref="MachineIdProvider"/>'s memory-tagging id; see
/// MachineIdTests.cs for that one). Each test gets its own root, so a machine.json written here is
/// nobody else's.
/// </summary>
public class MachineIdFileTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    // Lazy: injection happens after construction, so Config is not readable from an initializer.
    MachineId Machine => field ??= new MachineId(Config.Root);

    string MachinePath => Config.PathTo("machine.json");

    [Test]
    public async Task Get_ReturnsNonEmptyId() {
        var id = Machine.Get();

        await Assert.That(id).IsNotNull();
        await Assert.That(id).IsNotEmpty();
    }

    [Test]
    public async Task Get_IsStableAcrossCalls() {
        var first  = Machine.Get();
        var second = Machine.Get();

        await Assert.That(second).IsEqualTo(first);
    }

    [Test]
    public async Task Get_PersistsSoAFreshReadReturnsTheSameId() {
        var id = Machine.Get();

        // Simulates a new process: reads machine.json straight off disk rather than relying on
        // whatever Get() might keep in memory.
        var persisted = Machine.ReadPersisted();

        await Assert.That(persisted).IsEqualTo(id);
    }

    [Test]
    public async Task Get_WhenMachineJsonAlreadyExists_ReturnsThePersistedValueRatherThanRegenerating() {
        // Simulate a peer process having already won the first-write race before we ever call Get().
        var seeded = Machine.Get();
        var before = File.ReadAllText(MachinePath);

        var again = Machine.Get();

        await Assert.That(again).IsEqualTo(seeded);
        await Assert.That(File.ReadAllText(MachinePath)).IsEqualTo(before);
    }

    /// <summary>Concurrent first runs converge on one id, and machine.json is never visible half-written
    /// or locked: once it exists, a read returns an id. Each round is a fresh directory, so every round
    /// is a first run.</summary>
    [Test]
    public async Task Concurrent_first_runs_agree_and_never_expose_an_unreadable_file() {
        const int rounds = 200, writers = 4;
        var unreadable = 0;

        for (var round = 0; round < rounds; round++) {
            var root = new ConfigRoot(Config.CreateDir($"r{round}"), ManagedSource.None);
            var path = root.Path("machine.json");
            var done = 0;

            var reader = Task.Run(() => {
                var probe = new MachineId(root);
                while (Volatile.Read(ref done) == 0)
                    if (probe.IsPersisted && probe.ReadPersisted() is null) Interlocked.Increment(ref unreadable);
            });

            using var start = new Barrier(writers);
            var ids = await Task.WhenAll(Enumerable.Range(0, writers).Select(_ => Task.Run(() => {
                start.SignalAndWait();
                return new MachineId(root).Get();
            })));

            Volatile.Write(ref done, 1);
            await reader;

            await Assert.That(ids.Distinct().Count()).IsEqualTo(1);
            await Assert.That(new MachineId(root).ReadPersisted()).IsEqualTo(ids[0]);
            await Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!)).IsEquivalentTo([path]);
        }

        await Assert.That(unreadable).IsEqualTo(0);
    }

    /// <summary>A file that cannot be opened may hold the id other processes already returned, so it is
    /// never treated as corrupt and overwritten. Runs as a non-root Unix user, where a mode of 000 makes
    /// the open fail as a held file does on Windows.</summary>
    [Test]
    public async Task An_unreadable_machine_json_is_never_overwritten() {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        File.WriteAllText(MachinePath, """{"id":"persisted"}""");
        var before = File.ReadAllText(MachinePath);
        File.SetUnixFileMode(MachinePath, UnixFileMode.None);

        try {
            await Assert.That(Machine.Get()).IsNotEqualTo("persisted");
        } finally {
            File.SetUnixFileMode(MachinePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await Assert.That(File.ReadAllText(MachinePath)).IsEqualTo(before);
    }

    [Test]
    public async Task Get_WhenMachineJsonIsCorrupt_HealsTheFileAndReturnsAStableId() {
        // A corrupt machine.json (partial/garbled write) makes ReadPersisted() return null, so Get()
        // falls to Create(). Without the heal, Create()'s exclusive FileMode.CreateNew can't overwrite
        // the existing corrupt file, so every Get() churns a fresh, UNPERSISTED GUID.
        File.WriteAllText(MachinePath, "{ this is not valid json");

        var first = Machine.Get();
        await Assert.That(first).IsNotNull();
        await Assert.That(first).IsNotEmpty();

        // Stable across calls — the corrupt file was healed, not re-generated each time.
        var second = Machine.Get();
        await Assert.That(second).IsEqualTo(first);

        // The heal actually persisted: a fresh read off disk returns the same id.
        await Assert.That(Machine.ReadPersisted()).IsEqualTo(first);
    }
}
