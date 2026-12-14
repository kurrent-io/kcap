using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Capacitor.App.Services;
using Markdig.Syntax;
using MarkView.Avalonia.Rendering;
using MarkView.Avalonia.SyntaxHighlighting;

namespace Capacitor.App.Views;

/// A code block under a Copy button, and under a Run it button when its text is a command. The
/// highlighting and its theme switch stay with MarkView's own renderer: this one captures the
/// block that renderer wrote and overlays it, so a MarkView upgrade keeps owning both.
public sealed class CodeBlockActionRenderer(MarkdownView view, CodeBlockActions actions) : AvaloniaObjectRenderer<CodeBlock> {
    static readonly TimeSpan CopiedFor = TimeSpan.FromSeconds(1.5);

    readonly TextMateCodeBlockRenderer _inner = new();

    protected override void Write(AvaloniaRenderer renderer, CodeBlock obj) {
        var mermaid = view.Flavor == MarkdownFlavor.GitHub && obj is FencedCodeBlock fenced
            && string.Equals(fenced.Info, "mermaid", StringComparison.OrdinalIgnoreCase);
        var scratch = new StackPanel();
        renderer.Push(scratch);
        _inner.Write(renderer, obj);
        renderer.Pop();
        if (scratch.Children.Count == 0 && !mermaid) return;
        var block = scratch.Children.FirstOrDefault()
            ?? new Border { Classes = { "markdown-code-block" }, Child = new TextBlock { Text = obj.Lines.ToString() } };
        // A control carries one parent: the scratch panel has to let go before the host adopts it.
        scratch.Children.Clear();
        // MarkView sets NoWrap as a local value, which a style cannot override, and the viewer's
        // horizontal scrollbar is off: without wrapping here, a long line clips at the border.
        if (block is Border { Child: TextBlock code }) code.TextWrapping = TextWrapping.Wrap;
        // The line group puts its newlines between lines and none after the last, so the text is
        // already what the block displays: trimming the end would drop a blank line it shows.
        var text = obj.Lines.ToString();
        if (mermaid) {
            renderer.WriteBlock(new MermaidFallback(view, block, text, obj.Span.Start));
        } else {
            renderer.WriteBlock(Host(block, text));
        }
    }

    /// The bang is what makes the block a command the composer can run rather than prose, and it
    /// has to be the text's own first character: the text is sent verbatim, so a block that only
    /// reaches a bang past some whitespace would send something that is not a command after all.
    internal static bool IsRunnable(string text) => text.StartsWith('!');

    Control Host(Control block, string text) {
        var strip = new StackPanel {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
        };
        strip.Classes.Add("markdown-code-actions");
        strip.Children.Add(CopyButton(text, guard: view.CopyGuard));
        // A view with no RunCode — the pull request reader — has nowhere to run one.
        if (view.RunCode is { } command && IsRunnable(text)) strip.Children.Add(RunButton(command, text));
        actions.Track(strip, text);

        var host = new Panel { Children = { block, strip } };
        host.Classes.Add("markdown-code-host");
        FocusVisibleWithin.SetIsEnabled(host, true);
        return host;
    }

    internal static Button CopyButton(string text, string label = "Copy", Func<Func<bool>>? guard = null) {
        var button = ActionButton(label, "markdown-code-copy");
        var copies = 0;
        button.Click += async (_, _) => {
            if (TopLevel.GetTopLevel(button)?.Clipboard is not { } clipboard) return;
            var allowed = guard?.Invoke();
            var mine = ++copies;
            try {
                var wrote = false;
                await MarkdownClipboard.InOrder(async () => {
                    if (allowed?.Invoke() == false) return;
                    await clipboard.SetTextAsync(text);
                    wrote = true;
                });
                if (!wrote) return;
                button.Content = "Copied";
            } catch (Exception) {
                button.Content = "Copy failed";
            }
            LiveAnnouncer.Polite(button, (string)button.Content);
            // The label is the only receipt a copy leaves, so a later copy's own receipt outranks
            // this one's expiry rather than being cut short by it.
            DispatcherTimer.RunOnce(() => { if (copies == mine) button.Content = label; }, CopiedFor);
        };
        return button;
    }

    /// The command itself, not a click handler that consults it: Avalonia then greys the button
    /// whenever the composer cannot take the command, instead of leaving a live-looking control
    /// whose click does nothing. The button unsubscribes when it leaves the tree, so a render per
    /// streamed delta leaves nothing behind on a command the view model owns for the session.
    internal static Button RunButton(ICommand command, string text) {
        var button = ActionButton("Run it", "markdown-code-run");
        button.Command = command;
        button.CommandParameter = text;
        return button;
    }

    static Button ActionButton(string label, string kind) {
        var button = new Button { Content = label };
        button.Classes.Add("markdown-code-action");
        button.Classes.Add(kind);
        return button;
    }
}
