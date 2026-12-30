using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.LocalIpc;
using DynamicData;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.Views;

public partial class ChatTabViewSmokeTests {
    /// The draft grows upward from one line to a cap and then scrolls inside the field; Send stays
    /// where the pointer left it the whole way, and nothing goes out on Shift+Enter.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_composer_keeps_Send_still_as_a_draft_grows_and_then_scrolls() =>
        RunOnUiAsync(async () => {
            var host = new Host(show: false);
            try {
                host.Window.Height = 390;
                host.Show();
                var send = host.View.FindControl<Button>("SendButton")!;
                var client = await host.AttachAsync(Tmp.CreateFile("stationary.jsonl", [UserLine]));
                host.Settle();
                var emptyHeight = host.Composer.Bounds.Height;
                var actionY = send.TranslatePoint(default, host.Window)!.Value.Y;

                host.Type("first line");
                host.PressEnter(RawInputModifiers.Shift);
                host.Type("second line");
                host.Settle();
                await Assert.That(host.Composer.Bounds.Height).IsGreaterThan(emptyHeight);
                await Assert.That(send.TranslatePoint(default, host.Window)!.Value.Y).IsEqualTo(actionY);

                for (var i = 0; i < 12; i++) {
                    host.PressEnter(RawInputModifiers.Shift);
                    host.Type("more draft");
                }
                host.Settle();
                var editorScroll = host.Composer.GetVisualDescendants().OfType<ScrollViewer>().Single();
                await Assert.That(editorScroll.Extent.Height).IsGreaterThan(editorScroll.Viewport.Height);
                await Assert.That(editorScroll.Offset.Y).IsGreaterThan(0);
                await Assert.That(send.TranslatePoint(default, host.Window)!.Value.Y).IsEqualTo(actionY);
                await Assert.That(client.SentInput).IsEmpty();
                await Assert.That(host.Composer.IsFocused).IsTrue();
            } finally { await host.CloseAsync(); }
        });

