using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.History;
using NSubstitute;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>A person who disables a session takes back the copy on this machine too, whoever was signed in when it was
/// recorded and whether or not the server can be reached.</summary>
public class DisableHistoryTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task Disabling_a_session_deletes_every_local_copy_of_it() {
        const string said = "Summarise the plan nobody should keep";
        var path = Tmp.CreateFile("t.jsonl", $$$$"""{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"{{{{said}}}}"}]}}""" + "\n");

        using var machine = new HistoryMachine();
        var first = await machine.RecordAsync(path);
        await Assert.That(machine.FilesHolding(said)).IsNotEmpty();

        // Signed in as someone else by now, with a report of the source still on disk.
        machine.SignedIn = machine.SignedIn! with { Account = "GitHubApp:2" };
        await File.AppendAllTextAsync(path, "{}\n");
        await first.StepAsync(final: false, CancellationToken.None);
        await Assert.That(machine.Reported()).IsNotEmpty();

        await Assert.That((await Disable(machine)).Exit).IsEqualTo(0);

        await Assert.That(machine.Reported()).IsEmpty();
        await Assert.That(machine.FilesHolding(said)).IsEmpty();
    }

    /// <summary>It says which line of which session was held, and its hash.</summary>
    [Test]
    public async Task Disabling_a_session_deletes_the_line_history_held() {
        var path = Tmp.CreateFile("t.jsonl", """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Summarise it"}]}}""" + "\n");
        using var machine = new HistoryMachine { RedactionClock = new SwitchableRedactionClock { Exhausted = true } };
        await machine.RecordAsync(path);
        await Assert.That(HoldsLine(machine)).IsTrue();

        await Disable(machine);

        await Assert.That(HoldsLine(machine)).IsFalse();
    }

    /// <summary>A recorder in the middle of a line when the session is disabled can hold it behind the deletion.</summary>
    [Test]
    public async Task A_line_held_behind_the_deletion_goes_when_the_recorder_ends() {
        var path = Tmp.CreateFile("t.jsonl", """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Summarise it"}]}}""" + "\n");
        using var machine = new HistoryMachine { RedactionClock = new SwitchableRedactionClock { Exhausted = true } };
        var recorder = await machine.RecordAsync(path);

        DisabledSessions.Mark(HistoryMachine.Session, machine.Config.Root);
        await recorder.StepAsync(final: false, CancellationToken.None);

        await Assert.That(recorder.Ended).IsTrue();
        await Assert.That(HoldsLine(machine)).IsFalse();
    }

    /// <summary>A stop ends the recorder before it next asks whether the session is disabled.</summary>
    [Test]
    public async Task A_line_held_behind_the_deletion_goes_when_the_recorder_is_stopped() {
        var path = Tmp.CreateFile("t.jsonl", """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Summarise it"}]}}""" + "\n");
        using var stop    = new CancellationTokenSource();
        using var machine = new HistoryMachine { RedactionClock = new SwitchableRedactionClock { Exhausted = true } };

        // Said just before the line is written down.
        machine.Logging = () => {
            DisabledSessions.Mark(HistoryMachine.Session, machine.Config.Root);
            stop.Cancel();
        };

        await machine.Recorder(path).RunAsync(stop.Token);

        await Assert.That(machine.Log.Any(message => message.StartsWith("Holding line", StringComparison.Ordinal))).IsTrue();
        await Assert.That(HoldsLine(machine)).IsFalse();
    }

    /// <summary>The recorder was killed with the line written down behind a deletion that was over.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_held_line_of_a_disabled_session_goes_at_the_next_boot(bool disabled) {
        var path = Tmp.CreateFile("t.jsonl", """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Summarise it"}]}}""" + "\n");
        using var machine = new HistoryMachine { RedactionClock = new SwitchableRedactionClock { Exhausted = true } };
        await machine.RecordAsync(path);
        if (disabled) DisabledSessions.Mark(HistoryMachine.Session, machine.Config.Root);

        await LocalHistory.FinishDeletionsAsync(machine.Config.Root, _ => throw new InvalidOperationException(), CancellationToken.None);

        await Assert.That(HoldsLine(machine)).IsEqualTo(!disabled);
    }

    /// <summary><c>kcap disable</c> refuses such an id, so a copy under it could not be taken back.</summary>
    [Test]
    [Arguments("a1b2c3d4e5f60718293a4b5c6d7e8f90:agent")]
    [Arguments("sess-1")]
    public async Task A_session_that_could_not_be_disabled_gets_no_history(string session) {
        var path = Tmp.CreateFile("t.jsonl", """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Summarise it"}]}}""" + "\n");
        using var machine = new HistoryMachine();
        using var stop    = new CancellationTokenSource();
        var local   = machine.Local();
        var context = machine.Context(local);

        var keeping = local.KeepAsync(new(session, null, path, "codex", null), new NoStamps(), machine.Time, context.Server, context.Log, () => true, stop.Token);

        await Assert.That(keeping.IsCompletedSuccessfully).IsTrue();
        await stop.CancelAsync();
        await keeping;
        await Assert.That(Directory.Exists(new HistoryLocation(machine.Config.Root).Root)).IsFalse();
    }

    [Test]
    public async Task A_copy_that_cannot_be_deleted_is_said_to_remain() {
        using var machine = new HistoryMachine();
        machine.Config.CreateFile(Path.GetRelativePath(machine.Config.Directory, machine.Database()), new string('x', 8192));

        var (exit, printed) = await Disable(machine);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(printed).Contains("This machine may still hold history of this session");
    }

    /// <summary>One it may not look into can hold the session as well as any, and does not stop the others.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_store_that_cannot_be_looked_into_is_said_to_remain() {
        if (OperatingSystem.IsWindows()) return;

        const string said = "Summarise the plan nobody should keep";
        var path = Tmp.CreateFile("t.jsonl", $$$$"""{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"{{{{said}}}}"}]}}""" + "\n");

        using var machine = new HistoryMachine();
        await machine.RecordAsync(path);

        // One listed ahead of the readable store and one after it.
        var root   = Path.GetDirectoryName(Path.GetDirectoryName(machine.Database()))!;
        var closed = new[] { Path.Combine(root, "0"), Path.Combine(root, "zz") };
        foreach (var directory in closed) Directory.CreateDirectory(directory, UnixFileMode.None);

        try {
            var (exit, printed) = await Disable(machine);

            await Assert.That(exit).IsEqualTo(1);
            await Assert.That(printed).Contains("This machine may still hold history of this session");
        } finally {
            foreach (var directory in closed) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await Assert.That(machine.FilesHolding(said)).IsEmpty();
    }

    static bool HoldsLine(HistoryMachine machine) =>
        machine.FilesHolding(HistoryMachine.Session).Any(name => name.StartsWith("history-", StringComparison.Ordinal));

    static async Task<(int Exit, string Printed)> Disable(HistoryMachine machine) {
        using var printed = new StringWriter();
        var config   = machine.Config.Root;
        var profiles = Resolutions.None(config);
        var sessions = Substitute.For<ISessionsApi>();
        sessions.DeleteSessionAsync(HistoryMachine.Session).Returns(Task.FromException<DeleteSessionResponse>(new CapacitorApiException(null, "The server could not be reached.")));

        var exit = await new DisableCommand(config, TestWatchers.For(config, profiles, new FixedCapacitorHttpClient()), HostedAgent.Terminal, machine.Time) { GetEnv = _ => null }
            .Handle(HistoryMachine.Session, () => sessions, printed, TextWriter.Null);

        return (exit, printed.ToString());
    }
}
