using System.Reactive.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.ViewModels;
using Capacitor.App.Tests.Unit.ViewModels.GroupChats;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Composer;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

/// In a group chat, "@" lists the guests ahead of files; picking one makes it the ask's recipient, shown as a named chip.
public class ComposerParticipantPickerSmokeTests {
    sealed class Host : IDisposable {
        public readonly GroupChatRig Rig = new();
        public readonly GroupChatInput Input;
        public readonly ComposerPicker Picker;
        public readonly ChatTabViewModel Chat;
        public readonly ChatTabView View;
        public readonly Window Window;

        public Host() {
            Input = new GroupChatInput(new AcceptingChatPromptInput(), Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor);
            Picker = new ComposerPicker(Observable.Return<ComposerContext?>(new("/repo", HarnessId.Claude)),
                new CommandCompletion(_ => Task.FromResult<IReadOnlyList<HostedAgentCommand>>([]), _ => '/'),
                new MentionCompletion(_ => Task.FromResult<IReadOnlyList<string>>(["src/Codec.cs"]), (_, _) => Task.FromResult<IReadOnlyList<string>>([])),
                Input.Participants, Input.Pick);
            var time = new FakeTimeProvider();
            Chat = new ChatTabViewModel("a1", AgentOrigin.Remote,
                Observable.Return(new ChatSessionInfo("Running", "Running", "claude", null, null, false, false, "", "s-host")),
                Observable.Return<string[]?>(null), Input, new NoAttachmentUploader(), _ => new FakePagedFeed(),
                new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time)) { Picker = Picker };
            View = new ChatTabView { DataContext = Chat };
            Window = new Window { Content = View, Width = 900, Height = 700 };
        }

        public async Task ShowAsync() {
            await Rig.ReadyAsync();
            Window.Show();
            Settle();
        }

        public TextBox Composer => View.FindControl<TextBox>("ComposerInput")!;

        public void Settle() {
            for (var frame = 0; frame < 10; frame++) {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
            }
        }

        public void Dispose() {
            Window.Close();
            _ = Chat.TeardownAsync();
            Picker.Dispose();
            Rig.Dispose();
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Picking_a_guest_with_at_makes_it_the_named_recipient() => RunOnUiAsync(async () => {
        using var host = new Host();
        await host.ShowAsync();

        host.Composer.Focus();
        host.Window.KeyTextInput("@");
        await WaitUntilAsync(() => { host.Settle(); return host.Picker.Rows.Count > 0; }, what: "the picker rows");
        await Assert.That(host.Picker.Rows[0]).IsTypeOf<ParticipantMention>();
        await Assert.That(host.Picker.Rows.OfType<FileMention>().Count()).IsEqualTo(1);

        // Enter picks only while the popup is open, so the inserted name proves it opened on the guest row.
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        host.Settle();

        await Assert.That(host.Composer.Text).IsEqualTo("@Codex ");
        await Assert.That(host.Input.Recipient?.ParticipantId).IsEqualTo("codex");
        var chip = host.View.FindControl<Control>("RecipientChip")!;
        await Assert.That(chip.IsEffectivelyVisible).IsTrue();
        await Assert.That(AutomationProperties.GetName(chip)).IsEqualTo("Asking Codex");
    });
}
