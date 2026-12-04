using System.Collections.Frozen;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.ViewModels.GroupChats;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Remote.Models;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// The crew bar's Invite opens a panel over the group daemon's harnesses that announces when the chosen one can only be
/// asked to stay read-only.
public class InviteGuestViewSmokeTests {
    sealed class Host : IAsyncDisposable {
        public readonly GroupChatRig Rig = new();
        public readonly InviteChoicesViewModel Invite;
        public readonly GroupParticipantsViewModel Participants;
        public readonly GroupTurnsViewModel Turns;
        public readonly GroupCrewBarViewModel Bar;
        public readonly Window Window;

        public Host() {
            Invite = new InviteChoicesViewModel(Rig.Session, Rig.Client,
                Observable.Return<IReadOnlyList<DaemonInfo>>([new DaemonInfo {
                    Name = "mac-mini", OwnerUserId = "me", Connected = true, SupportedVendors = ["claude", "codex"],
                }]),
                Observable.Return<string?>("me"),
                Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty));
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Invite);
            Turns = new GroupTurnsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, _ => { });
            Bar = new GroupCrewBarViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Participants, Turns, Invite, _ => { },
                Rig.Time, Observable.Never<System.Reactive.Unit>());
            Window = new Window { Content = new GroupCrewBarView { DataContext = Bar }, Width = 720, Height = 600 };
        }

        public async Task ShowAsync() {
            Window.Show();
            Rig.Connect();
            await WaitUntilAsync(() => { Settle(); return Bar.CanInvite; }, what: "the group read");
            Settle();
        }

        public void Settle() {
            for (var frame = 0; frame < 10; frame++) {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
            }
        }

        public T Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

        public void Click(Control target) {
            var root = TopLevel.GetTopLevel(target)!;
            var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), root)!.Value;
            root.MouseDown(at, MouseButton.Left);
            root.MouseUp(at, MouseButton.Left);
            Settle();
        }

        public async ValueTask DisposeAsync() {
            Window.Close();
            Settle();
            Bar.Dispose();
            Turns.Dispose();
            Participants.Dispose();
            Invite.Dispose();
            await Task.CompletedTask;
            Rig.Dispose();
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Invite_opens_over_the_group_daemons_harnesses_and_announces_the_note() => RunOnUiAsync(async () => {
        await using var host = new Host();
        await host.ShowAsync();
        var invite = host.Find<Button>("CrewInviteButton");
        await Assert.That(AutomationProperties.GetName(invite)).IsEqualTo("Invite another agent");

        host.Click(invite);
        var flyout = (Flyout)invite.Flyout!;
        await Assert.That(flyout.IsOpen).IsTrue();
        var panel = (InviteGuestView)flyout.Content!;

        var chips = panel.GetVisualDescendants().OfType<LaunchChipsView>().Single();
        await Assert.That(chips.FindControl<Button>("PermissionChip")!.IsVisible).IsFalse();
        var before = chips.OpenMenuForTesting;
        host.Click(chips.FindControl<Button>("AgentChip")!);
        await WaitUntilAsync(() => chips.OpenMenuForTesting is { } opened && opened != before, what: "the harness menu");
        host.Settle();
        var tabs = ((Control)chips.OpenMenuForTesting!.Content!).GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("kcapVendorTab") && b.IsEnabled).Select(b => AutomationProperties.GetName(b) ?? "").ToList();
        await Assert.That(tabs).IsEquivalentTo(["Claude Code", "Codex"]);
        chips.OpenMenuForTesting.Hide();
        host.Settle();

        await host.Invite.ChooseHarnessAsync("codex");
        host.Settle();
        var note = panel.FindControl<TextBlock>("PostureNote")!;
        await Assert.That(note.IsEffectivelyVisible).IsTrue();
        await Assert.That(note.Text).IsEqualTo("Codex can't be held read-only on this machine. Its answers follow instructions only.");
        await Assert.That(AutomationProperties.GetLiveSetting(note)).IsEqualTo(AutomationLiveSetting.Polite);
    });
}
