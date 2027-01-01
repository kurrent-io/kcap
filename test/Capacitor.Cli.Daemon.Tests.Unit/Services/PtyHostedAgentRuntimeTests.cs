using TUnit.Assertions.Enums;
using System.Runtime.CompilerServices;
using Capacitor.Cli.Daemon.Pty;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

[ParallelLimiter<SubprocessLimit>]
public class PtyHostedAgentRuntimeTests {
    // Records every write so we can assert the split-write ordering.
    sealed class RecordingPty : IPtyProcess {
        public Queue<byte[]> Output { get; } = new();
        public List<string> StringWrites { get; } = [];
        public List<byte[]>  ByteWrites   { get; } = [];
        public (ushort Cols, ushort Rows)? LastResize { get; private set; }

        public int  Pid       => 4321;
        public bool HasExited => false;
        public int? ExitCode  => null;

        public ValueTask DisposeAsync() => default;
        public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;
        public Task TerminateAsync(TimeSpan?   timeout = null) => Task.CompletedTask;

#pragma warning disable CS1998
        public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default) {
            while (Output.TryDequeue(out var bytes)) yield return bytes;
        }
#pragma warning restore CS1998

        public Task WriteAsync(string input) { StringWrites.Add(input); return Task.CompletedTask; }
        public Task WriteAsync(byte[] data)  { ByteWrites.Add(data);    return Task.CompletedTask; }
        public void Resize(ushort cols, ushort rows) => LastResize = (cols, rows);
        public void SendInterrupt() { }
    }

    [Test]
    public async Task SendUserInput_wraps_text_in_a_bracketed_paste_then_carriage_return() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: true);

        await runtime.SendUserInputAsync("hello world");

        // Approvals disabled → one bracketed-paste block then the CR spray (one CR per
        // SubmitCarriageReturnSchedule step) so at least one lands past codex's Enter-suppression
        // window.
        var expectedCrs = PtyHostedAgentRuntime.SubmitCarriageReturnSchedule.Length;
        await Assert.That(pty.StringWrites.Count).IsEqualTo(1 + expectedCrs);
        await Assert.That(pty.StringWrites[0]).IsEqualTo("\e[200~hello world\e[201~");
        await Assert.That(pty.StringWrites.Skip(1)).IsEquivalentTo(Enumerable.Repeat("\r", expectedCrs));
    }

    [Test]
    public async Task RequestGracefulStop_writes_exit_then_carriage_return() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: true);

        await runtime.RequestGracefulStopAsync();

        // "/exit" submits via the same CR spray (a single CR failed to submit it, forcing the
        // SIGTERM fallback).
        var expectedCrs = PtyHostedAgentRuntime.SubmitCarriageReturnSchedule.Length;
        await Assert.That(pty.StringWrites.Count).IsEqualTo(1 + expectedCrs);
        await Assert.That(pty.StringWrites[0]).IsEqualTo("/exit");
        await Assert.That(pty.StringWrites.Skip(1)).IsEquivalentTo(Enumerable.Repeat("\r", expectedCrs));
    }

    /// <summary>"/exit" typed into an open dialog answers it or goes nowhere, so a stop closes the dialog with Esc and
    /// types "/exit" once it has gone.</summary>
    [Test]
    public async Task RequestGracefulStop_closes_an_open_dialog_before_typing_exit() {
        var pty = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        pty.Written = write => { if (write == "\e") runtime.NoteTerminalDialog(false); };
        runtime.NoteTerminalDialog(true);

        await runtime.RequestGracefulStopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(pty.Writes.Take(2)).IsEquivalentTo(["\e", "/exit"], CollectionOrdering.Matching);
    }

    /// <summary>A dialog its Esc did not close still gets the "/exit": the stop's terminate is what follows a failed one.</summary>
    [Test]
    public async Task RequestGracefulStop_types_exit_after_one_esc_when_the_dialog_stays() {
        var pty = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: true);
        runtime.NoteTerminalDialog(true);

        await runtime.RequestGracefulStopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(pty.Writes.Take(2)).IsEquivalentTo(["\e", "/exit"], CollectionOrdering.Matching);
    }

    /// <summary>Claude can go quiet between erasing a dialog and drawing its prompt box again, and an "/exit" typed then
    /// is lost: the stop waits for the prompt box as well as the quiet.</summary>
    [Test]
    public async Task RequestGracefulStop_types_exit_once_the_prompt_box_is_back_after_the_dialog() {
        var time = new FakeTimeProvider();
        var pty  = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        pty.Written = write => {
            if (write != "\e") return;
            runtime.NotePromptShown(false);
            runtime.NoteTerminalDialog(false);
        };
        runtime.NoteTerminalDialog(true);

        var stop = runtime.RequestGracefulStopAsync();
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 3);
        await Assert.That(pty.Writes).IsEquivalentTo(["\e"]).Because("the screen is quiet but the prompt box is not back");

        runtime.NotePromptShown(true);
        await StepAsync(time, TimeSpan.FromSeconds(5), () => stop.IsCompleted);

        await Assert.That(pty.Writes.Take(2)).IsEquivalentTo(["\e", "/exit"], CollectionOrdering.Matching);
    }

    /// <summary>A second Esc inside Claude's double-press window opens the rewind menu, so a stop asked for while one is
    /// under way waits for it instead of closing the dialog again.</summary>
    [Test]
    public async Task Overlapping_graceful_stops_press_esc_and_type_exit_once() {
        var time = new FakeTimeProvider();
        var pty  = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        var first  = runtime.RequestGracefulStopAsync();
        var second = runtime.RequestGracefulStopAsync();
        await StepAsync(time, TimeSpan.FromSeconds(10), () => first.IsCompleted && second.IsCompleted);

        await Assert.That(pty.Writes.Count(w => w == "\e")).IsEqualTo(1);
        await Assert.That(pty.Writes.Count(w => w == "/exit")).IsEqualTo(1);
    }

    /// <summary>A stop that joins one under way learns how that one ended, a failed write included, so it falls back to
    /// the terminate as the first does.</summary>
    [Test]
    public async Task Overlapping_graceful_stops_both_see_a_failed_exit_write() {
        var time = new FakeTimeProvider();
        var pty  = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pty.Hold = write => write == "/exit" ? release.Task : Task.CompletedTask;

        var first  = runtime.RequestGracefulStopAsync();
        var second = runtime.RequestGracefulStopAsync();
        release.SetException(new IOException("the terminal closed"));

        await Assert.That(async () => await first.WaitAsync(TimeSpan.FromSeconds(5))).Throws<IOException>();
        await Assert.That(async () => await second.WaitAsync(TimeSpan.FromSeconds(5))).Throws<IOException>();
    }

    /// <summary>A message holding the lane judges its Enter by the dialog on screen, so a stop that could not take the
    /// lane leaves the dialog alone, and the message reports it was not sent rather than submitting into the redraw.</summary>
    [Test]
    public async Task A_stop_without_the_lane_leaves_the_dialog_to_the_message_holding_it() {
        var time = new FakeTimeProvider();
        var pty  = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pty.Hold = write => write.StartsWith("\e[200~", StringComparison.Ordinal) ? release.Task : Task.CompletedTask;

        var message = runtime.SendUserInputAsync("carry on");
        await WaitHarness.SpinUntilAsync(() => pty.Writes.Count > 0, TimeSpan.FromSeconds(5));
        runtime.NoteTerminalDialog(true);

        var stop = runtime.RequestGracefulStopAsync();
        await StepAsync(time, TimeSpan.FromSeconds(10), () => stop.IsCompleted);
        await Assert.That(pty.Writes).DoesNotContain("\e");

        release.SetResult();
        await StepAsync(time, TimeSpan.FromSeconds(5), () => message.IsCompleted);
        await Assert.That(async () => await message.WaitAsync(TimeSpan.FromSeconds(5))).Throws<IOException>();
    }

    [Test]
    public async Task SendSpecialKey_translates_via_SpecialKeyMap() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System);

        // SpecialKeyMap.ToBytes recognizes PascalCase keys: Escape/Tab/Enter/CtrlC/ArrowUp/
        // ArrowDown/ShiftTab. "Enter" maps to [0x0d].
        await runtime.SendSpecialKeyAsync("Enter");

        await Assert.That(pty.ByteWrites.Count).IsEqualTo(1);
        await Assert.That(pty.ByteWrites[0].Length).IsEqualTo(1);
        await Assert.That(pty.ByteWrites[0][0]).IsEqualTo((byte)0x0d);
    }

    /// <summary>Claude puts a message it had not started answering back in its composer when Escape interrupts it, whether
    /// from a key button or typed at the terminal, so the next message clears it first instead of being joined to it,
    /// unless someone typed at the terminal since.</summary>
    [Test]
    [Arguments("claude", false, false, true)]
    [Arguments("claude", true, false, true)]
    [Arguments("claude", false, true, false)]
    [Arguments("codex", false, false, false)]
    public async Task A_message_after_an_interrupt_clears_the_restored_one_first(string vendor, bool typedEscape, bool typedSince, bool clears) {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime(vendor, pty, TimeProvider.System, approvalsDisabled: true);

        await runtime.SendUserInputAsync("Run the tests.");
        if (typedEscape) await runtime.SendRawInputAsync([0x1b]);
        else await runtime.SendSpecialKeyAsync("Escape");
        if (typedSince) await runtime.SendRawInputAsync("x"u8.ToArray());
        pty.ByteWrites.Clear();
        await runtime.SendUserInputAsync("List the files.");

        await Assert.That(pty.ByteWrites).IsEquivalentTo(clears ? [PtyHostedAgentRuntime.ComposerClearKeys("Run the tests.")] : Array.Empty<byte[]>());
    }

    [Test]
    public async Task SendSpecialKey_unknown_key_writes_nothing() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System);

        await runtime.SendSpecialKeyAsync("definitely-not-a-key");

        await Assert.That(pty.ByteWrites.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Resubmit_writes_one_carriage_return() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System, approvalsDisabled: true);

        await Assert.That(await runtime.ResubmitAsync(() => true)).IsTrue();

        await Assert.That(pty.StringWrites.Count).IsEqualTo(1);
        await Assert.That(pty.StringWrites[0]).IsEqualTo("\r");
    }

    /// <summary>A resubmit queued behind the input lane must not submit the newer round whose delivery
    /// releases it.</summary>
    [Test]
    public async Task Resubmit_queued_behind_the_lane_writes_nothing_once_its_round_is_superseded() {
        var pty     = new GatedRawPty();
        var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System, approvalsDisabled: true);
        var current = true;

        var holder = runtime.SendRawInputAsync([0x1b]);
        await pty.RawWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));

        var resubmit = runtime.ResubmitAsync(() => Volatile.Read(ref current));
        await Assert.That(resubmit.IsCompleted).IsFalse();

        Volatile.Write(ref current, false);
        pty.ReleaseRawWrites();
        await holder.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(await resubmit.WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await Assert.That(string.Join("|", pty.Inner.Writes)).IsEqualTo("\e");
        pty.Inner.Exit();
    }

    /// <summary>A dispatched message a dialog holds back is taken at once, so the key that answers the dialog is not
    /// held behind it; the held messages are written in the order they came once the dialog closes, each submitted
    /// before the next is pasted.</summary>
    [Test]
    public async Task A_dispatched_message_held_by_a_dialog_is_taken_at_once_and_written_once_it_closes() {
        var time = new FakeTimeProvider();
        var pty  = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("codex", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        var first  = await runtime.SendDispatchedInputAsync("first", Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(2));
        var second = await runtime.SendDispatchedInputAsync("second", Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(2));
        await runtime.SendSpecialKeyAsync("Enter").WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That((first.IsCompleted, second.IsCompleted, string.Join("|", pty.Writes))).IsEqualTo((false, false, "\r"));

        runtime.NoteTerminalDialog(false);
        await StepAsync(time, TimeSpan.FromSeconds(10), () => first.IsCompleted && second.IsCompleted);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        var enters = Enumerable.Repeat("\r", PtyHostedAgentRuntime.SubmitCarriageReturnSchedule.Length).ToList();
        await Assert.That(pty.Writes).IsEquivalentTo(
            ["\r", "\e[200~first\e[201~", ..enters, "\e[200~second\e[201~", ..enters], CollectionOrdering.Matching)
            .Because("each message is submitted before the next is pasted, so two never merge into one submit");
        pty.Exit();
    }

    /// <summary>A closing dialog redraws the screen, and a paste landing in that redraw is lost: a message the dialog held
    /// waits until the dialog has stayed gone, the prompt box is back and the screen quiet for the launch prompt's window,
    /// through a redraw that briefly reads as no dialog.</summary>
    [Test]
    public async Task A_held_message_waits_for_the_redraw_after_its_dialog_to_settle() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("codex", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        var written = await runtime.SendDispatchedInputAsync("held", Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(2));

        // Answering redraws the dialog, which can read as gone for a chunk before it is drawn again.
        runtime.NoteTerminalDialog(false);
        await Task.Delay(50);
        runtime.NoteTerminalDialog(true);
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 2);
        await Assert.That(pty.Writes).IsEmpty();

        pty.Emit("redraw");
        await Task.Delay(50);
        runtime.NoteTerminalDialog(false);

        for (var i = 0; i < 4; i++) {
            await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow / 2);
            pty.Emit("redraw");
            await Task.Delay(50);
        }

        await Assert.That(pty.Writes).IsEmpty();

        // Quiet is no proof while the prompt box is still missing: Claude can go silent between erasing a dialog and
        // drawing its prompt again.
        runtime.NotePromptShown(false);
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 4);
        await Assert.That(pty.Writes).IsEmpty();

        runtime.NotePromptShown(true);
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 4, () => written.IsCompleted);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~held\e[201~");
        pty.Exit();
    }

    /// <summary>A dispatched message that meets a dialog opening between its paste and its Enter is let go at once, as
    /// one held from the start is: the daemon handles server messages one at a time, and the key that answers the dialog
    /// comes as the next one.</summary>
    [Test]
    public async Task A_dispatched_message_that_meets_a_dialog_mid_write_is_let_go() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);

        var dispatched = runtime.SendDispatchedInputAsync("carry on", Guid.NewGuid());
        await Task.Delay(100);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~carry on\e[201~");

        runtime.NoteTerminalDialog(true);
        var written = await dispatched.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(written.IsCompleted).IsFalse();
        pty.Exit();
    }

    /// <summary>A message sent with no dispatch, from the desktop or a local client, lands after one a dialog holds, not in
    /// the redraw the held one waits out.</summary>
    [Test]
    public async Task Input_sent_while_a_message_is_held_lands_after_it() {
        var time = new FakeTimeProvider();
        var pty  = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("codex", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        var held  = await runtime.SendDispatchedInputAsync("held", Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(2));
        var local = runtime.SendUserInputAsync("local");
        runtime.NoteTerminalDialog(false);
        await StepAsync(time, TimeSpan.FromSeconds(10), () => held.IsCompleted && local.IsCompleted);
        await Task.WhenAll(held, local).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(pty.Writes.Where(w => w.StartsWith("\e[200~", StringComparison.Ordinal)))
            .IsEquivalentTo(["\e[200~held\e[201~", "\e[200~local\e[201~"], CollectionOrdering.Matching);
        pty.Exit();
    }

    /// <summary>A turn the dialog interrupted keeps drawing once it is answered, so the screen never goes quiet: with the
    /// prompt box on screen, a held message goes once the quiet window has passed since the dialog closed.</summary>
    [Test]
    public async Task A_held_message_does_not_wait_out_a_turn_that_keeps_drawing() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("codex", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        await runtime.SendDispatchedInputAsync("held", Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(2));
        runtime.NotePromptShown(true);
        runtime.NoteTerminalDialog(false);

        bool Pasted() => pty.Writes.Contains("\e[200~held\e[201~");

        // Two quiet windows of steady output, far short of the settle's 10 s cap.
        for (var i = 0; i < 8 && !Pasted(); i++) {
            pty.Emit("spinner");
            await Task.Delay(30);
            await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow / 4);
        }

        await Assert.That(Pasted()).IsTrue().Because("the turn's output must not hold the message to the settle's cap");
        pty.Exit();
    }

    /// <summary>Under steady output, a held message waits for the prompt box to have stood a quiet window, counted from
    /// when it last came back: not from when the dialog closed, nor across a moment it was gone.</summary>
    [Test]
    public async Task A_held_message_waits_for_the_prompt_box_to_stand_a_quiet_window() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("codex", pty, time, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        await runtime.SendDispatchedInputAsync("held", Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(2));
        runtime.NotePromptShown(false);
        runtime.NoteTerminalDialog(false);

        bool Pasted() => pty.Writes.Contains("\e[200~held\e[201~");

        async Task DrawAsync(int quarters) {
            for (var i = 0; i < quarters; i++) {
                pty.Emit("spinner");
                await Task.Delay(30);
                time.Advance(PtyHostedAgentRuntime.LaunchPromptQuietWindow / 4);
                await Task.Delay(10);
            }
        }

        await DrawAsync(6);
        runtime.NotePromptShown(true);
        await DrawAsync(3);
        await Assert.That(Pasted()).IsFalse().Because("the prompt box has stood only three quarters of a quiet window");

        runtime.NotePromptShown(false);
        runtime.NotePromptShown(true);
        await DrawAsync(3);
        await Assert.That(Pasted()).IsFalse().Because("the prompt box went and came back three quarters of a window ago");

        await DrawAsync(5);
        await Assert.That(Pasted()).IsTrue();
        pty.Exit();
    }

    /// <summary>A message held when the agent is asked to stop is not written behind the stop, and its write reports the
    /// loss.</summary>
    [Test]
    public async Task A_message_held_through_a_stop_reports_it_was_not_written() {
        var pty = new RecordingScriptedPtyProcess();
        await using var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System, approvalsDisabled: true);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        var written = await runtime.SendDispatchedInputAsync("held", Guid.NewGuid()).WaitAsync(TimeSpan.FromSeconds(2));
        pty.Exit();

        await Assert.That(async () => await written.WaitAsync(TimeSpan.FromSeconds(10))).Throws<IOException>();
        await Assert.That(pty.Writes.Any(w => w.Contains("held", StringComparison.Ordinal))).IsFalse();
    }

    /// <summary>A dialog's default option would take the Enter.</summary>
    [Test]
    public async Task Resubmit_is_withheld_while_a_dialog_shows() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System, approvalsDisabled: true);
        runtime.NoteTerminalDialog(true);

        await Assert.That(await runtime.ResubmitAsync(() => true)).IsFalse();

        await Assert.That(pty.StringWrites.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(9)]
    [Arguments(1000)]
    [Arguments(1002)]
    [Arguments(1003)]
    public async Task Wheel_reports_are_dropped_after_the_source_disables_mouse_tracking(int mode) {
        var pty = new RecordingPty();
        await using var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System);
        var report = "\e[<64;10;5M"u8.ToArray();
        Remote.Models.TerminalScrollKey.TryCreate(report, out var key);
        await runtime.SendSpecialKeyAsync(key);
        await Assert.That(pty.ByteWrites).IsEmpty();

        pty.Output.Enqueue(System.Text.Encoding.UTF8.GetBytes($"\e[?{mode}"));
        pty.Output.Enqueue("h"u8.ToArray());
        await foreach (var _ in runtime.ReadOutputAsync()) { }
        await runtime.SendSpecialKeyAsync(key);
        await Assert.That(pty.ByteWrites.Single()).IsEquivalentTo(report);

        pty.Output.Enqueue(System.Text.Encoding.UTF8.GetBytes($"\e[?{mode}l"));
        await foreach (var _ in runtime.ReadOutputAsync()) { }
        await runtime.SendSpecialKeyAsync(key);
        await runtime.SendSpecialKeyAsync("Enter");
        await Assert.That(pty.ByteWrites.Count).IsEqualTo(2);
        await Assert.That(pty.ByteWrites[^1]).IsEquivalentTo(new byte[] { 0x0d });
    }

    [Test]
    public async Task SendRawInput_writes_bytes_verbatim() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System);
        var data    = new byte[] { 1, 2, 3 };

        await runtime.SendRawInputAsync(data);

        await Assert.That(pty.ByteWrites.Count).IsEqualTo(1);
        await Assert.That(pty.ByteWrites[0].Length).IsEqualTo(data.Length);
        await Assert.That(pty.ByteWrites[0][0]).IsEqualTo(data[0]);
        await Assert.That(pty.ByteWrites[0][1]).IsEqualTo(data[1]);
        await Assert.That(pty.ByteWrites[0][2]).IsEqualTo(data[2]);
    }

    [Test]
    public async Task Resize_forwards_to_pty() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System);

        runtime.Resize(100, 30);

        await Assert.That(pty.LastResize).IsEqualTo(((ushort)100, (ushort)30));
    }

    [Test]
    public async Task Vendor_and_pid_are_exposed_from_the_wrapped_pty() {
        var runtime = new PtyHostedAgentRuntime("codex", new RecordingPty(), TimeProvider.System);

        await Assert.That(runtime.Vendor).IsEqualTo("codex");
        await Assert.That(runtime.Pid).IsEqualTo(4321);
    }

    [Test]
    public async Task SubmitAsync_stops_sending_carriage_returns_once_the_process_has_exited() {
        // The ~2.4s submit schedule can outlive the reviewer: HasExited becomes true right after
        // the paste write (before any CR) → the guard must short-circuit, sending zero CRs.
        var pty     = new ClosablePty(exitedAfter: writes => writes >= 1);
        var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System, approvalsDisabled: true);

        await runtime.SendUserInputAsync("hi");

        await Assert.That(pty.Writes.Count).IsEqualTo(1);                   // just the paste, no CRs
        await Assert.That(pty.Writes[0].StartsWith("\e[200~", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task SubmitAsync_swallows_a_pipe_closed_write_and_stops() {
        // The race where HasExited hasn't flipped yet but the reviewer's pipe is already closing:
        // the CR write throws a pipe-closed IOException. SendUserInputAsync must NOT propagate it
        // (a benign post-exit write) and must send no further CRs.
        var pty     = new ClosablePty(throwOnCrIndex: 0);
        var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System, approvalsDisabled: true);

        await runtime.SendUserInputAsync("hi");   // must complete without throwing

        await Assert.That(pty.Writes.Count).IsEqualTo(2);                   // paste + the CR that threw
        await Assert.That(pty.Writes[1]).IsEqualTo("\r");
    }

    [Test]
    public async Task SendUserInput_sends_a_single_CR_when_approvals_are_enabled() {
        // Interactive session (approvals enabled → a prompt is possible): submit with ONE CR so a
        // stray Enter can't accept a live approval dialog — never the multi-CR spray.
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("codex", pty, TimeProvider.System, approvalsDisabled: false);

        await runtime.SendUserInputAsync("hello");

        await Assert.That(pty.StringWrites.Count).IsEqualTo(2);   // paste + exactly one CR
        await Assert.That(pty.StringWrites[0]).IsEqualTo("\e[200~hello\e[201~");
        await Assert.That(pty.StringWrites[1]).IsEqualTo("\r");
    }

    const string ReadyBanner = "\e[?2004hbanner";

    static Task PumpAsync(PtyHostedAgentRuntime runtime) =>
        Task.Run(async () => { await foreach (var _ in runtime.ReadOutputAsync()) { } });

    /// <summary>Drains the runtime's output and counts the chunks it has finished reading, so a test
    /// can know a mode change has landed before it moves the clock.</summary>
    sealed class CountingPump {
        int _consumed;

        public CountingPump(PtyHostedAgentRuntime runtime) =>
            _ = Task.Run(async () => {
                await foreach (var _ in runtime.ReadOutputAsync()) Interlocked.Increment(ref _consumed);
            });

        public async Task EmitAsync(RecordingScriptedPtyProcess pty, string text) {
            var target = Volatile.Read(ref _consumed) + 1;
            pty.Emit(text);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (Volatile.Read(ref _consumed) < target && DateTime.UtcNow < deadline) await Task.Delay(5);

            if (Volatile.Read(ref _consumed) < target) throw new TimeoutException("The runtime did not read the emitted output.");
        }
    }

    /// <summary>Advances the fake clock by <paramref name="span"/> in slices, yielding between them so
    /// timer continuations run. For a step where nothing is meant to happen.</summary>
    static async Task AdvanceAsync(FakeTimeProvider time, TimeSpan span) {
        for (var advanced = TimeSpan.Zero; advanced < span; advanced += TimeSpan.FromMilliseconds(250)) {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(10);
        }
    }

    /// <summary>Advances the fake clock in slices, yielding between them so timer continuations
    /// run, until <paramref name="done"/> or the span is used up.</summary>
    static async Task StepAsync(FakeTimeProvider time, TimeSpan span, Func<bool> done) {
        var step = TimeSpan.FromMilliseconds(250);

        for (var advanced = TimeSpan.Zero; advanced <= span + span / 2 && !done(); advanced += step) {
            time.Advance(step);
            await Task.Delay(10);
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!done() && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    /// <summary>The launch prompt owns the input lane from the start, so a message the user sends
    /// while the TUI is still starting lands after it, never before.</summary>
    [Test]
    public async Task Launch_prompt_lands_before_a_follow_up_sent_during_startup() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        var followUp = runtime.SendUserInputAsync("and test it");
        _ = PumpAsync(runtime);
        pty.Emit("banner");

        await followUp.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(string.Join("|", pty.Writes))
            .IsEqualTo("\e[200~build it\e[201~|\r|\e[200~and test it\e[201~|\r");
        pty.Exit();
    }

    /// <summary>Output that keeps coming, such as a startup spinner, postpones the paste until it stops.</summary>
    [Test]
    public async Task Launch_prompt_waits_until_startup_output_stops() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Emit("spinner");
        await Task.Delay(100);

        time.Advance(TimeSpan.FromMilliseconds(300));
        await Task.Delay(50);
        pty.Emit("spinner");
        await Task.Delay(100);
        time.Advance(TimeSpan.FromMilliseconds(300));
        await Task.Delay(100);

        await Assert.That(pty.Writes).IsEmpty();

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow, () => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        pty.Exit();
    }

    /// <summary>ConPTY's preamble arrives, then goes quiet while the agent is still booting. Pasting
    /// in that silence leaves the prompt in the composer with its submitting CR lost, so the paste
    /// waits for the agent to enable bracketed paste.</summary>
    [Test]
    public async Task Launch_prompt_waits_for_the_tui_to_enable_bracketed_paste() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, readyOnBracketedPaste: true);

        runtime.DeliverLaunchPrompt("build it");
        var pump = new CountingPump(runtime);
        await pump.EmitAsync(pty, "\e[?9001h\e[?1004h");
        await pump.EmitAsync(pty, "\e[?25l\e[2J\e[m\e[H\e]0;claude\a\e[?25h");

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 4);
        await Task.Delay(100);
        await Assert.That(pty.Writes).IsEmpty();

        await pump.EmitAsync(pty, ReadyBanner);
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow / 2);
        await Task.Delay(100);
        await Assert.That(pty.Writes).IsEmpty();

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow, () => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        pty.Exit();
    }

    /// <summary>Readiness is the mode as it stands when the quiet window ends: a TUI that turns
    /// bracketed paste off again is not ready, however quiet it has been since turning it on.</summary>
    [Test]
    public async Task Launch_prompt_waits_again_when_the_tui_turns_bracketed_paste_off() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, readyOnBracketedPaste: true);

        runtime.DeliverLaunchPrompt("build it");
        var pump = new CountingPump(runtime);
        await pump.EmitAsync(pty, ReadyBanner);
        time.Advance(TimeSpan.FromMilliseconds(250));
        await Task.Delay(50);
        await pump.EmitAsync(pty, "\e[?2004l");

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 4);
        await Task.Delay(100);
        await Assert.That(pty.Writes).IsEmpty();

        await pump.EmitAsync(pty, ReadyBanner);
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow / 2);
        await Task.Delay(100);
        await Assert.That(pty.Writes).IsEmpty();

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow, () => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        pty.Exit();
    }

    /// <summary>A TUI that never settles still gets its prompt once the startup wait expires.</summary>
    [Test]
    public async Task Launch_prompt_is_pasted_when_the_startup_wait_expires_without_output() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait, () => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        await StepAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay, () => runtime.LaunchPromptDelivery!.IsCompleted);
        await Assert.That(await runtime.LaunchPromptDelivery!).IsEqualTo(LaunchPromptOutcome.DeliveredAfterMaxWait);
        pty.Exit();
    }

    /// <summary>A TUI that has not turned raw input on yet would receive the submit CR as LF, so the
    /// prompt waits for raw input however long startup takes, then for the quiet window after it.</summary>
    [Test]
    public async Task Launch_prompt_waits_for_the_terminal_to_stop_cooking_input() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess { IsInputCooked = true };
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        await Task.Delay(100);

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait * 2);
        await Assert.That(pty.Writes).IsEmpty();

        pty.IsInputCooked = false;
        time.Advance(TimeSpan.FromMilliseconds(250));
        await Task.Delay(100);
        await Assert.That(pty.Writes).IsEmpty();

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow + PtyHostedAgentRuntime.SingleSubmitDelay,
            () => runtime.LaunchPromptDelivery!.IsCompleted);

        await Assert.That(await runtime.LaunchPromptDelivery!).IsEqualTo(LaunchPromptOutcome.Delivered);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~build it\e[201~|\r");
        pty.Exit();
    }

    /// <summary>A startup dialog goes quiet while it waits for an answer. Pasting then would let the
    /// submit Enter pick its default option, so the prompt waits for the dialog however long it
    /// stays, then for the redraw after it to settle.</summary>
    [Test]
    public async Task Launch_prompt_waits_for_a_startup_dialog_to_close() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Emit("dialog");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait * 2);
        await Assert.That(pty.Writes).IsEmpty();

        await runtime.SendRawInputAsync("\r"u8.ToArray()).WaitAsync(TimeSpan.FromSeconds(2));
        pty.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(false);

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow + PtyHostedAgentRuntime.SingleSubmitDelay,
            () => runtime.LaunchPromptDelivery!.IsCompleted);

        await Assert.That(await runtime.LaunchPromptDelivery!).IsEqualTo(LaunchPromptOutcome.Delivered);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\r|\e[200~build it\e[201~|\r");
        pty.Exit();
    }

    /// <summary>A dialog drawn after the paste holds the submit until it is answered, and the answer
    /// itself is not held behind the waiting submit.</summary>
    [Test]
    public async Task Launch_prompt_submit_waits_for_a_dialog_that_appears_after_the_paste() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow, () => pty.Writes.Count >= 1);
        runtime.NoteTerminalDialog(true);

        await AdvanceAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay * 4);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~build it\e[201~");

        await runtime.SendRawInputAsync([0x1b]).WaitAsync(TimeSpan.FromSeconds(2));
        runtime.NoteTerminalDialog(false);

        await StepAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay, () => runtime.LaunchPromptDelivery!.IsCompleted);
        await Assert.That(await runtime.LaunchPromptDelivery!).IsEqualTo(LaunchPromptOutcome.Delivered);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~build it\e[201~|\e|\r");
        pty.Exit();
    }

    /// <summary>A dialog that opens while the delivery waits for the input lane, behind a viewer's
    /// keystroke, must not get the paste: the delivery checks again once it holds the lane.</summary>
    [Test]
    public async Task Launch_prompt_is_held_for_a_dialog_that_opens_while_it_waits_for_the_lane() {
        var time    = new FakeTimeProvider();
        var pty     = new GatedRawPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Inner.Emit("banner");
        await Task.Delay(100);

        var key = runtime.SendRawInputAsync([0x1b]);
        await pty.RawWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 2);

        runtime.NoteTerminalDialog(true);
        pty.ReleaseRawWrites();
        await key.WaitAsync(TimeSpan.FromSeconds(5));
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait * 2);
        await Assert.That(string.Join("|", pty.Inner.Writes)).IsEqualTo("\e");

        pty.Inner.Emit("composer");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(false);
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow + PtyHostedAgentRuntime.SingleSubmitDelay,
            () => runtime.LaunchPromptDelivery!.IsCompleted);

        await Assert.That(await runtime.LaunchPromptDelivery!).IsEqualTo(LaunchPromptOutcome.Delivered);
        await Assert.That(string.Join("|", pty.Inner.Writes)).IsEqualTo("\e|\e[200~build it\e[201~|\r");
        pty.Inner.Exit();
    }

    /// <summary>A second dialog can open while the submit waits to retake the lane after the first:
    /// the submit holds for every dialog, not only the one it first saw.</summary>
    [Test]
    public async Task Launch_prompt_submit_waits_for_a_dialog_that_follows_another() {
        var time    = new FakeTimeProvider();
        var pty     = new GatedRawPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Inner.Emit("banner");
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow, () => pty.Inner.Writes.Count >= 1);
        runtime.NoteTerminalDialog(true);
        await AdvanceAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay * 2);

        var answer = runtime.SendRawInputAsync([0x1b]);
        await pty.RawWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        runtime.NoteTerminalDialog(false);
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);
        pty.ReleaseRawWrites();
        await answer.WaitAsync(TimeSpan.FromSeconds(5));

        await AdvanceAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay * 4);
        await Assert.That(string.Join("|", pty.Inner.Writes)).IsEqualTo("\e[200~build it\e[201~|\e");

        runtime.NoteTerminalDialog(false);
        await StepAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay, () => runtime.LaunchPromptDelivery!.IsCompleted);
        await Assert.That(string.Join("|", pty.Inner.Writes)).IsEqualTo("\e[200~build it\e[201~|\e|\r");
        pty.Inner.Exit();
    }

    /// <summary>An unattended launch submits with a spray of CRs; a dialog that comes up mid-spray holds
    /// the rest of it, so no CR answers the dialog.</summary>
    [Test]
    public async Task An_unattended_launch_holds_its_submit_spray_for_a_dialog() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: true);

        runtime.DeliverLaunchPrompt("review it");
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow, () => pty.Writes.Count >= 1);
        await StepAsync(time, PtyHostedAgentRuntime.SubmitCarriageReturnSchedule[0], () => pty.Writes.Count >= 2);
        runtime.NoteTerminalDialog(true);

        await AdvanceAsync(time, TimeSpan.FromSeconds(3));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~review it\e[201~|\r");

        runtime.NoteTerminalDialog(false);
        await StepAsync(time, TimeSpan.FromSeconds(3), () => runtime.LaunchPromptDelivery!.IsCompleted);
        await Assert.That(pty.Writes.Count(w => w == "\r")).IsEqualTo(PtyHostedAgentRuntime.SubmitCarriageReturnSchedule.Length);
        pty.Exit();
    }

    /// <summary>A message the daemon already holds when a dialog opens would be typed into the dialog
    /// and taken as its answer, so it waits until the dialog closes, and the answer is not held behind
    /// it.</summary>
    [Test]
    public async Task A_message_waits_for_an_open_dialog_to_close_before_it_is_pasted() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);

        runtime.NoteTerminalDialog(true);
        var send = runtime.SendUserInputAsync("carry on");

        await AdvanceAsync(time, TimeSpan.FromSeconds(5));
        await Assert.That(pty.Writes).IsEmpty();

        await runtime.SendRawInputAsync("1"u8.ToArray()).WaitAsync(TimeSpan.FromSeconds(2));
        runtime.NoteTerminalDialog(false);

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow + PtyHostedAgentRuntime.SingleSubmitDelay * 2, () => send.IsCompleted);
        await send;
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("1|\e[200~carry on\e[201~|\r");
        pty.Exit();
    }

    /// <summary>A dialog drawn between a message's paste and its submit holds the submit Enter, which
    /// would otherwise pick the dialog's default option, and once it closes the Enter waits out the
    /// redraw, which would swallow it with nothing to resubmit it.</summary>
    [Test]
    public async Task A_message_submit_waits_for_a_dialog_that_appears_after_the_paste() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);
        _ = PumpAsync(runtime);
        pty.Emit("composer");
        await Task.Delay(100);

        var send = runtime.SendUserInputAsync("carry on");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);

        await AdvanceAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay * 4);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~carry on\e[201~");

        // The daemon reads the dialog as closed from the redraw that erases it, after the read counted as output.
        await runtime.SendRawInputAsync([0x1b]).WaitAsync(TimeSpan.FromSeconds(2));
        pty.Emit("redraw");
        await Task.Delay(50);
        runtime.NoteTerminalDialog(false);

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow / 2);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~carry on\e[201~|\e");

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow + PtyHostedAgentRuntime.SingleSubmitDelay * 2, () => send.IsCompleted);
        await send;
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e[200~carry on\e[201~|\e|\r");
        pty.Exit();
    }

    /// <summary>A stop while a message waits on a dialog fails the message rather than typing it into
    /// the dialog, or behind the stop's "/exit" once the dialog closes.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_message_waiting_on_a_dialog_is_not_pasted_once_a_stop_is_asked_for(bool dialogClosesAfterStop) {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.NoteTerminalDialog(true);
        var send = runtime.SendUserInputAsync("carry on");
        await AdvanceAsync(time, TimeSpan.FromSeconds(1));

        var stop = runtime.RequestGracefulStopAsync();
        if (dialogClosesAfterStop) runtime.NoteTerminalDialog(false);
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted && stop.IsCompleted);

        await Assert.That(async () => await send).Throws<IOException>();
        await Assert.That(pty.Writes.Any(w => w.Contains("carry on"))).IsFalse();
        pty.Exit();
    }

    /// <summary>A dialog can open and close while a message waits for the lane behind a viewer's key,
    /// and a stop asked for meanwhile writes "/exit" without the lane: the message must not follow it.</summary>
    [Test]
    public async Task A_message_that_gets_the_lane_after_a_stop_is_not_pasted() {
        var time    = new FakeTimeProvider();
        var pty     = new GatedRawPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        var key = runtime.SendRawInputAsync([0x1b]);
        await pty.RawWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        var send = runtime.SendUserInputAsync("carry on");

        runtime.NoteTerminalDialog(true);
        var stop = runtime.RequestGracefulStopAsync();
        runtime.NoteTerminalDialog(false);
        await StepAsync(time, PtyHostedAgentRuntime.GracefulStopLaneWait * 2, () => stop.IsCompleted);

        pty.ReleaseRawWrites();
        await key.WaitAsync(TimeSpan.FromSeconds(5));
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted);

        await Assert.That(async () => await send).Throws<IOException>();
        await Assert.That(pty.Inner.Writes.Any(w => w.Contains("carry on"))).IsFalse();
        pty.Inner.Exit();
    }

    /// <summary>A message pasted before a dialog opened, and left unsubmitted because the agent stopped
    /// or exited while the dialog showed, is a failed delivery, not a delivered one, even when the
    /// dialog closes before the submit gets the lane back.</summary>
    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task A_message_whose_submit_a_dialog_withheld_until_the_agent_ended_fails(bool exits, bool dialogCloses) {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        var send = runtime.SendUserInputAsync("carry on");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);
        await AdvanceAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay * 4);

        if (exits) pty.Exit();
        else _ = runtime.RequestGracefulStopAsync();
        if (dialogCloses) runtime.NoteTerminalDialog(false);
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted);
        await AdvanceAsync(time, TimeSpan.FromSeconds(1));

        await Assert.That(async () => await send).Throws<IOException>();
        var expected = exits ? "\e[200~carry on\e[201~" : "\e[200~carry on\e[201~|\e|/exit|\r";
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(expected);
        pty.Exit();
    }

    /// <summary>A repeated stop after the dialog closed does not undo the first stop, which was asked
    /// for while the dialog held the message.</summary>
    [Test]
    public async Task A_second_stop_after_the_dialog_closed_still_withholds_the_submit() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        var send = runtime.SendUserInputAsync("carry on");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);
        await AdvanceAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay * 4);

        _ = runtime.RequestGracefulStopAsync();
        runtime.NoteTerminalDialog(false);
        _ = runtime.RequestGracefulStopAsync();
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted);

        await Assert.That(async () => await send).Throws<IOException>();
        pty.Exit();
    }

    /// <summary>The unattended spray stops at an exit before asking about dialogs, so an exit while a
    /// dialog held the pasted message fails it there too.</summary>
    [Test]
    public async Task An_unattended_message_held_by_a_dialog_when_the_agent_exits_fails() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: true);

        var send = runtime.SendUserInputAsync("carry on");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);
        pty.Exit();
        await StepAsync(time, TimeSpan.FromSeconds(3), () => send.IsCompleted);

        await Assert.That(async () => await send).Throws<IOException>();
        await Assert.That(pty.Writes.Count(w => w == "\r")).IsEqualTo(0);
    }

    /// <summary>A stop asked for only after the dialog closed did not cut its wait short: the message is
    /// submitted as with any stop that finds no dialog open.</summary>
    [Test]
    public async Task A_message_submit_is_not_withheld_by_a_stop_after_its_dialog_closed() {
        var time    = new FakeTimeProvider();
        var pty     = new GatedRawPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        var send = runtime.SendUserInputAsync("carry on");
        await Task.Delay(100);
        runtime.NoteTerminalDialog(true);
        await AdvanceAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay * 4);

        var answer = runtime.SendRawInputAsync([0x1b]);
        await pty.RawWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        runtime.NoteTerminalDialog(false);
        var stop = runtime.RequestGracefulStopAsync();
        await StepAsync(time, PtyHostedAgentRuntime.GracefulStopLaneWait * 2, () => stop.IsCompleted);

        pty.ReleaseRawWrites();
        await answer.WaitAsync(TimeSpan.FromSeconds(5));
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted);

        await send;
        await Assert.That(pty.Inner.Writes[^1]).IsEqualTo("\r");
        pty.Inner.Exit();
    }

    /// <summary>Starts a launch whose hooks report its turns and runs it to the first submit.</summary>
    static async Task<(PtyHostedAgentRuntime Runtime, RecordingScriptedPtyProcess Pty)> SubmittedConfirmingLaunchAsync(FakeTimeProvider time) {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, confirmsLaunchPrompt: true);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        await StepAsync(time, TimeSpan.FromSeconds(3), () => pty.Writes.Count >= 2);

        return (runtime, pty);
    }

    const string PastedAndSubmitted = "\e[200~build it\e[201~|\r";

    /// <summary>A turn reported after the paste proves the prompt went, so no second Enter follows:
    /// it would submit an empty turn.</summary>
    [Test]
    public async Task A_relayed_turn_confirms_the_launch_prompt_without_a_second_enter() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingLaunchAsync(time);

        runtime.NoteTurnRelayed();
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait * 2);

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.Confirmed);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);
        await Assert.That(await runtime.LaunchPromptSubmitted).IsTrue();
        pty.Exit();
    }

    /// <summary>Under ConPTY a later Enter submits a paste the first one missed, so a prompt no turn
    /// followed is submitted once more. A turn reported before the paste is no evidence for it.</summary>
    [Test]
    public async Task A_launch_prompt_no_turn_followed_is_submitted_once_more() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, confirmsLaunchPrompt: true);

        runtime.DeliverLaunchPrompt("build it");
        runtime.NoteTurnRelayed();
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        await StepAsync(time, TimeSpan.FromSeconds(3), () => pty.Writes.Count >= 2);

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait - TimeSpan.FromSeconds(1));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);

        await StepAsync(time, TimeSpan.FromSeconds(2), () => pty.Writes.Count >= 3);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted + "|\r");

        runtime.NoteTurnRelayed();
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.ConfirmedAfterResubmit);
        await Assert.That(runtime.LaunchPromptUnconfirmed).IsFalse();
        pty.Exit();
    }

    /// <summary>A prompt no turn followed even after the second Enter is reported unconfirmed, and gets
    /// no third; the report stands until a turn is relayed.</summary>
    [Test]
    public async Task A_launch_prompt_unseen_after_the_second_enter_is_reported_unconfirmed() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingLaunchAsync(time);

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait * 2, () => runtime.LaunchPromptDelivery!.IsCompleted);
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.NotConfirmed);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted + "|\r");
        await Assert.That(runtime.LaunchPromptUnconfirmed).IsTrue();

        runtime.NoteTurnRelayed();
        await Assert.That(runtime.LaunchPromptUnconfirmed).IsFalse();
        pty.Exit();
    }

    /// <summary>An Enter sent while a dialog shows would pick one of its options, so none goes until it
    /// closes, and the wait for a turn starts over from then.</summary>
    [Test]
    public async Task No_second_enter_is_sent_while_a_dialog_shows() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingLaunchAsync(time);

        runtime.NoteTerminalDialog(true);
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait * 3);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);

        runtime.NoteTerminalDialog(false);
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait - TimeSpan.FromSeconds(1));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);

        runtime.NoteTurnRelayed();
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.Confirmed);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);
        pty.Exit();
    }

    /// <summary>A follow-up waits until the launch prompt is confirmed, so it is never pasted into a
    /// composer the launch prompt still sits in.</summary>
    [Test]
    public async Task A_follow_up_waits_for_the_launch_prompt_to_be_confirmed() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingLaunchAsync(time);

        var followUp = runtime.SendUserInputAsync("and test it");
        await Task.Delay(100);
        await Assert.That(followUp.IsCompleted).IsFalse();

        runtime.NoteTurnRelayed();
        await StepAsync(time, TimeSpan.FromSeconds(2), () => followUp.IsCompleted);

        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted + "|\e[200~and test it\e[201~|\r");
        pty.Exit();
    }

    const string FollowUpSubmitted = PastedAndSubmitted + "|\e[200~and test it\e[201~|\r";

    /// <param name="composer">What the prompt box reads as the message is pasted; null leaves the box unread.</param>
    static async Task<(PtyHostedAgentRuntime Runtime, RecordingScriptedPtyProcess Pty)> SubmittedConfirmingFollowUpAsync(
            FakeTimeProvider time, string? composer = null) {
        var (runtime, pty) = await SubmittedConfirmingLaunchAsync(time);
        runtime.NoteTurnRelayed();
        await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));
        if (composer is not null) runtime.NotePromptShown(true, composer);

        var send = runtime.SendUserInputAsync("and test it");
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted);
        await send;

        return (runtime, pty);
    }

    /// <summary>A message the agent took no turn for is submitted once more: a large paste can still be
    /// arriving when the first Enter lands, which then becomes a newline in it.</summary>
    [Test]
    public async Task A_message_no_turn_followed_is_submitted_once_more() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time);

        await AdvanceAsync(time, PtyHostedAgentRuntime.FollowUpConfirmWait - TimeSpan.FromSeconds(1));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(FollowUpSubmitted);

        await StepAsync(time, TimeSpan.FromSeconds(2), () => pty.Writes.Count >= 5);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(FollowUpSubmitted + "|\r");

        runtime.NoteTurnRelayed();
        var outcome = await runtime.FollowUpConfirmation!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.ConfirmedAfterResubmit);
        pty.Exit();
    }

    /// <summary>An empty input frame writes nothing to the composer, so it does not hold back the
    /// second Enter.</summary>
    [Test]
    public async Task An_empty_input_frame_does_not_withhold_the_second_enter() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time);

        await runtime.SendRawInputAsync([]);
        await StepAsync(time, PtyHostedAgentRuntime.FollowUpConfirmWait + TimeSpan.FromSeconds(1), () => pty.Writes.Count(w => w == "\r") >= 3);

        await Assert.That(pty.Writes.Count(w => w == "\r")).IsEqualTo(3);
        pty.Exit();
    }

    /// <summary>A viewer's terminal answering the agent's own query changes nothing in its composer,
    /// so it does not hold back the second Enter.</summary>
    [Test]
    public async Task A_terminal_reply_does_not_withhold_the_second_enter() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time);

        await runtime.SendRawInputAsync("\e[12;40R"u8.ToArray());
        await StepAsync(time, PtyHostedAgentRuntime.FollowUpConfirmWait + TimeSpan.FromSeconds(1), () => pty.Writes.Count(w => w == "\r") >= 3);

        await Assert.That(pty.Writes.Count(w => w == "\r")).IsEqualTo(3);
        pty.Exit();
    }

    /// <summary>A key typed while the launch prompt awaits its turn may sit in the composer, and a
    /// second Enter would submit it, so none follows.</summary>
    [Test]
    public async Task A_launch_prompt_gets_no_second_enter_once_someone_types_at_the_agent() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingLaunchAsync(time);

        await runtime.SendRawInputAsync("x"u8.ToArray());
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait * 2, () => runtime.LaunchPromptDelivery!.IsCompleted);
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.NotConfirmed);
        await Assert.That(pty.Writes.Count(w => w == "\r")).IsEqualTo(1);
        pty.Exit();
    }

    /// <summary>A write parked in the input lane holds neither the Enter nor the verdict past
    /// <see cref="PtyHostedAgentRuntime.ResubmitLaneWait"/>.</summary>
    [Test]
    public async Task A_confirmation_stops_waiting_for_a_lane_a_parked_write_holds() {
        var time    = new FakeTimeProvider();
        var pty     = new GatedRawPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, confirmsLaunchPrompt: true);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Inner.Emit("banner");
        await StepAsync(time, TimeSpan.FromSeconds(3), () => pty.Inner.Writes.Count >= 2);
        runtime.NoteTurnRelayed();
        await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        var send = runtime.SendUserInputAsync("and test it");
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted);
        await send;
        var confirmation = runtime.FollowUpConfirmation!;

        var parked = runtime.SendRawInputAsync("\e[12;40R"u8.ToArray());
        await pty.RawWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        await StepAsync(time, PtyHostedAgentRuntime.FollowUpConfirmWait + PtyHostedAgentRuntime.ResubmitLaneWait + TimeSpan.FromSeconds(1),
            () => confirmation.IsCompleted);

        await Assert.That(await confirmation.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(LaunchPromptOutcome.NotConfirmed);
        await Assert.That(pty.Inner.Writes.Count(w => w == "\r")).IsEqualTo(2);
        pty.ReleaseRawWrites();
        await parked.WaitAsync(TimeSpan.FromSeconds(5));
        pty.Inner.Exit();
    }

    /// <summary>A second message sent before the first's turn is reported shares its wait, so the
    /// one turn confirms both and neither reports a miss.</summary>
    [Test]
    public async Task One_reported_turn_confirms_every_message_still_waiting_for_one() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time);
        var first = runtime.FollowUpConfirmation!;

        var send = runtime.SendUserInputAsync("and ship it");
        await StepAsync(time, TimeSpan.FromSeconds(2), () => send.IsCompleted);
        await send;
        var second = runtime.FollowUpConfirmation!;

        runtime.NoteTurnRelayed();

        await Assert.That(await first.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(LaunchPromptOutcome.Confirmed);
        await Assert.That(await second.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(LaunchPromptOutcome.Confirmed);
        pty.Exit();
    }

    /// <summary>A key typed at the agent after the message may sit in its composer, and a second Enter
    /// would submit it, so none follows.</summary>
    [Test]
    public async Task A_message_gets_no_second_enter_once_someone_types_at_the_agent() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time);

        await runtime.SendRawInputAsync("x"u8.ToArray());
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait * 2, () => runtime.FollowUpConfirmation!.IsCompleted);
        var outcome = await runtime.FollowUpConfirmation!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.NotConfirmed);
        await Assert.That(pty.Writes.Count(w => w == "\r")).IsEqualTo(2);
        pty.Exit();
    }

    /// <summary>A prompt box that reads as it did before the paste holds nothing to submit: the paste went to
    /// whatever holds the keyboard, such as a menu drawn above the box, and a second Enter would answer it.</summary>
    [Test]
    public async Task A_message_the_prompt_box_never_showed_gets_no_second_enter() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time, composer: "ok");

        await StepAsync(time, PtyHostedAgentRuntime.FollowUpConfirmWait * 3, () => runtime.FollowUpConfirmation!.IsCompleted);
        var outcome = await runtime.FollowUpConfirmation!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.NotConfirmed);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(FollowUpSubmitted);
        pty.Exit();
    }

    /// <summary>A paste the prompt box still shows is there to submit, so the second Enter goes.</summary>
    [Test]
    public async Task A_message_the_prompt_box_still_holds_is_submitted_once_more() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time, composer: "ok");
        runtime.NotePromptShown(true, "and test it");

        await StepAsync(time, PtyHostedAgentRuntime.FollowUpConfirmWait + TimeSpan.FromSeconds(1), () => pty.Writes.Count >= 5);

        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(FollowUpSubmitted + "|\r");
        pty.Exit();
    }

    /// <summary>A message Claude put back in its box after an interrupt is cleared ahead of the next paste, so what the
    /// box read before says nothing about that paste: the same text sent again still gets its second Enter.</summary>
    [Test]
    public async Task A_message_resent_after_an_interrupt_restored_it_is_submitted_once_more() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await SubmittedConfirmingFollowUpAsync(time, composer: "");
        await runtime.SendSpecialKeyAsync("Escape");
        runtime.NotePromptShown(true, "and test it");

        var resend = runtime.SendUserInputAsync("and test it");
        await StepAsync(time, TimeSpan.FromSeconds(2), () => resend.IsCompleted);
        await resend;
        var enters = pty.Writes.Count(w => w == "\r");
        await StepAsync(time, PtyHostedAgentRuntime.FollowUpConfirmWait + TimeSpan.FromSeconds(1), () => pty.Writes.Count(w => w == "\r") > enters);

        await Assert.That(pty.Writes.Count(w => w == "\r")).IsEqualTo(enters + 1);
        pty.Exit();
    }

        /// <summary>Holds raw writes until released, so a test can keep the input lane busy.</summary>
    sealed class GatedRawPty : IPtyProcess {
        readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RecordingScriptedPtyProcess Inner { get; } = new();
        public Task RawWriteEntered => _entered.Task;
        public void ReleaseRawWrites() => _release.TrySetResult();

        public int  Pid       => Inner.Pid;
        public bool HasExited => Inner.HasExited;
        public int? ExitCode  => Inner.ExitCode;

        public IAsyncEnumerable<byte[]> ReadOutputAsync(CancellationToken ct = default) => Inner.ReadOutputAsync(ct);
        public Task WriteAsync(string input) => Inner.WriteAsync(input);

        public async Task WriteAsync(byte[] data) {
            _entered.TrySetResult();
            await _release.Task;
            await Inner.WriteAsync(data);
        }

        public ValueTask DisposeAsync() => Inner.DisposeAsync();
        public Task WaitForExitAsync(TimeSpan? timeout = null) => Inner.WaitForExitAsync(timeout);
        public Task TerminateAsync(TimeSpan?   timeout = null) => Inner.TerminateAsync(timeout);
        public void Resize(ushort cols, ushort rows) => Inner.Resize(cols, rows);
        public void SendInterrupt() => Inner.SendInterrupt();
    }

    [Test]
    public async Task Launch_prompt_is_dropped_when_a_graceful_stop_is_requested_while_a_dialog_shows() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Emit("dialog");
        runtime.NoteTerminalDialog(true);
        await runtime.RequestGracefulStopAsync();
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.StopRequested);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e|/exit|\r");
        pty.Exit();
    }

    /// <summary>An agent that is already gone gets nothing pasted, and the lane is released for
    /// whoever asks next: the next message gets it and is refused, rather than waiting forever.</summary>
    [Test]
    public async Task Launch_prompt_is_dropped_when_the_agent_exited_before_startup_settled() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);
        pty.Exit();

        runtime.DeliverLaunchPrompt("build it");
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.AgentExited);
        await Assert.That(async () => await runtime.SendUserInputAsync("later").WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<IOException>();
        await Assert.That(pty.Writes).IsEmpty();
    }

    /// <summary>A viewer's keystrokes must reach the TUI while the launch prompt is still waiting for
    /// startup to settle: that is how a human dismisses a dialog the paste would otherwise answer.</summary>
    [Test]
    public async Task Raw_input_during_startup_is_not_held_behind_the_launch_prompt() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        await runtime.SendRawInputAsync([0x1b]).WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\e");
        pty.Exit();
    }

    /// <summary>Starts a launch held for SessionStart, on a first-run screen that drew once and went
    /// quiet: to the output checks that is a settled composer.</summary>
    static async Task<(PtyHostedAgentRuntime Runtime, RecordingScriptedPtyProcess Pty)> HeldLaunchAsync(FakeTimeProvider time) {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, awaitsSessionStart: true, confirmsLaunchPrompt: true);

        runtime.DeliverLaunchPrompt("build it");
        _ = PumpAsync(runtime);
        pty.Emit("first-run screen");
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 2);

        return (runtime, pty);
    }

    /// <summary>The first screen would take the paste and its Enter, so neither the quiet window nor
    /// the cap that ends it may let the prompt through.</summary>
    [Test]
    public async Task A_held_launch_prompt_is_not_pasted_into_a_quiet_screen() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait * 2);

        await Assert.That(pty.Writes).IsEmpty();
        await Assert.That(runtime.LaunchPromptDelivery!.IsCompleted).IsFalse();
        pty.Exit();
    }

    [Test]
    public async Task A_held_launch_prompt_is_pasted_once_session_start_is_seen() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        runtime.NoteSessionStarted();
        await StepAsync(time, TimeSpan.FromSeconds(3), () => pty.Writes.Count >= 2);

        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);
        pty.Exit();
    }

    /// <summary>The hook fires as the TUI mounts, so a screen quiet since well before it says nothing
    /// about the composer: without this the paste would go the moment the notice lands.</summary>
    [Test]
    public async Task The_quiet_window_runs_from_session_start() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        runtime.NoteSessionStarted();
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow / 2);
        await Assert.That(pty.Writes).IsEmpty();

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow, () => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        pty.Exit();
    }

    static PtyHostedAgentRuntime ComposerSignalRuntime(FakeTimeProvider time, RecordingScriptedPtyProcess pty) =>
        new("claude", pty, time, approvalsDisabled: false, bracketedPasteMeansComposerUp: true,
            awaitsSessionStart: true, confirmsLaunchPrompt: true);

    /// <summary>Waits in real time, without moving the fake clock, so a paste that needed the quiet
    /// window to pass cannot happen here.</summary>
    static async Task WaitWithoutAdvancingAsync(Func<bool> done) {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(10);
    }

    /// <summary>Bracketed paste on is the composer mounted, so output still coming after it holds
    /// nothing up: no quiet window is waited out.</summary>
    [Test]
    public async Task A_composer_signal_pastes_while_output_is_still_coming() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = ComposerSignalRuntime(time, pty);

        runtime.DeliverLaunchPrompt("build it");
        var pump = new CountingPump(runtime);
        runtime.NoteSessionStarted();
        await pump.EmitAsync(pty, ReadyBanner);

        for (var i = 0; i < 8 && pty.Writes.Count == 0; i++) {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(20);
            await pump.EmitAsync(pty, "redraw");
        }
        await WaitWithoutAdvancingAsync(() => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        pty.Exit();
    }

    /// <summary>SessionStart can fire before the composer mounts, and a paste then is dropped whole,
    /// so the prompt waits for bracketed paste after it however quiet the screen is.</summary>
    [Test]
    public async Task A_composer_signal_holds_the_paste_past_session_start_until_bracketed_paste_turns_on() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = ComposerSignalRuntime(time, pty);

        runtime.DeliverLaunchPrompt("build it");
        var pump = new CountingPump(runtime);
        await pump.EmitAsync(pty, "loading");
        runtime.NoteSessionStarted();

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow * 4);
        await Assert.That(pty.Writes).IsEmpty();

        await pump.EmitAsync(pty, ReadyBanner);
        // Output keeps coming between slices, so a paste here cannot be a quiet window running out.
        for (var slice = 0; slice < 8 && pty.Writes.Count == 0; slice++) {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(20);
            await pump.EmitAsync(pty, "redraw");
        }
        await WaitWithoutAdvancingAsync(() => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        pty.Exit();
    }

    /// <summary>The composer can unmount while the delivery waits for the input lane, so the mode is
    /// read again once the lane is held, and a paste waits for it to come back on.</summary>
    [Test]
    public async Task A_composer_signal_is_rechecked_once_the_lane_is_held() {
        var time    = new FakeTimeProvider();
        var pty     = new GatedRawPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false,
            bracketedPasteMeansComposerUp: true, awaitsSessionStart: true);

        runtime.DeliverLaunchPrompt("build it");
        var pump = new CountingPump(runtime);
        await pump.EmitAsync(pty.Inner, "loading");
        runtime.NoteSessionStarted();

        var parked = runtime.SendRawInputAsync([0x1b]);
        await pty.RawWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        await pump.EmitAsync(pty.Inner, ReadyBanner);
        await AdvanceAsync(time, TimeSpan.FromSeconds(1));
        await pump.EmitAsync(pty.Inner, "\e[?2004l");

        pty.ReleaseRawWrites();
        await parked.WaitAsync(TimeSpan.FromSeconds(5));
        await AdvanceAsync(time, TimeSpan.FromSeconds(1));
        await Assert.That(string.Join("|", pty.Inner.Writes)).IsEqualTo("\e");

        await pump.EmitAsync(pty.Inner, ReadyBanner);
        await StepAsync(time, TimeSpan.FromSeconds(2), () => pty.Inner.Writes.Count >= 2);
        await Assert.That(pty.Inner.Writes[1]).IsEqualTo("\e[200~build it\e[201~");
        pty.Inner.Exit();
    }

    /// <summary>A startup dialog mounts an input too, so bracketed paste on before SessionStart is no
    /// composer; once the hook arrives with the mode still on, the paste goes at once.</summary>
    [Test]
    public async Task A_composer_signal_still_waits_for_session_start() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = ComposerSignalRuntime(time, pty);

        runtime.DeliverLaunchPrompt("build it");
        var pump = new CountingPump(runtime);
        await pump.EmitAsync(pty, "\e[?2004htrust this folder?");

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait * 2);
        await Assert.That(pty.Writes).IsEmpty();

        runtime.NoteSessionStarted();
        time.Advance(TimeSpan.FromMilliseconds(250));
        await WaitWithoutAdvancingAsync(() => pty.Writes.Count >= 1);

        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~build it\e[201~");
        pty.Exit();
    }

    /// <summary>The retry Enter must never answer a screen ahead of the REPL, so its wait starts from
    /// the paste, not from the launch.</summary>
    [Test]
    public async Task No_second_enter_is_sent_before_session_start() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait * 2);
        await Assert.That(pty.Writes).IsEmpty();

        runtime.NoteSessionStarted();
        await StepAsync(time, TimeSpan.FromSeconds(3), () => pty.Writes.Count >= 2);
        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait - TimeSpan.FromSeconds(4));

        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);
        pty.Exit();
    }

    /// <summary>The hold has no time limit, so nothing but this report tells the viewer the agent may
    /// be waiting for them in its terminal, and it must clear once the agent moves on.</summary>
    [Test]
    public async Task A_launch_prompt_held_too_long_reads_unconfirmed_until_session_start() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        await Assert.That(runtime.LaunchPromptUnconfirmed).IsFalse();

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait, () => runtime.LaunchPromptOverdue!.IsCompleted);

        await Assert.That(runtime.LaunchPromptUnconfirmed).IsTrue();
        await Assert.That(pty.Writes).IsEmpty();

        runtime.NoteSessionStarted();

        await Assert.That(runtime.LaunchPromptUnconfirmed).IsFalse();
        pty.Exit();
    }

    /// <summary>Only a REPL starts a turn, so a turn the user began from the terminal proves it is up
    /// even when the SessionStart notice never arrived.</summary>
    [Test]
    public async Task A_relayed_turn_releases_a_held_launch_prompt() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        runtime.NoteTurnRelayed();
        await StepAsync(time, TimeSpan.FromSeconds(3), () => pty.Writes.Count >= 2);

        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted);
        pty.Exit();
    }

    /// <summary>An ordinary start reports SessionStart within seconds, so a message sent during it
    /// still lands behind the prompt.</summary>
    [Test]
    public async Task A_follow_up_lands_after_a_held_launch_prompt_released_in_time() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        var followUp = runtime.SendUserInputAsync("and test it");
        runtime.NoteSessionStarted();
        await StepAsync(time, TimeSpan.FromSeconds(3), () => pty.Writes.Count >= 2);
        runtime.NoteTurnRelayed();
        await StepAsync(time, TimeSpan.FromSeconds(3), () => followUp.IsCompleted);

        await followUp.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(PastedAndSubmitted + "|\e[200~and test it\e[201~|\r");
        pty.Exit();
    }

    /// <summary>A server dispatch awaits this write on the daemon's one sequential SignalR dispatch,
    /// so a follow-up parked behind a hold with no time limit would stall every other agent's stop
    /// and launch.</summary>
    [Test]
    public async Task A_follow_up_to_a_launch_prompt_held_too_long_is_refused_naming_the_terminal() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        var followUp = runtime.SendUserInputAsync("and test it");
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait, () => followUp.IsCompleted);

        var refusal = await Assert.That(async () => await followUp.WaitAsync(TimeSpan.FromSeconds(5))).Throws<IOException>();
        await Assert.That(refusal!.Message).Contains("terminal");
        await Assert.That(pty.Writes).IsEmpty();
        pty.Exit();
    }

    /// <summary>Raw keys are how a person gets past a first-run screen the daemon cannot see.</summary>
    [Test]
    public async Task Raw_input_reaches_the_terminal_while_a_launch_prompt_is_held() {
        var time = new FakeTimeProvider();
        var (runtime, pty) = await HeldLaunchAsync(time);

        await runtime.SendRawInputAsync([0x0d]).WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("\r");
        pty.Exit();
    }

    const string FirstMessagePasted = "\e[200~carry on\e[201~|\r";

    /// <summary>A resumed agent has no launch prompt, so without the hold its first message would go
    /// into a terminal still rewriting CR as LF, and sit unsent in the composer.</summary>
    [Test]
    public async Task Input_held_until_ready_waits_for_the_terminal_to_stop_cooking_input() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess { IsInputCooked = true };
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.HoldInputUntilReady();
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        var message = runtime.SendUserInputAsync("carry on");

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait * 2);
        await Assert.That(pty.Writes).IsEmpty();

        pty.IsInputCooked = false;
        time.Advance(TimeSpan.FromMilliseconds(250));
        await Task.Delay(100);
        await Assert.That(pty.Writes).IsEmpty();

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow + PtyHostedAgentRuntime.SingleSubmitDelay, () => message.IsCompleted);

        await message.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(FirstMessagePasted);
        pty.Exit();
    }

    /// <summary>A resumed Claude reports SessionStart once its composer is up; a quiet screen before
    /// that may be its session picker, which the paste and its Enter would answer.</summary>
    [Test]
    public async Task Input_held_until_ready_waits_for_session_start() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, awaitsSessionStart: true);

        runtime.HoldInputUntilReady();
        _ = PumpAsync(runtime);
        pty.Emit("resume screen");
        var message = runtime.SendUserInputAsync("carry on");

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait + TimeSpan.FromSeconds(1));
        await Assert.That(pty.Writes).IsEmpty();

        runtime.NoteSessionStarted();
        await StepAsync(time, TimeSpan.FromSeconds(3), () => message.IsCompleted);

        await message.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(FirstMessagePasted);
        pty.Exit();
    }

    /// <summary>Running out of time proves nothing about the terminal, so with no sign the agent is up the message is refused,
    /// even to a resumed agent, as a launch prompt's follow-up is; and with no launch prompt there is no first message to
    /// report unconfirmed.</summary>
    [Test]
    public async Task Input_held_too_long_for_session_start_is_refused_without_reading_as_an_unconfirmed_prompt() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, awaitsSessionStart: true, resumed: true);

        runtime.HoldInputUntilReady();
        _ = PumpAsync(runtime);
        pty.Emit("resume screen");
        var message = runtime.SendUserInputAsync("carry on");

        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptConfirmWait, () => message.IsCompleted);

        var refusal = await Assert.That(async () => await message.WaitAsync(TimeSpan.FromSeconds(5))).Throws<IOException>();
        await Assert.That(refusal!.Message).Contains("terminal");
        await Assert.That(pty.Writes).IsEmpty();
        await Assert.That(runtime.LaunchPromptUnconfirmed).IsFalse();
        pty.Exit();
    }

    /// <summary>A resumed Claude whose SessionStart notice never arrives, as on a starved CPU, is taken as up once its prompt
    /// box has stood through the quiet window, so the message waiting on it is typed: after the resume's nudge, or alone.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_resumed_agents_prompt_box_releases_the_hold_its_lost_session_start_would_have(bool nudged) {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, awaitsSessionStart: true, resumed: true);

        if (nudged) runtime.DeliverLaunchPrompt("continue");
        else runtime.HoldInputUntilReady();
        _ = PumpAsync(runtime);
        pty.Emit("resume screen");
        var written = runtime.SendUserInputAsync("carry on");
        await AdvanceAsync(time, TimeSpan.FromSeconds(5));
        await Assert.That(pty.Writes).IsEmpty();

        runtime.NotePromptShown(true);
        await StepAsync(time, TimeSpan.FromSeconds(5), () => pty.Writes.Count > 0);
        // Before any relayed turn, which would itself count as SessionStart: only the box can have let the paste go.
        await Assert.That(pty.Writes).IsNotEmpty();
        if (nudged) runtime.NoteTurnRelayed();
        await StepAsync(time, TimeSpan.FromSeconds(10), () => written.IsCompleted);

        await written.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(string.Join("|", pty.Writes)).EndsWith(FirstMessagePasted);
        pty.Exit();
    }

    /// <summary>Only a prompt box that stands shows a resumed agent up; and a fresh launch's first-run screens are kept from
    /// its paste by SessionStart alone, whatever its screen shows.</summary>
    [Test]
    [Arguments("box gone again")]
    [Arguments("fresh launch")]
    public async Task A_prompt_box_releases_no_hold_that_is_not_a_resumed_agents_standing_box(string shape) {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false, awaitsSessionStart: true,
            resumed: shape != "fresh launch");

        runtime.DeliverLaunchPrompt("continue");
        _ = PumpAsync(runtime);
        pty.Emit("screen");
        runtime.NotePromptShown(true);
        if (shape == "box gone again") runtime.NotePromptShown(false);

        await AdvanceAsync(time, PtyHostedAgentRuntime.LaunchPromptMaxWait * 2);

        await Assert.That(pty.Writes).IsEmpty();
        pty.Exit();
    }

    /// <summary>Only the first message waits: once the terminal has been seen ready, later ones go at once.</summary>
    [Test]
    public async Task Input_after_the_hold_is_not_held_again() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, time, approvalsDisabled: false);

        runtime.HoldInputUntilReady();
        var pump = new CountingPump(runtime);
        await pump.EmitAsync(pty, "banner");
        var first = runtime.SendUserInputAsync("carry on");
        await StepAsync(time, PtyHostedAgentRuntime.LaunchPromptQuietWindow + PtyHostedAgentRuntime.SingleSubmitDelay, () => first.IsCompleted);
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        await pump.EmitAsync(pty, "working");
        var second = runtime.SendUserInputAsync("and test it");
        await StepAsync(time, PtyHostedAgentRuntime.SingleSubmitDelay, () => second.IsCompleted);

        await second.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo(FirstMessagePasted + "|\e[200~and test it\e[201~|\r");
        pty.Exit();
    }

    [Test]
    public async Task A_held_launch_prompt_is_withdrawn_by_a_graceful_stop() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false, awaitsSessionStart: true);

        runtime.DeliverLaunchPrompt("build it");
        await runtime.RequestGracefulStopAsync();
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.StopRequested);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("/exit|\r");
        pty.Exit();
    }

    [Test]
    public async Task A_held_launch_prompt_ends_with_the_agent() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false, awaitsSessionStart: true);

        runtime.DeliverLaunchPrompt("build it");
        pty.Exit();
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.AgentExited);
        await Assert.That(pty.Writes).IsEmpty();
    }

    /// <summary>Codex's shape, and any launch without the hold: a notice must not move its quiet
    /// window, since discovering its rollout reports one.</summary>
    [Test]
    public async Task A_session_start_notice_moves_nothing_on_a_launch_that_is_not_held() {
        var time    = new FakeTimeProvider();
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("codex", pty, time, approvalsDisabled: false, confirmsLaunchPrompt: true);

        var pump = new CountingPump(runtime);
        runtime.DeliverLaunchPrompt("build it");
        await pump.EmitAsync(pty, "banner");
        time.Advance(PtyHostedAgentRuntime.LaunchPromptQuietWindow / 2);
        await Task.Delay(50);

        runtime.NoteSessionStarted();
        time.Advance(PtyHostedAgentRuntime.LaunchPromptQuietWindow * 0.6);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (pty.Writes.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);

        await Assert.That(string.Join("|", pty.Writes)).StartsWith("\e[200~build it\e[201~");
        pty.Exit();
    }

    /// <summary>A graceful stop during the startup wait withdraws the prompt: pasting it after the
    /// stop's "/exit" would start a turn the stop just asked to end.</summary>
    [Test]
    public async Task Launch_prompt_is_dropped_when_a_graceful_stop_is_requested_during_startup() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        await runtime.RequestGracefulStopAsync();
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.StopRequested);
        await Assert.That(string.Join("|", pty.Writes)).IsEqualTo("/exit|\r");
        pty.Exit();
    }

    /// <summary>Text carrying the paste-end sequence, such as captured terminal output, must not end
    /// the paste early and turn the rest into keystrokes.</summary>
    [Test]
    public async Task An_embedded_paste_end_marker_cannot_end_a_follow_up_paste_early() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        await runtime.SendUserInputAsync("one\e[201~\rtwo\e[200~three");

        await Assert.That(pty.StringWrites[0]).IsEqualTo("\e[200~one[201~\rtwo[200~three\e[201~");
    }

    /// <summary>Dropping only the marker's own ESC would let the ESC before it form a new marker.</summary>
    [Test]
    public async Task An_escape_before_a_paste_end_marker_cannot_form_a_new_marker() {
        var pty     = new RecordingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        await runtime.SendUserInputAsync("one\e\e[201~\rtwo");

        await Assert.That(pty.StringWrites[0]).IsEqualTo("\e[200~one[201~\rtwo\e[201~");
    }

    [Test]
    public async Task An_embedded_paste_end_marker_cannot_end_the_launch_prompt_paste_early() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("one\e[201~\rtwo");
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.Delivered);
        await Assert.That(pty.Writes[0]).IsEqualTo("\e[200~one[201~\rtwo\e[201~");
        pty.Exit();
    }

    /// <summary>Disposal during the startup wait abandons the prompt without faulting the delivery.</summary>
    [Test]
    public async Task Launch_prompt_delivery_ends_quietly_when_the_runtime_is_disposed_during_startup() {
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        runtime.DeliverLaunchPrompt("build it");
        await runtime.DisposeAsync();

        var outcome = await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(outcome).IsEqualTo(LaunchPromptOutcome.Cancelled);
        await Assert.That(pty.Writes).IsEmpty();
    }

    /// <summary>The graceful stop reaches its "/exit" write while a delivery is parked mid-write —
    /// the state a child that stopped draining its stdin puts every writer in. The parked delivery
    /// holds the input lane until the terminate that follows this stop, so a stop that waited on the
    /// lane unboundedly could never be the thing that got there.</summary>
    [Test]
    public async Task RequestGracefulStop_writes_exit_while_a_parked_delivery_holds_the_lane() {
        var pty     = new ParkingPty();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, approvalsDisabled: false);

        var delivery = runtime.SendUserInputAsync("round 1");
        await pty.FirstWriteEntered.WaitAsync(TimeSpan.FromSeconds(5));

        var bound = PtyHostedAgentRuntime.GracefulStopLaneWait + TimeSpan.FromSeconds(3);
        await runtime.RequestGracefulStopAsync().WaitAsync(bound);

        await Assert.That(pty.Writes).Contains("/exit");
        await Assert.That(delivery.IsCompleted).IsFalse();   // still parked; the lane was never freed

        pty.ReleaseFirstWrite();
        await delivery.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // Fake PTY whose first write parks until released, modelling a child that has stopped reading
    // its stdin. Later writes go through, so the stop's own "/exit" is observable.
    sealed class ParkingPty : IPtyProcess {
        readonly TaskCompletionSource _entered  = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Lock                 _gate     = new();
        readonly List<string>         _writes   = [];
        int _writeCount;

        public Task FirstWriteEntered => _entered.Task;
        public void ReleaseFirstWrite() => _released.TrySetResult();

        public IReadOnlyList<string> Writes { get { lock (_gate) return [.. _writes]; } }

        public int  Pid       => 77;
        public bool HasExited => false;
        public int? ExitCode  => null;

        public ValueTask DisposeAsync() => default;
        public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;
        public Task TerminateAsync(TimeSpan?   timeout = null) => Task.CompletedTask;

#pragma warning disable CS1998
        public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default) {
            yield break;
        }
