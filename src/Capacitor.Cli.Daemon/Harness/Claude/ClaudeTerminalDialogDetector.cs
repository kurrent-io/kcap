using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// Reads Claude Code's dialogs from the live screen. The footer must end the screen: ordinary
/// output has the prompt box below it. Forms and unreadable lists return no choices so clients
/// show the screen and direct the user to Terminal.
internal static class ClaudeTerminalDialogDetector {
    const string SelectFooter = "Enter to confirm · Esc to cancel";
    // A select menu may name what Enter does and add keys of its own before Esc (`/model`).
    const string EnterHint = "Enter to ";
    const string FormFooter = "←/→ to change · Enter to continue · Esc to cancel";
    const string ApprovalFooter = "Esc to cancel · Tab to amend";
    // AskUserQuestion's navigation hint varies with the number of questions; this prefix does not.
    const string QuestionFooter = "Enter to select · ";
    // A question's first row under its rule: one header chip, or a tab row across several questions.
    const string QuestionChips = "☐☒✔←";
    const char   Cursor = '❯';
    // The fullscreen TUI tops a panel (settings, status, usage, pickers) with this edge in place of
    // the prompt box. Every such panel closes with Esc, whatever else its footer offers, and its
    // lists scroll, so the rows on screen are not all the choices there are.
    const string PanelEdge = "▔▔▔▔▔▔▔▔";
    // The viewport marker is padded apart from content; arrows inside text are not controls.
    const string ScrollMarker = "  ↓";
    // Offers Claude opens on its own, mid-session, with unnumbered choices and no footer. Unnumbered
    // rows ending the screen are too common in output to be read as a dialog under any other headline.
    static readonly string[] OfferHeadlines = ["Make auto mode your default permission mode?"];

    /// <param name="cols">The width the screen was drawn at, which decides where a label wrapped.</param>
    internal static TerminalDialogDto? Parse(string screen, int cols) => Read(screen, cols).Dialog;

    /// IncompleteRedraw is set when the cursor is not on exactly one row: the chunk ended between
    /// drawing the new cursor and erasing the old one.
    internal static (TerminalDialogDto? Dialog, bool IncompleteRedraw) Read(string screen, int cols) {
        var lines  = screen.Split('\n');
        var footer = Array.FindLastIndex(lines, l => l.Trim().Length > 0);
        if (footer < 0) return (null, false);
        var footerText = lines[footer].Trim();
        var select = IsSelectFooter(footerText);
        var approval = footerText.StartsWith(ApprovalFooter, StringComparison.Ordinal);
        var asked = false;
        string[] region;
        if (QuestionRegion(lines, footer, footerText) is { } question) {
            region = question;
            select = asked = true;
        } else if (PanelTop(lines, footer) is { } top && (ClosesWithEsc(footerText) || ScrolledPastFooter(footerText))) {
            // A panel scrolled past its footer still holds the keyboard; its last row is content.
            region = ClosesWithEsc(footerText) ? lines[(top + 1)..footer] : lines[(top + 1)..(footer + 1)];
            select = false;
        } else {
            var form = footerText.StartsWith(FormFooter, StringComparison.Ordinal);
            var escOnly = !select && !approval && !form && ClosesWithEsc(footerText);
            if (!select && !approval && !form && !escOnly) return AbovePromptBox(lines, cols) ?? FooterlessMenu(lines, footer, cols);
            // Approval previews have dashed rules around the command. Keep the command in the
            // screen-only fallback by starting at the solid dialog edge above the preview.
            var border = Array.FindLastIndex(lines, footer,
                line => IsRule(line) && (!approval || line.Trim()[0] is '─' or '━'));
            if (border < 0) return (null, false);
            region = lines[(border + 1)..footer];
            // A panel with only an Esc footer is a dialog when it has rows of its own; the prompt
            // box's lower edge with a stray hint under it is not.
            if (escOnly && (region.All(l => l.Trim().Length == 0) || IsPromptBoxBottom(lines, border))) return (null, false);
        }

        return Menu(region, cols, select, asked);
    }

    static bool IsSelectFooter(string footerText) =>
        footerText.StartsWith(SelectFooter, StringComparison.Ordinal)
        || footerText.StartsWith(EnterHint, StringComparison.Ordinal) && ClosesWithEsc(footerText);

