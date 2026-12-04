using System.Reactive.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.ViewModels.GroupChats;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Remote.Models;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.Views;

/// The crew bar lays out one line of named chips, the main first, and folds its idle guests when the line runs out. The
/// fold is CrewBarPanel's own measuring, which no view model test reaches, so its layout is pinned here.
public class CrewBarSmokeTests {
    sealed class Host : IDisposable {
        public readonly GroupChatRig Rig = new();
        public readonly GroupParticipantsViewModel Participants;
        public readonly GroupTurnsViewModel Turns;
        public readonly GroupCrewBarViewModel Bar;
        public readonly Window Window;
        public readonly System.Reactive.Subjects.Subject<System.Reactive.Unit> Ticks = new();

        public Host(double width, params GroupChatTurnDto[] turns) {
            static GroupChatParticipantDto Guest(string id, string vendor, string display) => new() {
                ParticipantId = id, Vendor = vendor, Display = display, Model = "", State = GroupChatStates.Live, SessionId = $"s-{id}",
            };
            Rig.Detail = DetailWith("host") with {
                Participants = [.. DetailWith("host").Participants, Guest("g2", "gemini", "Gemini"), Guest("c2", "claude", "Claude 2"),
                    Guest("x3", "codex", "Codex 2")],
                Turns = turns,
            };
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor);
            Turns = new GroupTurnsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, _ => { });
            Bar = new GroupCrewBarViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Participants, Turns, null, _ => { },
                Rig.Time, Ticks);
            Window = new Window { Content = new GroupCrewBarView { DataContext = Bar }, Width = width, Height = 300 };
        }

        public async Task ShowAsync() {
            Window.Show();
            Rig.Connect();
            await WaitUntilAsync(() => { Settle(); return Bar.Chips.Count == 5; }, what: "the group read");
            Settle();
        }

        public void Settle() {
            for (var frame = 0; frame < 10; frame++) {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
            }
        }

        /// The chips laid out on screen, by their accessible names, left to right.
        public List<string> Shown() => [.. Window.GetVisualDescendants().OfType<CrewBarPanel>().Single().Children
            .Where(c => c.Bounds.X >= 0 && c.Bounds.Width > 0).OrderBy(c => c.Bounds.X)
            .Select(c => c.DataContext switch {
                CrewChip chip => chip.Label,
                CrewIdleSummary summary => summary.Label,
                _ => "?",
            })];

        public void Dispose() {
            Window.Close();
            Settle();
            Bar.Dispose();
            Turns.Dispose();
            Participants.Dispose();
            Rig.Dispose();
        }
    }

    /// With room, every agent has its own chip, the main first and named as such.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_wide_bar_shows_every_chip() => RunOnUiAsync(async () => {
        using var host = new Host(width: 1400);
        await host.ShowAsync();

        await Assert.That(host.Shown()).IsEquivalentTo(["Claude Code", "Codex", "Gemini", "Claude 2", "Codex 2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var main = host.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("crewChipBody"));
        await Assert.That(AutomationProperties.GetName(main)).IsEqualTo("Claude Code, main agent, idle");
    });

    /// Out of room, the idle guests fold into one "N idle" chip and the line does not wrap.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_narrow_bar_folds_the_idle_guests() => RunOnUiAsync(async () => {
        using var host = new Host(width: 420);
        await host.ShowAsync();

        await Assert.That(host.Shown()).IsEquivalentTo(["Claude Code", "4 idle"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var panel = host.Window.GetVisualDescendants().OfType<CrewBarPanel>().Single();
        await Assert.That(panel.Folded).IsTrue();
        await Assert.That(panel.Children.Select(c => c.Bounds.Y).Distinct().Count()).IsEqualTo(1);
    });

    /// A chip's open menu stays open, on the same chip, through the running clock and a re-read of the group.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_open_chip_menu_survives_the_clock_and_a_re_read() => RunOnUiAsync(async () => {
        var work = Turn(GroupChatStates.Running, "host");
        using var host = new Host(1400, work);
        await host.ShowAsync();
        var main = host.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("crewChipBody"));
        main.Flyout!.ShowAt(main);
        host.Settle();
        await Assert.That(main.Flyout.IsOpen).IsTrue();

        host.Rig.Time.Advance(TimeSpan.FromSeconds(2));
        host.Ticks.OnNext(System.Reactive.Unit.Default);
        host.Rig.Detail = host.Rig.Detail with { Turns = [work, Turn(GroupChatStates.Running, "g2", GroupChatTurnKinds.Ask)] };
        host.Rig.Nudge();
        await WaitUntilAsync(() => { host.Settle(); return host.Bar.Chips.Single(c => c.ParticipantId == "g2").IsActive; }, what: "the re-read");
        host.Settle();

        await Assert.That(main.Flyout.IsOpen).IsTrue();
        await Assert.That(host.Window.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("crewChipBody"))).IsSameReferenceAs(main);
        main.Flyout.Hide();
    });
}