#pragma warning restore CS1998

        public async Task WriteAsync(string input) {
            bool first;

            lock (_gate) {
                _writes.Add(input);
                first = _writeCount++ == 0;
            }

            if (!first) return;

            _entered.TrySetResult();
            await _released.Task;
        }

        public Task WriteAsync(byte[] data) => WriteAsync(System.Text.Encoding.UTF8.GetString(data));
        public void Resize(ushort cols, ushort rows) { }
        public void SendInterrupt() { }
    }

    // Fake PTY that can report HasExited as a function of writes-so-far, and/or throw a
    // pipe-closed IOException on a chosen carriage-return write — to exercise SubmitAsync's
    // mid-schedule exit handling.
    sealed class ClosablePty(Func<int, bool>? exitedAfter = null, int? throwOnCrIndex = null) : IPtyProcess {
        readonly Func<int, bool> _exitedAfter = exitedAfter ?? (_ => false);
        int _crCount;

        public List<string> Writes { get; } = [];

        public int  Pid       => 9;
        public bool HasExited => _exitedAfter(Writes.Count);
        public int? ExitCode  => null;

        public ValueTask DisposeAsync() => default;
        public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;
        public Task TerminateAsync(TimeSpan?   timeout = null) => Task.CompletedTask;

#pragma warning disable CS1998
        public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default) {
            yield break;
        }