    /// A select menu Claude opens between turns, such as the auto-mode setup offer, can be drawn above the
    /// prompt box instead of in its place, and it takes the keyboard all the same. Its edge starts the row,
    /// as no transcript output does, and only a menu read whole counts: the rows above the box are output too.
    static (TerminalDialogDto? Dialog, bool IncompleteRedraw)? AbovePromptBox(string[] lines, int cols) {
        if (ClaudePromptBox.Top(lines) is not { } box || box < 1) return null;

        var footer = Array.FindLastIndex(lines, box - 1, l => l.Trim().Length > 0);
        if (footer < 0 || !IsSelectFooter(lines[footer].Trim())) return null;

        var border = Array.FindLastIndex(lines, footer, IsRule);
        if (border < 0 || !IsPromptRule(lines[border])) return null;

        var (dialog, incomplete) = Menu(lines[(border + 1)..footer], cols, select: true, asked: false);
        if (incomplete) return (null, true);

        return dialog is { Options.Count: > 0 } ? (dialog, false) : null;
    }

    static (TerminalDialogDto? Dialog, bool IncompleteRedraw) Menu(string[] region, int cols, bool select, bool asked) {
        // Forms and amendable approvals use the screen-only fallback; only select menus promise
        // that moving the cursor and pressing Enter is one answer.
        (List<string> options, int selected, int firstRow, bool incomplete) = select
            ? ReadOptions(region, cols, asked)
            : ([], -1, region.Length, false);
        var paragraphs = Paragraphs(region[..firstRow].Select(l => l.Trim()));
        // The question, not the chip naming it, is what a surface should lead with.
        if (asked && paragraphs.Count > 1) paragraphs.RemoveAt(0);
        var heading = paragraphs.FirstOrDefault() ?? "";
        var body = string.Join('\n', paragraphs.Skip(1));
        var shown = string.Join('\n', region.Select(l => l.TrimEnd())).Trim('\n');

        return (new TerminalDialogDto(heading, body, options, selected, shown), incomplete);
    }

    /// Same-column rows that could wrap are also possible choices. Guessing that boundary can
    /// merge a decline choice into an approval, so ambiguous lists use the screen-only fallback.
    /// A question's numbered rows cannot be wrapped text, and the deeper rows under one are its
    /// description, kept apart from the label.
    static (List<string> Options, int Selected, int FirstRow, bool Incomplete) ReadOptions(string[] region, int cols, bool asked) {
        var cursorRows = Enumerable.Range(0, region.Length).Where(i => region[i].TrimStart().StartsWith(Cursor)).ToList();
        if (cursorRows.Count != 1) return ([], -1, region.Length, true);

        var cursor = cursorRows[0];
        var mark   = region[cursor].IndexOf(Cursor);
        var column = mark + 1 + Indent(region[cursor][(mark + 1)..]);

        var first = cursor;
        while (first > 0 && region[first - 1].Trim().Length > 0 && Indent(region[first - 1]) >= column) first--;
        var last = cursor;
        while (last + 1 < region.Length && region[last + 1].Trim().Length > 0 && Indent(region[last + 1]) >= column) last++;

        var options  = new List<string>();
        var selected = -1;
        var described = false;
        for (var i = first; i <= last; i++) {
            var line = i == cursor ? region[i][(mark + 1)..] : region[i];
            if (i != cursor && options.Count > 0 && Indent(line) > column) {
                options[^1] += (asked && !described ? " — " : " ") + line.Trim();
                described = asked;
                continue;
            }
            described = false;
            if (!asked && i != cursor && options.Count > 0 && CouldWrap(region[i - 1], line, cols))
                return ([], -1, first, false);
            if (i == cursor) selected = options.Count;
            options.Add(StripNumber(line.Trim()));
        }

        if (options.Count < 2 || options.Any(IsCheckbox)) return ([], -1, first, false);
        return (options, selected, first, false);
    }

    static bool CouldWrap(string above, string line, int cols) {
        var word = line.Trim().Split(' ')[0];
        return above.TrimEnd().Length + 1 + word.Length > cols;
    }

