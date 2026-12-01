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
using Capacitor.App.Tests.Unit.ViewModels;
using Capacitor.App.Tests.Unit.ViewModels.GroupChats;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// The composer's "Continue with…" chip opens its panel, which Escape dismisses, and every row in it is named.
public class ContinueWithFlyoutSmokeTests {
    sealed class Host : IDisposable {
        public readonly GroupChatRig Rig = new();
        public readonly ContinueWithViewModel ContinueWith;
        public readonly ChatTabViewModel Chat;
        public readonly ChatTabView View;
        public readonly Window Window;

        public Host() {
            Rig.Detail = GroupChatRig.DetailWith("codex");
            ContinueWith = new ContinueWithViewModel("a1", Rig.Session, Rig.Client, Observable.Return<string[]?>(["claude", "codex"]),
                Observable.Return<string[]?>([DaemonCapabilities.SharedWorkspace]), Observable.Return("mac-mini"),
                Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty),
                () => "", () => { });
            var time = new FakeTimeProvider();
            Chat = new ChatTabViewModel("a1", AgentOrigin.Remote,
                Observable.Return(new ChatSessionInfo("Running", "Running", "claude", null, null, false, false, "", "s-host")),
                Observable.Return<string[]?>(null), new AcceptingChatPromptInput(), new NoAttachmentUploader(), _ => new FakePagedFeed(),
                new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time)) { ContinueWith = ContinueWith };
            View = new ChatTabView { DataContext = Chat };
            Window = new Window { Content = View, Width = 900, Height = 700 };
        }

        public async Task ShowAsync() {
            Rig.Connect();
            await WaitUntilAsync(() => ContinueWith is { IsOffered: true, Participants.Count: 1 }, what: "the group read");
            Window.Show();
            Settle();
        }

        public void Settle() {
            for (var frame = 0; frame < 10; frame++) {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
            }
        }

        public Button Chip => View.FindControl<Button>("ContinueWithChip")!;

        public Flyout Flyout => (Flyout)Chip.Flyout!;

        public void Click(Control target) {
            var at = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)!.Value;
            Window.MouseDown(at, MouseButton.Left);
            Window.MouseUp(at, MouseButton.Left);
            Settle();
        }

        public void Dispose() {
            Window.Close();
            _ = Chat.TeardownAsync();
            ContinueWith.Dispose();
            Rig.Dispose();
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_chip_opens_the_flyout_and_Escape_closes_it() => RunOnUiAsync(async () => {
        using var host = new Host();
        await host.ShowAsync();
        await Assert.That(host.Chip.IsEffectivelyVisible).IsTrue();

        host.Click(host.Chip);
        await Assert.That(host.Flyout.IsOpen).IsTrue();
        await Assert.That(host.Flyout.Content).IsTypeOf<ContinueWithFlyout>();

        host.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        host.Settle();
        await Assert.That(host.Flyout.IsOpen).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Participant_rows_and_the_chip_have_accessible_names() => RunOnUiAsync(async () => {
        using var host = new Host();
        await host.ShowAsync();
        host.Click(host.Chip);

        var panel = (ContinueWithFlyout)host.Flyout.Content!;
        var names = panel.GetVisualDescendants().OfType<Button>().Select(AutomationProperties.GetName).ToList();

        await Assert.That(AutomationProperties.GetName(host.Chip)).IsEqualTo("Continue with another agent");
        await Assert.That(names).Contains("Make Claude Code the main agent");
        var chips = panel.GetVisualDescendants().OfType<LaunchChipsView>().Single();
        await Assert.That(host.ContinueWith.SelectedVendor).IsEqualTo("codex");
        await Assert.That(chips.FindControl<Button>("CodexSandboxChip")!.IsVisible).IsFalse();
        await Assert.That(chips.FindControl<Button>("CodexApprovalChip")!.IsVisible).IsFalse();
        await Assert.That(chips.FindControl<Button>("AgentChip")!.IsVisible).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Continue_closes_the_flyout_once_the_request_is_accepted() => RunOnUiAsync(async () => {
        using var host = new Host();
        host.Rig.Client.InviteAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(GroupChatRig.Written("p2")));
        await host.ShowAsync();
        host.Click(host.Chip);
        await Assert.That(host.Flyout.IsOpen).IsTrue();

        var panel = (ContinueWithFlyout)host.Flyout.Content!;
        host.Click(panel.FindControl<Button>("ContinueButton")!);
        await WaitUntilAsync(() => host.Rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == "MakeMainAsync"), what: "the switch");
        host.Settle();

        await Assert.That(host.Flyout.IsOpen).IsFalse();
    });
}