    /// A notice whose fix is one action puts that action beside the draft, announced politely, and
    /// recovering keeps the draft and its attachment for the send that follows.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Inline_recovery_keeps_the_draft_and_attachment() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var retried = false;
            using var retryCommand = ReactiveUI.Reactive.ReactiveCommand.Create(() => { retried = true; });
            host.Chat.WorkspaceNotice = SessionConnectionPresentation.Failed(retryCommand);
            host.Type("keep this draft");
            host.Chat.Tray.AddAll([new StagedAttachment("notes.txt", "text/plain", new byte[] { 1 })]);
            host.PressEnter(RawInputModifiers.None);
            host.Settle();
            var feedback = host.View.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Name == "ComposerFeedbackText");
            await Assert.That(feedback.Text).IsEqualTo("Couldn’t reconnect to this session");
            var peer = ControlAutomationPeer.CreatePeerForElement(feedback);
            await Assert.That(peer.GetLiveSetting()).IsEqualTo(AutomationLiveSetting.Polite);
            await Assert.That(peer.GetName()).IsEqualTo("Couldn’t reconnect to this session");
            await Assert.That(host.Composer.IsFocused).IsTrue();
            var retries = host.View.GetVisualDescendants().OfType<Button>()
                .Where(b => b is { IsEffectivelyVisible: true, Content: "Retry" }).ToList();
            await Assert.That(retries).Count().IsEqualTo(1);
            Click(host, retries.Single());
            await Assert.That(retried).IsTrue();
            await Assert.That(host.Composer.IsFocused).IsTrue();
            await Assert.That(host.Chat.ComposerText).IsEqualTo("keep this draft");
            await Assert.That(Chips(host).Single().FileName).IsEqualTo("notes.txt");
            var remove = host.View.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ChipRemove");
            await Assert.That(AutomationProperties.GetName(remove)).IsEqualTo("Remove attachment notes.txt");
            Click(host, remove);
            await Assert.That(host.Chat.Tray.HasAttachments).IsFalse();
            await Assert.That(host.Chat.ComposerText).IsEqualTo("keep this draft");

            var client = await host.AttachAsync(Tmp.CreateFile("recovered.jsonl", [UserLine]));
            host.Chat.WorkspaceNotice = null;
            host.Settle();
            await Assert.That(peer.GetLiveSetting()).IsEqualTo(AutomationLiveSetting.Off);
            await Assert.That(host.Chat.ComposerText).IsEqualTo("keep this draft");
            host.Composer.Focus();
            await host.SendAsync();
            await Assert.That(host.Chat.ComposerText).IsEmpty();
            await Assert.That(client.SentInput.Count).IsEqualTo(2);
            await Assert.That(client.SentInput[0]).IsEquivalentTo(TerminalInputEncoder.Paste("keep this draft"));
            await Assert.That(client.SentInput[1]).IsEquivalentTo(new byte[] { 13 });
        } finally { await host.CloseAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_upload_returns_to_the_same_draft_and_keeps_the_file() =>
        RunOnUiAsync(async () => {
            var host = new Host();
            try {
                var client = await host.AttachAsync(Tmp.CreateFile("failed-upload.jsonl", [UserLine]));
                host.AllowAttachments();
                host.Type("send with notes");
                host.Chat.Tray.AddAll([new StagedAttachment("notes.txt", "text/plain", new byte[] { 1 })]);

                Click(host, host.View.FindControl<Button>("SendButton")!);

                await Assert.That(host.View.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Name == "ComposerFeedbackText").Text).Contains("sign in to attach files");
                await Assert.That(host.Composer.IsFocused).IsTrue();
                await Assert.That(host.Chat.ComposerText).IsEqualTo("send with notes");
                await Assert.That(Chips(host).Single().FileName).IsEqualTo("notes.txt");
                await Assert.That(client.SentInput).IsEmpty();
            } finally { await host.CloseAsync(); }
        });

    /// A terminal question taller than its cap becomes a tab stop that pages, and its choices still
    /// take Enter while the draft waits behind the menu.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Terminal_choices_scroll_and_accept_keyboard_input_while_the_draft_is_blocked() =>
        RunOnUiAsync(async () => {
            var host = new Host(show: false);
            try {
                host.Window.Height = 365;
                host.Show();
                var path = Tmp.CreateFile("limit-menu.jsonl", [UserLine]);
                var client = await host.AttachAsync(path);
                host.Type("hold my draft");
                host.Daemon.Agents.AddOrUpdate(Agent("a1", "claude", hasTerminal: true) with {
                    TranscriptPath = path,
                    UsageLimit = new(UsageLimitKinds.Blocked, "You hit your session limit", "What do you want to do?", [
                        new(1, "Stop and wait for the reset"), new(2, "Keep waiting"), new(3, "Ask your admin for more usage"),
                    ]),
                });
                host.Settle();

                await Assert.That(host.Composer.IsEnabled).IsFalse();
                var context = host.View.FindControl<ScrollViewer>("ComposerPromptContext")!;
                await Assert.That(context.Focus(NavigationMethod.Tab)).IsTrue();
                host.Press(PhysicalKey.PageDown);
                host.Settle();
                await Assert.That(context.Offset.Y).IsGreaterThan(0);

                var choice = context.GetVisualDescendants().OfType<Button>()
                    .Single(b => b is { DataContext: TerminalMenuChoiceViewModel { Label: "Ask your admin for more usage" }, Content: TextBlock });
                choice.Focus(NavigationMethod.Tab);
                host.Press(PhysicalKey.Enter);
                await WaitUntilAsync(() => client.SentInput.Any(bytes => bytes is [(byte)'3']), what: "terminal choice written");
                await Assert.That(host.Chat.ComposerText).IsEqualTo("hold my draft");
            } finally { await host.CloseAsync(); }
        });

    /// The mode caret opens only when Send could go out, unless a topic mode is what holds Send back:
    /// then it stays open so a plain send can be chosen again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_send_mode_caret_follows_Send_but_always_allows_a_return_to_a_plain_send() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            await host.AttachAsync(Tmp.CreateFile("send-mode.jsonl", [UserLine]));
            var caret = host.View.FindControl<Button>("SendModeButton")!;
            var send = host.View.FindControl<Button>("SendButton")!;
            await Assert.That(send.IsEffectivelyEnabled).IsFalse();
            await Assert.That(caret.IsEffectivelyEnabled).IsFalse();

            host.Type("draft");
            host.Settle();
            await Assert.That(send.IsEffectivelyEnabled).IsTrue();
            await Assert.That(caret.IsEffectivelyEnabled).IsTrue();

            host.Chat.SendMode = ChatSendMode.NewTopic;
            host.Chat.ComposerText = "";
            host.Settle();
            await Assert.That(send.IsEffectivelyEnabled).IsFalse();
            await Assert.That(caret.IsEffectivelyEnabled).IsTrue();
            host.Chat.SendMode = ChatSendMode.Send;
            host.Settle();
            await Assert.That(caret.IsEffectivelyEnabled).IsFalse();
        } finally { await host.CloseAsync(); }
    });

    /// Enter during an input method's preedit commits the candidate, not the draft.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Composer_preedit_Enter_does_not_send_the_uncommitted_text() => RunOnUiAsync(async () => {
        var host = new Host();
        try {
            var client = await host.AttachAsync(Tmp.CreateFile("preedit.jsonl", [UserLine]));
            host.Type("draft");
            host.Settle();
            var presenter = host.Composer.GetVisualDescendants().OfType<TextPresenter>().Single();
            presenter.SetValue(TextPresenter.PreeditTextProperty, "候補");
            host.PressEnter(RawInputModifiers.None);
            await Assert.That(client.SentInput).IsEmpty();
            await Assert.That(host.Chat.ComposerText).IsEqualTo("draft");

            presenter.ClearValue(TextPresenter.PreeditTextProperty);
            host.PressEnter(RawInputModifiers.None);
            await WaitUntilAsync(() => client.SentInput.Count == 1, what: "the committed send");
        } finally { await host.CloseAsync(); }
    });
}
