using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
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

/// The work-context pane's PARTICIPANTS section folds from the keyboard and names its actions.
public class ParticipantsSectionSmokeTests {
    sealed class Host : IAsyncDisposable {
        public readonly GroupChatRig Rig;
        public readonly BehaviorSubject<AgentStatusDto?> Presence = new(null);
        public readonly WorkContextViewModel Vm;
        public readonly GroupParticipantsViewModel Participants;
        public readonly Window Window;

        public readonly InviteChoicesViewModel? Invite;

        /// <param name="plain">A host outside a group, offered Invite.</param>
        public Host(bool plain = false) {
            Rig = new GroupChatRig(plain ? null : "g1");
            var time = new FakeTimeProvider();
            Vm = new WorkContextViewModel(Presence, new FakeWorkContextSource(), time, new RecordingOpener(), new SessionRuns(time));
            Invite = plain
                ? new InviteChoicesViewModel(Rig.Session, Rig.Client,
                    Observable.Return<IReadOnlyList<DaemonInfo>>([new DaemonInfo { Name = "mac-mini", OwnerUserId = "me", Connected = true, SupportedVendors = ["claude", "codex"] }]),
                    Observable.Return<string?>("me"),
                    Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty),
                    new PlainSessionInvite("a1", Observable.Return(true), Observable.Return("mac-mini")))
                : null;
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Invite);
            Vm.Participants = Participants;
            Window = new Window { Content = new WorkContextView { DataContext = Vm }, Width = 320, Height = 900 };
        }

        public async Task ShowAsync(int rows = 2) {
            Window.Show();
            Presence.OnNext(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj", sessionId: "s-host"));
            Rig.Connect();
            await WaitUntilAsync(() => { AppearanceScope.Pump(Window); return Participants.Rows.Count == rows && (Invite is null || Invite.IsOffered); },
                what: "the participants");
            AppearanceScope.Pump(Window);
        }

        public T Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

        public async ValueTask DisposeAsync() {
            Window.Close();
            AppearanceScope.Pump(Window);
            Participants.Dispose();
            Invite?.Dispose();
            await Vm.TeardownAsync();
            Rig.Dispose();
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_section_header_toggles_with_enter_and_space() => RunOnUiAsync(async () => {
        await using var host = new Host();
        await host.ShowAsync();
        var header = host.Find<Button>("ParticipantsToggle");
        await Assert.That(host.Find<StackPanel>("ParticipantsSection").IsEffectivelyVisible).IsTrue();
        var expanded = host.Vm.ParticipantsExpanded;

        header.Focus(NavigationMethod.Directional);
        AppearanceScope.Press(host.Window, PhysicalKey.Enter);
        await Assert.That(host.Vm.ParticipantsExpanded).IsEqualTo(!expanded);
        header.Focus(NavigationMethod.Directional);
        AppearanceScope.Press(host.Window, PhysicalKey.Space);
        await Assert.That(host.Vm.ParticipantsExpanded).IsEqualTo(expanded);
        await Assert.That(AutomationProperties.GetName(header)).IsEqualTo(expanded ? "Participants, expanded" : "Participants, collapsed");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Make_main_is_named_for_its_agent() => RunOnUiAsync(async () => {
        await using var host = new Host();
        await host.ShowAsync();

        var makeMain = host.Find<ItemsControl>("ParticipantList").GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Name == "MakeMainButton").ToList();

        await Assert.That(makeMain.Select(b => AutomationProperties.GetName(b) ?? "")).IsEquivalentTo(["Make Codex the main agent"]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_plain_session_shows_the_host_and_invite() => RunOnUiAsync(async () => {
        await using var host = new Host(plain: true);
        await host.ShowAsync(rows: 1);

        await Assert.That(host.Find<StackPanel>("ParticipantsSection").IsEffectivelyVisible).IsTrue();
        if (!host.Vm.ParticipantsExpanded) host.Vm.ToggleParticipantsCommand.Execute().Subscribe();
        AppearanceScope.Pump(host.Window);
        await Assert.That(host.Find<Button>("InviteButton").IsEffectivelyVisible).IsTrue();
        var labels = host.Find<ItemsControl>("ParticipantList").GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        await Assert.That(labels).Contains("Claude Code");
        await Assert.That(labels).Contains("Main");
    });
}
