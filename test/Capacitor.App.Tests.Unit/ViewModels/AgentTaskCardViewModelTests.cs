using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Harness.Claude;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using State = Capacitor.Cli.Core.Harness.Claude.ClaudeDesktopTaskState;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class AgentTaskCardViewModelTests {
    static ClaudeDesktopTask[] Tasks(params State[] states) =>
        [.. states.Select((state, i) => new ClaudeDesktopTask(((char)('a' + i)).ToString(), state))];

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_header_counts_done_and_names_the_current_task() {
        await RunOnUiAsync(async () => {
            using var card = new AgentTaskCardViewModel();

            card.Show(Tasks(State.Completed, State.InProgress, State.Pending));

            await Assert.That(card.HasRows).IsTrue();
            await Assert.That(card.IsExpanded).IsFalse();
            await Assert.That(card.HeaderText).IsEqualTo("Tasks 1/3 · b");
            await Assert.That(card.Current!.TaskId).IsEqualTo("2");
            await Assert.That(card.AccessibleName).IsEqualTo("Tasks, 1 of 3 done, current: b, collapsed");

            card.Show(Tasks(State.Completed, State.Pending, State.Pending));
            await Assert.That(card.HeaderText).IsEqualTo("Tasks 1/3 · b");
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_finished_list_hides_and_folds_the_card() {
        await RunOnUiAsync(async () => {
            using var card = new AgentTaskCardViewModel();
            card.Show(Tasks(State.InProgress));
            card.ToggleCommand.Execute().Subscribe();
            await Assert.That(card.IsExpanded).IsTrue();

            card.Show(Tasks(State.Completed));

            await Assert.That(card.HasRows).IsFalse();
            await Assert.That(card.IsExpanded).IsFalse();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_row_keeps_its_instance_while_its_position_stays() {
        await RunOnUiAsync(async () => {
            using var card = new AgentTaskCardViewModel();
            card.Show(Tasks(State.InProgress, State.Pending));
            var first = card.Rows[0];

            card.Show(Tasks(State.Completed, State.InProgress));

            await Assert.That(card.Rows[0]).IsSameReferenceAs(first);
            await Assert.That(first.IsCompleted).IsTrue();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_ended_session_reads_the_task_as_started_and_not_active() {
        await RunOnUiAsync(async () => {
            using var card = new AgentTaskCardViewModel();
            card.Show(Tasks(State.InProgress));
            await Assert.That(card.Rows[0].IsActive).IsTrue();

            card.SessionOver = true;

            await Assert.That(card.Rows[0].IsActive).IsFalse();
            await Assert.That(card.Rows[0].IsStarted).IsTrue();
        });
    }
}
