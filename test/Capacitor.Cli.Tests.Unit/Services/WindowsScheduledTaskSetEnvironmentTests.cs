using System.Text;
using Capacitor.Cli.Services;

namespace Capacitor.Cli.Tests.Unit.Services;

/// <summary>Setup's search-path refresh of a daemon run by a per-user Scheduled Task. cmd reads a running batch
/// file by offset, so the wrapper must never change under a running task.</summary>
public class WindowsScheduledTaskSetEnvironmentTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    readonly List<string> _log = [];

    /// <summary>A daemon the task's wrapper started, as the pid probe reports it.</summary>
    const int LiveDaemon = 4242;

    string Wrapper => WindowsTaskUnit.WrapperPath(Config.Root, "laptop");

    void Install(Dictionary<string, string> env, string binary = @"C:\kcap\kcap-daemon.exe") =>
        File.WriteAllText(Wrapper, WindowsTaskUnit.Wrapper(new ServiceSpec("laptop", binary, @"C:\logs\daemon.log", env, [])));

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
    public async Task A_running_task_is_ended_before_its_wrapper_changes_and_run_again() {
        Install(new() { ["PATH"] = @"C:\bin" });

        var outcome = Manager(running: true).SetEnvironment("laptop", "PATH", @"C:\bin;C:\npm", () => { _log.Add("stop"); return true; }, out var error);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Reloaded);
        await Assert.That(error).IsNull();
        await Assert.That(_log.SkipWhile(e => e != "stop")).IsEquivalentTo(["stop", "/End", "write", "/Run"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(WindowsTaskUnit.EnvFromWrapper(File.ReadAllText(Wrapper))["PATH"]).IsEqualTo(@"C:\bin;C:\npm");
    }

    [Test]
    public async Task A_daemon_that_refuses_the_stop_keeps_its_wrapper() {
        Install(new() { ["PATH"] = @"C:\bin" });
        var before = File.ReadAllText(Wrapper);

        var outcome = Manager(running: true).SetEnvironment("laptop", "PATH", @"C:\bin;C:\npm", () => false, out _);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Deferred);
        await Assert.That(File.ReadAllText(Wrapper)).IsEqualTo(before);
        await Assert.That(_log).DoesNotContain("/End");
        await Assert.That(_log).DoesNotContain("/Run");
    }

    /// <summary>The wrapper a removed daemon binary left relooping reads Running with no daemon inside it, so
    /// there is none to stop and the byte-offset read still needs the loop ended first.</summary>
    [Test]
    public async Task A_running_task_with_no_daemon_of_its_own_takes_the_variable_without_a_stop() {
        Install(new() { ["PATH"] = @"C:\bin" });

        var outcome = Manager(running: true, daemon: null).SetEnvironment("laptop", "PATH", @"C:\bin;C:\npm",
            () => throw new InvalidOperationException("no daemon to stop, so none may be asked"), out var error);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Reloaded);
        await Assert.That(error).IsNull();
        await Assert.That(_log.SkipWhile(e => e != "/End")).IsEquivalentTo(["/End", "write", "/Run"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(WindowsTaskUnit.EnvFromWrapper(File.ReadAllText(Wrapper))["PATH"]).IsEqualTo(@"C:\bin;C:\npm");
    }

    /// <summary>With the daemon binary in place, a pid probe that finds nothing may have missed a live daemon,
    /// so the task is not ended until the daemon accepts the stop.</summary>
    [Test]
    public async Task A_running_task_whose_binary_is_there_still_asks_its_daemon() {
        Install(new() { ["PATH"] = @"C:\bin" }, Environment.ProcessPath!);

        var outcome = Manager(running: true, daemon: null).SetEnvironment("laptop", "PATH", @"C:\bin;C:\npm", () => false, out _);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Deferred);
        await Assert.That(_log).DoesNotContain("/End");
        await Assert.That(WindowsTaskUnit.EnvFromWrapper(File.ReadAllText(Wrapper))["PATH"]).IsEqualTo(@"C:\bin");
    }

    /// <summary>`/End` has just taken the task's console host, so a daemon that survives the kill is reachable only
    /// through the record: without it the next start is refused the name lock.</summary>
    [Test]
    public async Task A_daemon_that_survives_the_end_is_recorded_for_the_next_stop() {
        Install(new() { ["PATH"] = @"C:\bin" });

        var outcome = Manager(running: true, killTree: _ => "access is denied")
            .SetEnvironment("laptop", "PATH", @"C:\bin;C:\npm", () => true, out var error);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Failed);
        await Assert.That(error).IsEqualTo("access is denied");
        var record = WindowsScheduledTaskServiceManager.OrphanPath(Config.Root, "laptop");
        await Assert.That(File.ReadAllText(record).Split('\n')[0]).IsEqualTo($"{LiveDaemon}");
        await Assert.That(WindowsTaskUnit.EnvFromWrapper(File.ReadAllText(Wrapper))["PATH"]).IsEqualTo(@"C:\bin");
    }

    /// <summary>A unit installed before the search path was captured on Windows has none; it gets one.</summary>
    [Test]
    public async Task A_stopped_task_takes_the_variable_at_its_next_start() {
        Install(new() { ["KCAP_PROFILE"] = "work" });

        var outcome = Manager(running: false).SetEnvironment("laptop", "PATH", @"C:\npm", () => throw new InvalidOperationException("must not stop"), out _);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.NotLoaded);
        await Assert.That(WindowsTaskUnit.EnvFromWrapper(File.ReadAllText(Wrapper))["PATH"]).IsEqualTo(@"C:\npm");
        await Assert.That(_log).DoesNotContain("/Run");
    }

    [Test]
    public async Task A_current_wrapper_is_left_alone() {
        Install(new() { ["PATH"] = @"C:\npm" });

        var outcome = Manager(running: true).SetEnvironment("laptop", "PATH", @"C:\npm", () => throw new InvalidOperationException("must not stop"), out _);

        await Assert.That(outcome).IsEqualTo(UnitRefresh.Current);
        await Assert.That(_log).DoesNotContain("write");
    }
}
