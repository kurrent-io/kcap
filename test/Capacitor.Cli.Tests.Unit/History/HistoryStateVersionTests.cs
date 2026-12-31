using Capacitor.Cli.Core.History;
using Capacitor.Cli.Recording.History;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>A source whose saved state this kcap does not read, because a newer or an older one saved it.</summary>
public class HistoryStateVersionTests {
    const string Secret = "ghp_0123456789abcdefghijklmnopqrstuvwxyz";

    static readonly string[] Codex = HistoryTranscripts.Lines("codex");

    [TempDir] public required TempDir Tmp { get; init; }

    static HistoryMachine Another() => new() {
        Through = store => new FaultyHistory(store) {
            Saving = commit => commit with { StateVersion = 99, State = new Dictionary<string, string> { ["another"] = "shape" } },
        },
    };

    /// <summary>Every restart finds a state it cannot read, so each line's events depend on the state made again.</summary>
    [Test]
    [Arguments("codex", 1)]
    [Arguments("codex", 4)]
    [Arguments("claude", 1)]
    [Arguments("claude", 3)]
    [Arguments("opencode", 1)]
    [Arguments("opencode", 4)]
    public async Task A_state_of_another_version_is_made_again_and_recording_goes_on(string vendor, int lines) {
        var path     = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(HistoryTranscripts.Lines(vendor)));
        var expected = await Uninterrupted(path, vendor);

        using var machine = Another();
        machine.Reader = new() { MaxLines = lines };

        while (true) {
            var recorder = machine.Recorder(path, vendor);
            var more     = await recorder.StepAsync(final: true, CancellationToken.None);
            await Assert.That(recorder.Blocked).IsNull();
            if (!more) break;
        }

        await Assert.That(await machine.TextAsync()).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// <summary>The last line recorded can still have no newline when it is read again.</summary>
    [Test]
    [Arguments("")]
    [Arguments("\n")]
    public async Task A_last_line_recorded_without_its_newline_is_read_again(string gained) {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..20])[..^1]);
        using var machine = Another();
        await machine.RecordAsync(path);

        await File.AppendAllTextAsync(path, gained);
        await machine.RecordAsync(path);
        await File.AppendAllTextAsync(path, (gained.Length == 0 ? "\n" : "") + HistoryTranscripts.Text(Codex[20..]));
        var recorder = await machine.RecordAsync(path);

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(await Whole(), CollectionOrdering.Matching);
    }

    /// <summary>Going on without the line would leave the state wrong, and holding it as the next one would lose the source's
    /// place.</summary>
    [Test]
    public async Task A_line_that_cannot_be_redacted_again_in_time_holds_the_source() {
        var path  = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..20]));
        var clock = new SwitchableRedactionClock { Exhausted = false };
        using var machine = Another();
        machine.RedactionClock = clock;
        await machine.RecordAsync(path);
        var recorded = await machine.TextAsync();

        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[20..]));
        clock.Exhausted = true;
        var recorder = await machine.RecordAsync(path);

        await Assert.That((recorder.Blocked!.Reason, recorder.Blocked.Line)).IsEqualTo((HistoryBlockReason.RedactionHeld, 20));
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(recorded, CollectionOrdering.Matching);

        clock.Exhausted = false;
        while (await recorder.StepAsync(final: true, CancellationToken.None)) { }

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(await Whole(), CollectionOrdering.Matching);
    }

    /// <summary>The fingerprints cover only the two ends of what was recorded.</summary>
    [Test]
    public async Task A_transcript_whose_lines_moved_is_not_read_again() {
        var text = HistoryTranscripts.Text([.. Codex, .. Codex]);
        var path = Tmp.CreateFile("t.jsonl", text);
        await Assert.That(text.Length).IsGreaterThan(3 * SourceReader.FingerprintLength);
        using var machine = Another();
        await machine.RecordAsync(path);
        var recorded = await machine.TextAsync();

        var middle = text.Length / 2;
        await File.WriteAllTextAsync(path, $"{text[..middle]}\n{text[(middle + 1)..]}{Codex[0]}\n");
        var recorder = await machine.RecordAsync(path);

        await Assert.That(recorder.Blocked!.Reason).IsEqualTo(HistoryBlockReason.SourceChanged);
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(recorded, CollectionOrdering.Matching);
    }

    /// <summary>What a line keeps for later lines is saved, so a secret in it has to be redacted this time too.</summary>
    [Test]
    public async Task A_state_made_again_holds_no_secret() {
        var path = Tmp.CreateFile("t.jsonl", $$$"""{"type":"event_msg","payload":{"type":"exec_command_end","call_id":"c1","exit_code":0,"stdout":"{{{Secret}}}"}}""" + "\n");
        using var machine = Another();
        await machine.RecordAsync(path);

        machine.Through = store => store;
        await File.AppendAllTextAsync(path, HistoryTranscripts.Text([Codex[0]]));
        var recorder = await machine.RecordAsync(path);

        await Assert.That(recorder.Checkpoint!.State.Values.Any(value => value.Contains("exit_code", StringComparison.Ordinal))).IsTrue();
        await Assert.That(machine.FilesHolding(Secret)).IsEmpty();
        await Assert.That(recorder.Checkpoint.State.Values.Any(value => value.Contains(Secret, StringComparison.Ordinal))).IsFalse();
    }

    Task<List<string>> Whole() => Uninterrupted(Tmp.CreateFile("whole.jsonl", HistoryTranscripts.Text(Codex)), "codex");

    static async Task<List<string>> Uninterrupted(string path, string vendor) {
        using var machine = new HistoryMachine();
        await machine.RecordAsync(path, vendor);

        return await machine.TextAsync();
    }
}
