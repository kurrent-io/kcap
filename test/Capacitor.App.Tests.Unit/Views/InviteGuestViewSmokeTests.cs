using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.ViewModels.GroupChats;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// The PARTICIPANTS section's Invite opens a panel over the group daemon's harnesses that announces when the chosen
/// one can only be asked to stay read-only.
public class InviteGuestViewSmokeTests {
    sealed class Host : IAsyncDisposable {
        public readonly GroupChatRig Rig = new();
        public readonly BehaviorSubject<AgentStatusDto?> Presence = new(null);
        public readonly WorkContextViewModel Vm;
        public readonly InviteChoicesViewModel Invite;
        public readonly GroupParticipantsViewModel Participants;
        public readonly Window Window;

        public Host() {
            var time = new FakeTimeProvider();
            Vm = new WorkContextViewModel(Presence, new FakeWorkContextSource(), time, new RecordingOpener(), new SessionRuns(time));
            Invite = new InviteChoicesViewModel(Rig.Session, Rig.Client,
                Observable.Return<IReadOnlyList<DaemonInfo>>([new DaemonInfo {
                    Name = "mac-mini", OwnerUserId = "me", Connected = true, SupportedVendors = ["claude", "codex"],
                }]),
                Observable.Return<string?>("me"),
                Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty));
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Invite);
            Vm.Participants = Participants;
            Window = new Window { Content = new WorkContextView { DataContext = Vm }, Width = 360, Height = 900 };
        }

        public async Task ShowAsync() {
            Window.Show();
            Presence.OnNext(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj", sessionId: "s-host"));
            Rig.Connect();
            await WaitUntilAsync(() => { Settle(); return Participants.Rows.Count == 2 && Invite.IsOffered; }, what: "the group read");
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
            Participants.Dispose();
            Invite.Dispose();
            await Vm.TeardownAsync();
            Rig.Dispose();
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Invite_opens_over_the_group_daemons_harnesses_and_announces_the_note() => RunOnUiAsync(async () => {
        await using var host = new Host();
        await host.ShowAsync();
        var invite = host.Find<Button>("InviteButton");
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
