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
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// The work-context pane's PARTICIPANTS section folds from the keyboard and names its actions.
public class ParticipantsSectionSmokeTests {
    sealed class Host : IAsyncDisposable {
        public readonly GroupChatRig Rig = new();
        public readonly BehaviorSubject<AgentStatusDto?> Presence = new(null);
        public readonly WorkContextViewModel Vm;
        public readonly GroupParticipantsViewModel Participants;
        public readonly Window Window;

        public Host() {
            var time = new FakeTimeProvider();
            Vm = new WorkContextViewModel(Presence, new FakeWorkContextSource(), time, new RecordingOpener(), new SessionRuns(time));
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor);
            Vm.Participants = Participants;
            Window = new Window { Content = new WorkContextView { DataContext = Vm }, Width = 320, Height = 900 };
        }

        public async Task ShowAsync() {
            Window.Show();
            Presence.OnNext(Agent("a1", "claude", hasTerminal: true, repoPath: "/repo/myproj", sessionId: "s-host"));
            Rig.Connect();
            await WaitUntilAsync(() => { AppearanceScope.Pump(Window); return Participants.Rows.Count == 2; }, what: "the group read");
            AppearanceScope.Pump(Window);
        }

        public T Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

        public async ValueTask DisposeAsync() {
            Window.Close();
            AppearanceScope.Pump(Window);
            Participants.Dispose();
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
}
