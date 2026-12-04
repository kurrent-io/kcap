using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.ViewModels.GroupChats;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// A solo hosted session's side pane offers to bring in another agent; letting it continue the work is confirmed first.
public class BringInCardSmokeTests {
    sealed class Host : IAsyncDisposable {
        public readonly GroupChatRig Rig = new(listedGroup: null);
        public readonly BehaviorSubject<AgentStatusDto?> Presence = new(null);
        public readonly WorkContextViewModel Vm;
        public readonly InviteChoicesViewModel Invite;
        public readonly ContinueWithViewModel ContinueWith;
        public readonly GroupParticipantsViewModel Participants;
        public readonly Window Window;

        public Host() {
            var time = new FakeTimeProvider();
            Vm = new WorkContextViewModel(Presence, new FakeWorkContextSource(), time, new RecordingOpener(), new SessionRuns(time));
            var catalog = Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty);
            Invite = new InviteChoicesViewModel(Rig.Session, Rig.Client,
                Observable.Return<IReadOnlyList<DaemonInfo>>([new DaemonInfo { Name = "mac-mini", OwnerUserId = "me", Connected = true, SupportedVendors = ["claude", "codex"] }]),
                Observable.Return<string?>("me"), catalog, new PlainSessionInvite("a1", Observable.Return(true), Observable.Return("mac-mini")));
            ContinueWith = new ContinueWithViewModel("a1", Rig.Session, Rig.Client, Observable.Return<string[]?>(["claude", "codex"]),
                Observable.Return<string[]?>([DaemonCapabilities.SharedWorkspace]), Observable.Return("mac-mini"), catalog, () => "", () => { });
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Invite);
            Vm.Participants = Participants;
            Vm.BringIn = new BringInAgentViewModel(Participants, Invite, ContinueWith);
            Window = new Window { Content = new WorkContextView { DataContext = Vm }, Width = 320, Height = 900 };
        }

        public async Task ShowAsync() {
            Window.Show();
            Presence.OnNext(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj", sessionId: "s-host"));
            Rig.Connect();
            await WaitUntilAsync(() => { AppearanceScope.Pump(Window); return Vm.BringIn!.IsShown && Vm.BringIn.CanContinue; }, what: "the card");
            AppearanceScope.Pump(Window);
        }

        public T Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

        public async ValueTask DisposeAsync() {
            Window.Close();
            AppearanceScope.Pump(Window);
            Vm.BringIn?.Dispose();
            Participants.Dispose();
            ContinueWith.Dispose();
            Invite.Dispose();
            await Vm.TeardownAsync();
            Rig.Dispose();
        }
    }

    /// What a click runs: the command the view bound to the button.
    static void Click(Button button) => button.Command!.Execute(button.CommandParameter);

    /// The card's Continue row opens the pick, whose Next asks before anything happens; only the confirm starts the group.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Continuing_from_the_card_asks_before_it_starts() => RunOnUiAsync(async () => {
        await using var host = new Host();
        host.Rig.Client.CreateAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(
            GroupChatCallKind.Ok, new() { GroupId = "g1", ParticipantId = "p2" })));
        await host.ShowAsync();
        var row = host.Find<Button>("BringInContinueButton");
        row.Flyout!.ShowAt(row);
        AppearanceScope.Pump(host.Window);
        var panel = (ContinueWithFlyout)((Flyout)row.Flyout).Content!;
        Button InPanel(string name) => panel.GetVisualDescendants().OfType<Button>().First(b => b.Name == name);

        Click(InPanel("ContinueButton"));
        AppearanceScope.Pump(host.Window);

        await Assert.That(InPanel("ConfirmContinueButton").IsEffectivelyVisible).IsTrue();
        await host.Rig.Client.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);

        Click(InPanel("ConfirmContinueButton"));
        await WaitUntilAsync(() => { AppearanceScope.Pump(host.Window); return host.Rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.CreateAsync)); },
            what: "the create");
        row.Flyout.Hide();
    });
}