#pragma warning restore CS1998

        public Task WriteAsync(string input) {
            Writes.Add(input);
            if (input == "\r" && throwOnCrIndex == _crCount++)
                throw new IOException("The pipe is being closed.");
            return Task.CompletedTask;
        }

        public Task WriteAsync(byte[] data) { Writes.Add(System.Text.Encoding.UTF8.GetString(data)); return Task.CompletedTask; }
        public void Resize(ushort cols, ushort rows) { }
        public void SendInterrupt() { }
    }

    static readonly Guid Dispatched = Guid.Parse("70000000-0000-4000-8000-000000000001");
    static readonly Guid Compaction = Guid.Parse("70000000-0000-4000-8000-000000000003");
    const string Agent = "70000000000040008000000000000002";

    static InputLogState? Stored(string path) =>
        System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(path), InputLogJsonContext.Default.InputLogState);

    /// <summary>A dispatch's entry names the agent it was sent to, which only the launch knows, so a recorded runtime
    /// without it is refused rather than left to stamp dispatches the server cannot find</summary>
    [Test]
    public async Task A_recorded_runtime_must_name_its_agent() {
        using var tmp = new TempDir();
        var log = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);

        await Assert.That(() => new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Each_message_goes_into_the_log_as_its_sender_wrote_it() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await await runtime.SendDispatchedInputAsync("run the tests", Dispatched);
        await runtime.SendOwnerInputAsync("look at the failure");
        await runtime.SendUserInputAsync("carry on where you left off");
        await runtime.StartCompaction(Compaction).Written!;

        await Assert.That(Stored(tmp.PathTo("log.json"))!.Entries!.All(entry => entry.Written)).IsTrue();
        await Assert.That(log.Match(1, "line 1", "run the tests")).IsEqualTo(new Core.LineStamp(1, Dispatched, Agent, IsLocal: false));
        await Assert.That(log.Match(2, "line 2", "look at the failure")).IsEqualTo(new Core.LineStamp(2, null, null, IsLocal: true));
        await Assert.That(log.Match(3, "line 3", "carry on where you left off")).IsNull();
        await Assert.That(log.Match(4, "line 4", "/compact")).IsEqualTo(new Core.LineStamp(4, Compaction, Agent, IsLocal: false));
        await Assert.That(log.IsSuspended).IsFalse();
        await Assert.That(Stored(tmp.PathTo("log.json"))!.Entries).IsEmpty();
    }

    /// <summary>The paste reaches the composer without its ESC bytes, so the row it becomes still matches its entry</summary>
    [Test]
    public async Task A_message_with_escape_bytes_matches_the_row_its_paste_makes() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await await runtime.SendDispatchedInputAsync("failed: \e[31mred\e[0m", Dispatched);

        await Assert.That(log.Match(1, "line 1", "failed: [31mred[0m")).IsEqualTo(new Core.LineStamp(1, Dispatched, Agent, IsLocal: false));
        await Assert.That(log.IsSuspended).IsFalse();
    }

    /// <summary>A daemon killed between the entry and the paste must find the entry on disk, or the row the paste makes
    /// would take the next entry's stamp</summary>
    [Test]
    public async Task The_entry_is_on_disk_before_the_paste_is_written() {
        using var tmp = new TempDir();
        var path       = tmp.PathTo("log.json");
        var pendingAtWrite = new List<bool>();
        var runtime = new PtyHostedAgentRuntime("claude", new MidWritePtyProcess(() => pendingAtWrite.Add(Stored(path)!.Entries!.Any(entry => !entry.Written))),
            TimeProvider.System, inputLog: new InputLog(path, TimeProvider.System), agentId: Agent);

        await runtime.SendUserInputAsync("run the tests");

        await Assert.That(pendingAtWrite).IsEquivalentTo([true, true], CollectionOrdering.Matching);
        await Assert.That(Stored(path)!.Entries!.Single().Written).IsTrue();
    }

    [Test]
    [Arguments("ls\r")]
    [Arguments("first line\nsecond line")]
    public async Task A_raw_chunk_with_a_newline_suspends(string typed) {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await runtime.SendRawInputAsync(System.Text.Encoding.UTF8.GetBytes(typed));

        await Assert.That(log.IsSuspended).IsTrue();
    }

    [Test]
    public async Task A_special_key_Enter_suspends() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await runtime.SendSpecialKeyAsync("Escape");
        await runtime.SendSpecialKeyAsync("ArrowDown");
        await Assert.That(log.IsSuspended).IsFalse();

        await runtime.SendSpecialKeyAsync("Enter");
        await Assert.That(log.IsSuspended).IsTrue();
    }

    /// <summary>Answering a dialog writes no person's row, so an Enter that can do nothing else leaves stamping running</summary>
    [Test]
    public async Task An_Enter_that_can_only_answer_a_dialog_does_not_suspend() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        runtime.NoteTerminalDialog(true);
        await runtime.SendSpecialKeyAsync("ArrowDown");
        await runtime.SendSpecialKeyAsync("Enter");
        await runtime.SendRawInputAsync("\e[B\r"u8.ToArray());

        await Assert.That(log.IsSuspended).IsFalse();
    }

    [Test]
    [Arguments("1\r")]
    [Arguments("no, read the other file\r")]
    public async Task Text_typed_into_a_dialog_with_its_Enter_suspends(string typed) {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        runtime.NoteTerminalDialog(true);
        await runtime.SendRawInputAsync(System.Text.Encoding.UTF8.GetBytes(typed));

        await Assert.That(log.IsSuspended).IsTrue();
    }

    [Test]
    public async Task Text_typed_into_a_dialog_ends_the_exemption_until_the_next_dialog_appears() {
        using var tmp = new TempDir();
        var time    = new FakeTimeProvider();
        var log     = new InputLog(tmp.PathTo("log.json"), time);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), time, inputLog: log, agentId: Agent);

        runtime.NoteTerminalDialog(true);
        await runtime.SendRawInputAsync("other file"u8.ToArray());
        runtime.NoteTerminalDialog(false);
        time.Advance(PtyHostedAgentRuntime.LaunchPromptQuietWindow);
        runtime.NoteTerminalDialog(true);
        await runtime.SendSpecialKeyAsync("Enter");
        await Assert.That(log.IsSuspended).IsFalse();

        await runtime.SendRawInputAsync("x"u8.ToArray());
        await runtime.SendSpecialKeyAsync("Enter");
        await Assert.That(log.IsSuspended).IsTrue();
    }

    /// <summary>A dialog that reads as gone for a moment and comes back is the same one redrawn, with the typed text
    /// still in it.</summary>
    [Test]
    public async Task Text_typed_into_a_dialog_still_ends_the_exemption_after_the_dialog_is_redrawn() {
        using var tmp = new TempDir();
        var time    = new FakeTimeProvider();
        var log     = new InputLog(tmp.PathTo("log.json"), time);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), time, inputLog: log, agentId: Agent);

        runtime.NoteTerminalDialog(true);
        await runtime.SendRawInputAsync("other file"u8.ToArray());
        runtime.NoteTerminalDialog(false);
        time.Advance(PtyHostedAgentRuntime.LaunchPromptQuietWindow - TimeSpan.FromMilliseconds(1));
        runtime.NoteTerminalDialog(true);
        await runtime.SendSpecialKeyAsync("Enter");

        await Assert.That(log.IsSuspended).IsTrue();
    }

    [Test]
    public async Task An_Enter_after_the_dialog_closes_suspends() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        runtime.NoteTerminalDialog(true);
        runtime.NoteTerminalDialog(false);
        await runtime.SendSpecialKeyAsync("Enter");

        await Assert.That(log.IsSuspended).IsTrue();
    }

    [Test]
    [Arguments("ls -la")]
    [Arguments("\e[A")]
    [Arguments("\e[12;5R")]
    public async Task A_raw_chunk_without_a_newline_does_not_suspend(string typed) {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await runtime.SendRawInputAsync(System.Text.Encoding.UTF8.GetBytes(typed));

        await Assert.That(log.IsSuspended).IsFalse();
    }

    /// <summary>An Enter can answer a dialog as easily as submit a prompt, so typed text is never taken for a message,
    /// even in a new process where stamping runs again</summary>
    [Test]
    public async Task A_raw_Enter_never_makes_an_entry() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await runtime.SendRawInputAsync("run the tests\r"u8.ToArray());
        await runtime.SendSpecialKeyAsync("Enter");

        await Assert.That(Stored(tmp.PathTo("log.json"))!.Entries).IsEmpty();
        log.ResetForNewProcess(0);
        await Assert.That(log.Match(0, "line 0", "run the tests")).IsEqualTo(Core.LineStamp.Unplaced(0));
    }

    [Test]
    public async Task A_failed_paste_suspends_and_an_unstarted_one_is_abandoned() {
        using var tmp = new TempDir();
        var failing = new InputLog(tmp.PathTo("failing.json"), TimeProvider.System);
        var broken  = new PtyHostedAgentRuntime("claude", new MidWritePtyProcess(() => throw new IOException("The pipe is being closed.")),
            TimeProvider.System, inputLog: failing, agentId: Agent);

        await Assert.That(async () => await broken.SendUserInputAsync("run the tests")).Throws<IOException>();
        await Assert.That(failing.IsSuspended).IsTrue();

        var unstarted = new InputLog(tmp.PathTo("unstarted.json"), TimeProvider.System);
        var exited    = new ClosablePty(exitedAfter: _ => true);
        var gone      = new PtyHostedAgentRuntime("claude", exited, TimeProvider.System, inputLog: unstarted, agentId: Agent);

        await Assert.That(async () => await gone.SendUserInputAsync("run the tests")).Throws<IOException>();
        await Assert.That(exited.Writes).IsEmpty();
        await Assert.That(unstarted.IsSuspended).IsFalse();
        await Assert.That(new InputLog(tmp.PathTo("unstarted.json"), TimeProvider.System).IsSuspended).IsFalse();
    }

    [Test]
    public async Task A_text_no_person_row_would_carry_makes_no_entry() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await runtime.SendUserInputAsync("<task-notification>\n<task-id>b1</task-id>\n<status>completed</status>\n</task-notification>");
        await runtime.SendUserInputAsync("run the tests");

        await Assert.That(Stored(tmp.PathTo("log.json"))!.Entries!.Count).IsEqualTo(1);
        await Assert.That(log.Match(5, "line 5", "run the tests")).IsNull();
        await Assert.That(log.IsSuspended).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_launch_prompt_goes_into_the_log_with_its_dispatch_if_it_has_one(bool dispatched) {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var pty     = new RecordingScriptedPtyProcess();
        var runtime = new PtyHostedAgentRuntime("claude", pty, TimeProvider.System, inputLog: log, agentId: Agent);

        runtime.DeliverLaunchPrompt("build it", dispatched ? Dispatched : null);
        _ = PumpAsync(runtime);
        pty.Emit("banner");
        await runtime.LaunchPromptDelivery!.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(log.Match(0, "line 0", "build it")).IsEqualTo(dispatched ? new Core.LineStamp(0, Dispatched, Agent, IsLocal: false) : null);
        await Assert.That(log.IsSuspended).IsFalse();
        pty.Exit();
    }

    [Test]
    public async Task A_graceful_stop_holding_the_lane_writes_its_exit_as_the_daemons_own_text() {
        using var tmp = new TempDir();
        var log     = new InputLog(tmp.PathTo("log.json"), TimeProvider.System);
        var runtime = new PtyHostedAgentRuntime("claude", new RecordingPty(), TimeProvider.System, inputLog: log, agentId: Agent);

        await runtime.RequestGracefulStopAsync();

        await Assert.That(log.IsSuspended).IsFalse();
        await Assert.That(log.Match(9, "line 9", "/exit")).IsNull();
        await Assert.That(log.IsSuspended).IsFalse();
    }
}
