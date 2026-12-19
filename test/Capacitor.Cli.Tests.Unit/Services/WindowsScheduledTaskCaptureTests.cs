using System.Text;
using Capacitor.Cli.Services;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.Services;

/// <summary>What a failed install over an existing Scheduled Task puts back: the wrapper the task ran and the
/// registration that runs it, with the daemon ended first so nothing relaunches it.</summary>
public class WindowsScheduledTaskCaptureTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    const string Old = @"C:\Users\u\AppData\Local\kcap\current\kcap-daemon.exe";
    const string New = @"C:\Users\u\AppData\Local\kcap\current\bin\kcap-daemon.exe";

    readonly List<string> _log = [];

    string Wrapper => WindowsTaskUnit.WrapperPath(Config.Root, "laptop");

    void Install(string binary) =>
        File.WriteAllText(Wrapper, WindowsTaskUnit.Wrapper(new ServiceSpec("laptop", binary, @"C:\logs\daemon.log",
            new Dictionary<string, string> { ["KCAP_PROFILE"] = "work" }, [])));

    string TaskXml() =>
        WindowsTaskUnit.TaskXml(new ServiceSpec("laptop", "d", "l", new Dictionary<string, string>(), []), Wrapper, @"PC\u");

    /// <param name="retired">True once the task has been retired: every query of it fails, and a listing leaves it out.</param>
    WindowsScheduledTaskServiceManager Manager(string taskXml, bool createFails = false, Func<bool>? retired = null) => new(
        Config.Root,
        writeUnit: (path, content, encoding) => {
            _log.Add("write");
            File.WriteAllText(path, content, encoding ?? Encoding.UTF8);
        },
        daemonPid: _ => null,
        schtasks: args => {
            _log.Add(args[0] == "/Query" && args.Contains("/XML") ? "/Query /XML" : args[0]);
            return args switch {
                ["/Query", "/FO", "LIST"] when retired?.Invoke() == true => (0, "", ""),
                ["/Query" or "/End", ..] when retired?.Invoke() == true  => (1, "", "ERROR: The system cannot find the file specified."),
                ["/Query", .., "/XML"] => (0, taskXml, ""),
                ["/Query", ..]         => (0, "Status: Ready", ""),
                ["/Create", ..] when createFails => (1, "", "ERROR: access is denied."),
                _                      => (0, "", ""),
            };
        });

    /// <summary>A hand-over to the Windows service retires the task before the service answers, so the task it puts
    /// back on a refusal is no longer registered and has no daemon to end.</summary>
    [Test]
    public async Task A_captured_task_comes_back_after_it_was_retired() {
        Install(Old);
        var retired  = false;
        var manager  = Manager(TaskXml(), retired: () => retired);
        var captured = manager.CaptureUnit("laptop");
        File.Delete(Wrapper);
        retired = true;

        var restored = manager.PutBackUnit("laptop", captured!, out var error);

        await Assert.That(error).IsNull();
        await Assert.That(restored).IsTrue();
        await Assert.That(File.Exists(Wrapper)).IsTrue();
        await Assert.That(_log).Contains("/Create");
    }

    [Test]
    public async Task A_captured_task_comes_back_byte_for_byte_with_its_daemon_ended_first() {
        Install(Old);
        var manager  = Manager(TaskXml());
        var captured = manager.CaptureUnit("laptop");
        await Assert.That(captured).IsNotNull();

        // The install that failed left its own wrapper behind.
        Install(New);
        _log.Clear();

        var restored = manager.PutBackUnit("laptop", captured!, out var error);

        await Assert.That(restored).IsTrue();
        await Assert.That(error).IsNull();
        await Assert.That(_log).IsEquivalentTo(["/End", "write", "write", "/Create"], CollectionOrdering.Matching);
        await Assert.That(File.ReadAllText(Wrapper)).IsEqualTo(WindowsTaskUnit.Wrapper(new ServiceSpec("laptop", Old, @"C:\logs\daemon.log",
            new Dictionary<string, string> { ["KCAP_PROFILE"] = "work" }, [])));
    }

    /// A restore the supervisor refuses keeps the captured definition on disk, where the error names it: the
    /// wrapper is written by then, so the XML in memory is the task's only other copy.
    [Test]
    public async Task A_refused_restore_keeps_the_definition_its_error_names() {
        Install(Old);
        var captured = Manager(TaskXml()).CaptureUnit("laptop");
        await Assert.That(captured).IsNotNull();

        var restored = Manager(TaskXml(), createFails: true).PutBackUnit("laptop", captured!, out var error);
        var kept     = Config.Root.Path("daemon-service-laptop.task.xml");

        await Assert.That(restored).IsFalse();
        await Assert.That(error).Contains(kept);
        await Assert.That(File.Exists(kept)).IsTrue();
        await Assert.That(File.ReadAllText(kept)).IsEqualTo(TaskXml());
    }

    /// A task kcap did not write runs a file this manager cannot name, so there is nothing it may put back.
    [Test]
    public async Task A_task_kcap_did_not_write_is_not_captured() {
        Install(Old);

        var manager = Manager("""<Task><Actions><Exec><Command>other.exe</Command><Arguments>/x</Arguments></Exec></Actions></Task>""");

        await Assert.That(manager.CaptureUnit("laptop")).IsNull();
    }

    [Test]
    public async Task A_task_that_is_not_installed_is_not_captured() {
        await Assert.That(Manager("").CaptureUnit("laptop")).IsNull();
    }
}
