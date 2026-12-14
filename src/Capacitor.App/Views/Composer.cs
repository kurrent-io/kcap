using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Capacitor.App.ViewModels.Composer;

namespace Capacitor.App.Views;

/// A prompt card wired to the <see cref="IComposer"/> its text box shows: attachments by paste, drop and pick,
/// and the / and @ picker.
public sealed class Composer {
    AttachmentDropPaste? _attachments;

    internal TextPresenter? Presenter { get; private set; }
    /// An input method is composing: its preedit text is not yet the draft's, so no key may act on it.
    internal bool IsComposing => !string.IsNullOrEmpty(Presenter?.PreeditText);

    Composer() { }

    internal Task? PendingIntakeForTesting => _attachments?.PendingIntakeForTesting;

    /// <paramref name="card"/> must contain <paramref name="input"/>: the picker takes its keys there, ahead of the
    /// host's own handlers on the input. Attachments follow the card's visual tree, so a view swapped out and back
    /// comes back with them.
    public static Composer Attach(Control card, TextBox input, Button? pick) {
        var composer = new Composer();
        IComposer? Current() => input.DataContext as IComposer;
        input.TemplateApplied += (_, e) => composer.Presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
        ComposerPickerPopup.Attach(card, input, () => Current()?.Picker, () => composer.IsComposing);
        card.AttachedToVisualTree += (_, _) =>
            composer._attachments ??= AttachmentDropPaste.Attach(card, input, pick, Current, TimeProvider.System);
        card.DetachedFromVisualTree += (_, _) => {
            composer._attachments?.Dispose();
            composer._attachments = null;
        };

        return composer;
    }
}