    /// The question's rows from under its rule, with the rule that sets "Chat about this" apart
    /// dropped so that row stays a choice. The review step closing a series has no footer, so
    /// without one only the series' tab row and a last row that is a choice make it a question.
    static string[]? QuestionRegion(string[] lines, int footer, string footerText) {
        var footed = footerText.StartsWith(QuestionFooter, StringComparison.Ordinal) && ClosesWithEsc(footerText);
        for (var i = footer - 1; i >= 0; i--) {
            if (!IsRule(lines[i])) continue;
            var next = Array.FindIndex(lines, i + 1, l => l.Trim().Length > 0);
            if (next < 0 || next > footer || IsOptionRow(lines[next])) continue;
            var chips = lines[next].Trim();
            if (!QuestionChips.Contains(chips[0])) return null;
            var series = chips[0] == '←' && chips[^1] == '→';
            if (!footed && !(series && IsOptionRow(lines[footer]))) return null;
            return lines[(i + 1)..(footed ? footer : footer + 1)].Where(l => !IsRule(l)).ToArray();
        }
        return null;
    }

    /// A confirmation such as "Switch model?" ends at its last choice, with no footer: numbered rows under
    /// a solid rule, the cursor on one of them. Ordinary output never ends the screen that way, since the
    /// prompt box is drawn below it.
    static (TerminalDialogDto? Dialog, bool IncompleteRedraw) FooterlessMenu(string[] lines, int footer, int cols) {
        if (LastOptionRow(lines, footer) is not { } last) return Offer(lines, footer, cols);

        var border = Array.FindLastIndex(lines, last, line => IsRule(line) && line.Trim()[0] is '─' or '━');
        if (border < 0) return (null, false);

        var region = lines[(border + 1)..(footer + 1)];

        // A chip or tab row on top is a question's, which ends with a footer or a tab row of its own.
        if (region.FirstOrDefault(l => l.Trim().Length > 0)?.Trim() is { } first && QuestionChips.Contains(first[0])) return (null, false);

        var shown = string.Join('\n', region.Select(l => l.TrimEnd())).Trim('\n');

        // A chunk can end between erasing the old cursor and drawing the new one, or the other way round. With no cursor
        // the screen does not say whether a dialog is open, so it decides nothing.
        var cursors = region.Count(l => l.TrimStart().StartsWith(Cursor));
        if (cursors == 0) return (null, true);
        if (cursors > 1) return (ScreenOnly(region, Array.FindIndex(region, IsOptionRow), shown), true);

        var (options, selected, firstRow, incomplete) = ReadOptions(region, cols, asked: false);
        if (options.Count == 0) return (ScreenOnly(region, firstRow, shown), incomplete);

        var paragraphs = Paragraphs(region[..firstRow].Select(l => l.Trim()));

        return (new TerminalDialogDto(paragraphs.FirstOrDefault() ?? "", string.Join('\n', paragraphs.Skip(1)), options, selected, shown), incomplete);
    }

    /// An offer from <see cref="OfferHeadlines"/>, its choices ending the screen. A rule between the headline
    /// and the end is the prompt box drawn below it, so the headline is output, not an open offer.
    static (TerminalDialogDto? Dialog, bool IncompleteRedraw) Offer(string[] lines, int footer, int cols) {
        var top = Array.FindLastIndex(lines, footer, l => OfferHeadlines.Any(h => l.Trim().StartsWith(h, StringComparison.Ordinal)));
        if (top < 0 || lines[(top + 1)..(footer + 1)].Any(IsRule)) return (null, false);

        var region = lines[top..(footer + 1)];
        var shown  = string.Join('\n', region.Select(l => l.TrimEnd())).Trim('\n');

        var cursors = Enumerable.Range(0, region.Length).Where(i => region[i].TrimStart().StartsWith(Cursor)).ToList();
        if (cursors.Count == 0) return (null, true);
        if (cursors.Count > 1) return (ScreenOnly(region, cursors[0], shown), true);

        var cursor = cursors[0];
        var mark   = region[cursor].IndexOf(Cursor);
        var column = mark + 1 + Indent(region[cursor][(mark + 1)..]);
        if (!region[(cursor + 1)..].All(l => l.Trim().Length > 0 && Indent(l) >= column)) return (null, false);

        var (options, selected, firstRow, incomplete) = ReadOptions(region, cols, asked: false);
        if (options.Count == 0) return (ScreenOnly(region, firstRow, shown), incomplete);

        var paragraphs = Paragraphs(region[..firstRow].Select(l => l.Trim()));

        return (new TerminalDialogDto(paragraphs[0], string.Join('\n', paragraphs.Skip(1)), options, selected, shown), incomplete);
    }

