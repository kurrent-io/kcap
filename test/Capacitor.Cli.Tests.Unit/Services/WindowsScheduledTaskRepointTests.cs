using System.Text;
using Capacitor.Cli.Services;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.Services;

/// <summary>Another install taking over a daemon's Scheduled Task. cmd reads a running batch file by offset, so a
/// running task is ended before its wrapper names the new binary.</summary>
public class WindowsScheduledTaskRepointTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    const string Legacy = @"C:\Users\u\AppData\Local\KurrentCapacitor\current\bin\kcap-daemon.exe";
    const string Moved  = @"C:\Users\u\AppData\Local\kcap\current\bin\kcap-daemon.exe";

    readonly List<string> _log = [];

    /// <summary>A daemon the task's wrapper started, as the pid probe reports it.</summary>
    const int LiveDaemon = 4242;

    string Wrapper => WindowsTaskUnit.WrapperPath(Config.Root, "laptop");

    void Install(string binary) =>
        File.WriteAllText(Wrapper, WindowsTaskUnit.Wrapper(new ServiceSpec("laptop", binary, @"C:\logs\daemon.log",
            new Dictionary<string, string> { ["KCAP_PROFILE"] = "work" }, ["--max-agents", "4"])));

    WindowsScheduledTaskServiceManager Manager(bool running, int? daemon = LiveDaemon, Func<int, string?>? killTree = null) => new(
        Config.Root,
        writeUnit: (path, content, encoding) => {
            _log.Add("write");
            File.WriteAllText(path, content, encoding ?? Encoding.UTF8);
        },
        daemonPid: _ => daemon,
        killTree: killTree ?? (_ => null),
        schtasks: args => {
            _log.Add(args[0] == "/Query" && args.Contains("/XML") ? "/Query /XML" : args[0]);
            return args switch {
                ["/Query", .., "/XML"] => (0, WindowsTaskUnit.TaskXml(new ServiceSpec("laptop", "d", "l", new Dictionary<string, string>(), []), Wrapper, @"PC\u"), ""),
                ["/Query", ..]         => (0, running ? "Status: Running" : "Status: Ready", ""),
                _                      => (0, "", ""),
            };
        });

    [Test]
    public async Task A_running_task_is_ended_repointed_and_run_again_with_its_environment_kept() {
        Install(Legacy);

        var outcome = Manager(running: true).RepointDaemon("laptop", Moved, () => { _log.Add("stop"); return true; }, out var error);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Reloaded);
        await Assert.That(error).IsNull();
        await Assert.That(_log.SkipWhile(e => e != "stop")).IsEquivalentTo(["stop", "/End", "write", "/Run"], CollectionOrdering.Matching);
        var wrapper = File.ReadAllText(Wrapper);
        await Assert.That(WindowsTaskUnit.BinaryFromWrapper(wrapper)).IsEqualTo(Moved);
        await Assert.That(WindowsTaskUnit.EnvFromWrapper(wrapper)["KCAP_PROFILE"]).IsEqualTo("work");
        await Assert.That(wrapper).Contains("""
            "--max-agents" "4"
            """);
    }

    [Test]
    public async Task A_busy_daemon_keeps_the_old_binary() {
        Install(Legacy);

        var outcome = Manager(running: true).RepointDaemon("laptop", Moved, () => false, out _);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Deferred);
        await Assert.That(WindowsTaskUnit.BinaryFromWrapper(File.ReadAllText(Wrapper))).IsEqualTo(Legacy);
    }

    /// <summary>A wrapper whose daemon binary an update deleted is relooping that missing file, so the task
    /// reads Running with no daemon inside it: no stop could be acknowledged, and the repair must still land.</summary>
    [Test]
    public async Task A_running_task_with_no_daemon_of_its_own_is_repointed_without_a_stop() {
        Install(Legacy);

        var outcome = Manager(running: true, daemon: null).RepointDaemon("laptop", Moved,
            () => throw new InvalidOperationException("no daemon to stop, so none may be asked"), out var error);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Reloaded);
        await Assert.That(error).IsNull();
        await Assert.That(_log.SkipWhile(e => e != "/End")).IsEquivalentTo(["/End", "write", "/Run"], CollectionOrdering.Matching);
        await Assert.That(WindowsTaskUnit.BinaryFromWrapper(File.ReadAllText(Wrapper))).IsEqualTo(Moved);
    }

    /// <summary>`/End` takes the task's console host, so nothing else ties its daemon to the task any more: a kill
    /// that fails must leave the record a later stop or uninstall ends it by, or it keeps the name lock and the
    /// next start is refused it.</summary>
    [Test]
    public async Task A_daemon_that_survives_the_end_is_recorded_for_the_next_stop() {
        Install(Legacy);

        var outcome = Manager(running: true, killTree: _ => "access is denied")
            .RepointDaemon("laptop", Moved, () => true, out var error);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Failed);
        await Assert.That(error).IsEqualTo("access is denied");
        var record = WindowsScheduledTaskServiceManager.OrphanPath(Config.Root, "laptop");
        await Assert.That(File.ReadAllText(record).Split('\n')[0]).IsEqualTo($"{LiveDaemon}");
        await Assert.That(WindowsTaskUnit.BinaryFromWrapper(File.ReadAllText(Wrapper))).IsEqualTo(Legacy);
    }

    [Test]
    public async Task A_task_already_on_this_binary_is_left_alone() {
        Install(Moved);

        var outcome = Manager(running: true).RepointDaemon("laptop", Moved, () => throw new InvalidOperationException("must not stop"), out _);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Current);
        await Assert.That(_log).DoesNotContain("write");
    }
}
