using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.ViewModels.GroupChats;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// A solo hosted session's side pane offers to bring in another agent, with named rows to ask it or let it continue.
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

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_card_offers_both_rows_named() => RunOnUiAsync(async () => {
        await using var host = new Host();
        await host.ShowAsync();

        await Assert.That(host.Find<StackPanel>("BringInSection").IsEffectivelyVisible).IsTrue();
        var ask = host.Find<Button>("BringInAskButton");
        var cont = host.Find<Button>("BringInContinueButton");
        await Assert.That((ask.IsEffectivelyVisible, cont.IsEffectivelyVisible)).IsEqualTo((true, true));
        await Assert.That(AutomationProperties.GetName(cont)).IsEqualTo("Let another agent continue the work; this agent leaves");
        var texts = host.Find<StackPanel>("BringInSection").GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        await Assert.That(texts).Contains(BringInAgentViewModel.Eyebrow);
        await Assert.That(texts).Contains(BringInAgentViewModel.Line);
    });
}