    static TerminalDialogDto ScreenOnly(string[] region, int choicesAt, string shown) {
        var above = Paragraphs(region[..choicesAt].Select(l => l.Trim()));

        return new TerminalDialogDto(above.FirstOrDefault() ?? "", string.Join('\n', above.Skip(1)), [], -1, shown);
    }

    // The last choice can wrap, so the screen may end on its continuation: rows indented past the choice's label.
    static int? LastOptionRow(string[] lines, int footer) {
        for (var i = footer; i >= 0 && lines[i].Trim().Length > 0; i--) {
            if (IsOptionRow(lines[i])) return i == footer || Enumerable.Range(i + 1, footer - i).All(r => Indent(lines[r]) > LabelColumn(lines[i])) ? i : null;
        }

        return null;
    }

    static int LabelColumn(string optionRow) {
        var text = optionRow.TrimStart();
        if (text.StartsWith(Cursor)) text = text[1..].TrimStart();

        return optionRow.Length - text.Length + text.IndexOf(". ", StringComparison.Ordinal) + 1;
    }

    static bool IsOptionRow(string line) => OptionNumber(line) is not null;

    /// The number a numbered menu row starts with, typed to choose it; null for any other line.
    internal static string? OptionNumber(string line) {
        var text = line.TrimStart();
        if (text.StartsWith(Cursor)) text = text[1..].TrimStart();
        var digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits])) digits++;
        return digits > 0 && text.AsSpan(digits).StartsWith(". ") ? text[..digits] : null;
    }

    /// The panel edge nearest the footer, unless a prompt box sits between them.
    static int? PanelTop(string[] lines, int footer) {
        for (var i = footer - 1; i >= 0; i--) {
            if (IsPromptRule(lines[i])) return null;
            if (lines[i].TrimStart().StartsWith(PanelEdge, StringComparison.Ordinal)) return i;
        }
        return null;
    }

    static bool ClosesWithEsc(string footer) =>
        footer.Split(" · ").Any(hint => hint is "Esc to cancel" or "Esc to close");

    static bool ScrolledPastFooter(string footer) =>
        footer.EndsWith(ScrollMarker, StringComparison.Ordinal)
        && !footer.AsSpan(0, footer.Length - ScrollMarker.Length).Trim().IsEmpty;

    static bool IsPromptBoxBottom(string[] lines, int rule) =>
        rule >= 2 && lines[rule - 1].TrimStart().StartsWith(Cursor) && IsPromptRule(lines[rule - 2]);

    static bool IsPromptRule(string line) => line.Length > 0 && !char.IsWhiteSpace(line[0]) && IsRule(line);

    static List<string> Paragraphs(IEnumerable<string> lines) {
        var paragraphs = new List<string>();
        var current    = new List<string>();
        foreach (var line in lines) {
            if (line.Length > 0) { current.Add(line); continue; }
            if (current.Count > 0) paragraphs.Add(string.Join(' ', current));
            current.Clear();
        }
        if (current.Count > 0) paragraphs.Add(string.Join(' ', current));
        return paragraphs;
    }

    static int Indent(string line) {
        var i = 0;
        while (i < line.Length && line[i] == ' ') i++;
        return i;
    }

    static bool IsRule(string line) {
        var trimmed = line.Trim();
        return trimmed.Length >= 8 && trimmed.All(c => c is '─' or '━' or '╌' or '┄');
    }

    static string StripNumber(string label) {
        var i = 0;
        while (i < label.Length && char.IsAsciiDigit(label[i])) i++;
        return i > 0 && i + 1 < label.Length && label[i] == '.' && label[i + 1] == ' ' ? label[(i + 2)..].TrimStart() : label;
    }

    static bool IsCheckbox(string label) =>
        label.Length > 0 && label[0] is '[' or '◯' or '◉' or '○' or '●' or '☐' or '☑' or '☒';
}
