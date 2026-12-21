using Lucide.Avalonia;
using System.ComponentModel;
using System.Reactive;
using System.Text.RegularExpressions;
using Avalonia.Collections;
using Capacitor.App.Views;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// One row of the Chat tab. Matched by DataTemplates on the concrete type.
public abstract class ChatItemViewModel : ReactiveObject {
    /// The topic this row sits inside, if any; the chat draws its rail beside the row.
    public ChatTopicItem? Topic { get; internal set; }

    /// Whether the user marked this row as where a new topic starts.
    public bool StartsTopic { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }

    /// Where a message row came from in its transcript; null for any other row, and for one built outside a feed.
    public ChatMessageKey? Key {
        get => SelectionKey is { Index: >= 0 } key ? key : null;
        init => SelectionKey = value;
    }

    // Non-bookmarkable transcript rows occupy the negative ordinals.
    internal ChatMessageKey? SelectionKey { get; init; }

    /// The bookmark marking this whole message, if the user took one.
    public ChatBookmark? Bookmark { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }

    /// The agent's reply this row is part of; null outside one, and for a reply with no text to copy.
    public AssistantReply? Reply { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }

    /// Whether this is the reply's last row, after which its time and Copy sit.
    public bool EndsReply { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }

    /// Not a transcript row: it stays below every one a read adds, and no topic folds it.
    internal virtual bool IsTail => false;
}

public sealed class UserTurnItem(string text, IReadOnlyList<UserAttachment>? attachments = null, SenderLabel? sender = null,
    ChatTimestamp? time = null, bool undelivered = false) : ChatItemViewModel {
    public const string UndeliveredNote = "Not delivered: the agent never received this message";
    public const string SendingNote = "Sending";

    public string Text { get; } = text;
    /// Recorded by the server for a queued message the agent never picked up.
    public bool IsUndelivered { get; } = undelivered;
    /// This pane's copy of a send, standing in until the transcript's echo replaces it.
    public bool IsSending { get; init; }
    internal override bool IsTail => IsSending;
    public SenderLabel Sender { get; } = sender ?? new SenderLabel(default, null);
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public IReadOnlyList<UserAttachment> Attachments { get; } = attachments ?? [];
    public bool HasAttachments => Attachments.Count > 0;
    public ChatTimestamp? Time { get; } = time;
}

public sealed class AssistantTextItem(string text, ChatTimestamp? time = null) : ChatItemViewModel {
    public string Text { get; } = text;
    public ChatTimestamp? Time { get; } = time;
    /// A message the agent is still writing, until the transcript holds it finished.
    public bool IsLive { get; init; }
    internal override bool IsTail => IsLive;
}

/// The model's reasoning, rendered as collapsible muted Markdown in the assistant column.
public sealed class AssistantThinkingItem : ChatItemViewModel, IExpandableItem {
    public const string ThinkingLabel = "Thinking";

    readonly string? _peek;
    bool _isExpanded = true;

    public AssistantThinkingItem(string text) {
        Text = text;
        _peek = PeekFirstLine(text);
        ToggleCommand = ReactiveCommand.Create(Toggle);
    }

    public string Text { get; }

    public bool IsExpanded {
        get => _isExpanded;
        private set {
            if (_isExpanded == value) return;
            _isExpanded = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HeaderLabel));
        }
    }

    public string HeaderLabel =>
        _isExpanded || string.IsNullOrEmpty(_peek) ? ThinkingLabel : $"{ThinkingLabel} · {_peek}";

    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }

    public void Toggle() => IsExpanded = !IsExpanded;

    static string? PeekFirstLine(string text) {
        foreach (var raw in text.AsSpan().EnumerateLines()) {
            var line = raw.Trim().TrimStart("#>-* ").Trim();
            // A fence marker is not a preview: ``` becomes empty, ```python becomes the language.
            if (line.IsEmpty || line.StartsWith("```")) continue;
            var cleaned = line.ToString()
                .Replace("`", "", StringComparison.Ordinal)
                .Replace("**", "", StringComparison.Ordinal)
                .Trim();
            if (cleaned.Length == 0) continue;
            return TextElision.End(cleaned, 56);
        }
        return null;
    }
}

/// System-attributed text — a finished background task, a reconnect note, another agent's message
/// — never the user's speech.
public sealed partial class SystemNoteItem : ChatItemViewModel, IExpandableItem {
    public const string NoteLabel = "Note";
    public const string AgentReportLabel = "Subagent report";
    public const string AgentMessageLabel = "Agent message";
    public const string CompactSummaryLabel = "Conversation compacted";
    public const string TaskNotificationLabel = "Background task";
    public const string InterruptedLabel = "Interrupted";

    const int PeekLength = 80;

    readonly string? _peek;
    readonly LucideIconKind? _icon;
    bool _isExpanded;

    public SystemNoteItem(string text, string label = NoteLabel, LucideIconKind? icon = null) {
        Text = text;
        Label = label;
        _icon = icon;
        // A compaction summary restates the whole conversation above it, and a subagent's report
        // can run to pages, so both start folded.
        if (label is AgentReportLabel or TaskNotificationLabel) {
            // Even a note of one line folds under it, so its header carries the line rather than a
            // bare label over a body, while the body keeps what the header can't: a line too long
            // for it, a link, markdown the peek strips.
            var lead = LeadLine(text);
            IsCollapsible = lead is not null;
            if (IsCollapsible) _peek = TextElision.End(lead!.Value.Clean, PeekLength);
        } else {
            IsCollapsible = label == CompactSummaryLabel;
        }
        _isExpanded = !IsCollapsible;
        ToggleCommand = ReactiveCommand.Create(Toggle);
    }

    public string Text { get; }
    public string Label { get; }

    /// A note that is only its label, such as an interrupt, has no body to show.
    public bool ShowsBody => _isExpanded && !string.IsNullOrWhiteSpace(Text);

    public string HeaderLabel => _isExpanded || string.IsNullOrEmpty(_peek) ? Label : $"{Label} · {_peek}";
    public LucideIconKind IconKind => _icon ?? ToolCategoryIcons.ForFixedLabel(Label) ?? ToolCategoryIcons.NoteIcon;
    public bool IsCollapsible { get; }

    public bool IsExpanded {
        get => _isExpanded;
        private set {
            if (_isExpanded == value) return;
            _isExpanded = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(ShowsBody));
            this.RaisePropertyChanged(nameof(ToggleAccessibleName));
            this.RaisePropertyChanged(nameof(HeaderLabel));
        }
    }

    public string ToggleAccessibleName => $"{(IsExpanded ? "Collapse" : "Expand")} {HeaderLabel}";

    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }

    public void Toggle() {
        if (IsCollapsible) IsExpanded = !IsExpanded;
    }

    static (bool HasMore, string Clean)? LeadLine(string text) {
        string? clean = null;
        foreach (var raw in text.AsSpan().EnumerateLines()) {
            if (Content(raw.Trim()) is not { } words) continue;
            if (clean is not null) return (true, clean);
            clean = words;
        }
        return clean is null ? null : (false, clean);
    }

    static string? Content(ReadOnlySpan<char> line) {
        if (line.StartsWith("```") || line.StartsWith("~~~")) return null;
        var unquoted = QuoteMarker().Replace(line.ToString(), "");
        if (Rule().IsMatch(unquoted)) return null;
        var stripped = WithoutEmphasis(LeadMarker().Replace(unquoted, "")).Trim();
        return stripped.Length > 0 ? stripped : null;
    }

    // Only a paired marker is emphasis; a lone "**" is the note's own text. Code spans are masked
    // first so a pair can wrap one ("**Run `__init__`**") without reaching inside it.
    static string WithoutEmphasis(string text) {
        // A code span stands in as mark-index-mark, with a mark the text does not contain, so a
        // span's contents never meet the emphasis patterns and nothing in the text reads as one.
        var mark = '\uE000';
        while (text.Contains(mark)) mark++;
        var spans = new List<string>();
        var masked = new System.Text.StringBuilder();
        var i = 0;
        while (i < text.Length) {
            if (text[i] != '`') { masked.Append(text[i++]); continue; }
            var run = 1;
            while (i + run < text.Length && text[i + run] == '`') run++;
            var close = ClosingRun(text, i + run, run);
            if (close < 0) { masked.Append('`', run); i += run; continue; }
            masked.Append(mark).Append(spans.Count).Append(mark);
            spans.Add(text[(i + run)..close]);
            i = close + run;
        }
        var parts = WholeLineEmphasis().Replace(StripStrong(masked.ToString()), "$2").Split(mark);
        for (var p = 1; p < parts.Length; p += 2)
            parts[p] = spans[int.Parse(parts[p], System.Globalization.CultureInfo.InvariantCulture)];
        return string.Concat(parts);
    }

    static string StripStrong(string text) => PairedUnderscores().Replace(PairedStars().Replace(text, "$1"), "$1");

    [GeneratedRegex(@"\*\*(?=\S)(.+?)(?<=\S)\*\*")]
    private static partial Regex PairedStars();

    // Underscores never embolden inside a word, so "user__id__" stays an identifier.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])__(?=\S)(.+?)(?<=\S)__(?![\p{L}\p{N}])")]
    private static partial Regex PairedUnderscores();

    [GeneratedRegex(@"^([*_])(?=\S)(.+?)(?<=\S)\1$")]
    private static partial Regex WholeLineEmphasis();

    static int ClosingRun(string text, int from, int length) {
        var i = from;
        while (i < text.Length) {
            if (text[i] != '`') { i++; continue; }
            var run = 1;
            while (i + run < text.Length && text[i + run] == '`') run++;
            if (run == length) return i;
            i += run;
        }
        return -1;
    }

    [GeneratedRegex(@"^([-*_])(\s*\1){2,}\s*$")]
    private static partial Regex Rule();

    [GeneratedRegex(@"^(\s*>)*\s*")]
    private static partial Regex QuoteMarker();

    // A heading or list marker counts only when whitespace follows: "-10%" and "#123" are the note's own words.
    // A rule is checked before this strips, or "- - -" would read as two bullets and a dash.
    [GeneratedRegex(@"^(#{1,6}\s+|[-*+]\s+)*")]
    private static partial Regex LeadMarker();
}

/// A bang command the user ran, and the output record that follows it. The output arrives later,
/// so it is filled in on the same item.
public sealed class ShellCommandItem : ChatItemViewModel {
    public ShellCommandItem(string command, SenderLabel? sender = null) {
        Command = command;
        Sender = sender ?? new SenderLabel(default, null);
    }

    public string Command { get; }
    public SenderLabel Sender { get; }
    public bool HasCommand => Command.Length > 0;

    string? _output;
    public string? Output {
        get => _output;
        internal set {
            if (_output == value) return;
            _output = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasOutput));
        }
    }

    public bool HasOutput => !string.IsNullOrEmpty(_output);
}

public enum ToolOutcome { Running, Done, Error }

public sealed class ToolCallItem(string name, string detail, ToolCategory category, string? label = null,
        ToolCardKind cardKind = ToolCardKind.None, string? inputJson = null, string? chip = null, bool detailIsPath = false) : ChatItemViewModel {
    public string Name { get; } = name;
    /// Lone-call header when the category word ("Tool") would hide which server this is.
    public string? Chip { get; } = chip;
    public string Detail { get; } = detail;
    public ToolCategory Category { get; } = category;
    /// The verb phrase a row opens with; null for a question, whose row is the detail alone, and
    /// for a tool nothing names.
    public string? Label { get; } = label;
    public bool HasLabel => !string.IsNullOrEmpty(Label);
    public ToolCardKind CardKind { get; } = cardKind;
    /// Kept for the card built when the result arrives and for the opened row.
    internal string? InputJson { get; } = inputJson;

    /// What the row shows: detail when present, otherwise the tool name.
    public string LineText => string.IsNullOrEmpty(Detail) ? Name : Detail;

    /// True when the transcript carried a useful detail (brighter paint than a bare name).
    public bool HasDetail => !string.IsNullOrEmpty(Detail);

    /// A question's detail is the question itself — prose, read whole and wrapped. Every other
    /// detail is a command or a path, which the row keeps to one line and elides.
    public bool DetailIsProse => Category == ToolCategory.Question;
    public bool DetailIsPath { get; } = detailIsPath;

    Action<string>? _openFile;

    /// The file the detail names, set only where it lives on this machine.
    public string? FilePath { get; private set; }
    public bool CanOpenFile => _openFile is not null;

    /// The warning strip is up: nothing opens until it is confirmed.
    public bool IsConfirmingOpen {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool FileMissing {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public void EnableOpenFile(string path, Action<string> open) {
        FilePath = path;
        _openFile = open;
        this.RaisePropertyChanged(nameof(FilePath));
        this.RaisePropertyChanged(nameof(CanOpenFile));
    }

    public void RequestOpenFile() {
        if (FilePath is not { } path) return;
        FileMissing = !File.Exists(path) && !Directory.Exists(path);
        IsConfirmingOpen = true;
    }

    public void CancelOpenFile() => IsConfirmingOpen = false;

    /// The existence check repeats here: the file can go between the warning and the confirm.
    public void ConfirmOpenFile() {
        IsConfirmingOpen = false;
        if (FilePath is not { } path || _openFile is not { } open) return;
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        open(path);
    }

    ToolCard? _card;
    public ToolCard? Card {
        get => _card;
        private set {
            if (ReferenceEquals(_card, value)) return;
            _card = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasCard));
            this.RaisePropertyChanged(nameof(CanOpenCard));
        }
    }
    public bool HasCard => _card is not null;
    public bool CanOpenCard => OpenCardCommand is not null;
    public ReactiveCommand<Unit, Unit>? OpenCardCommand { get; private set; }

    /// Set before Outcome so a group sees the card the moment the call settles.
    public void SetCard(ToolCard card, Action? open) {
        OpenCardCommand = open is null ? null : ReactiveCommand.Create(open);
        this.RaisePropertyChanged(nameof(OpenCardCommand));
        Card = card;
    }

    ToolOutcome _outcome;
    /// Flipped in place when the matching tool_result arrives; a result is terminal.
    public ToolOutcome Outcome {
        get => _outcome;
        set {
            if (_outcome == value) return;
            _outcome = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IsError));
            this.RaisePropertyChanged(nameof(IsSettled));
            this.RaisePropertyChanged(nameof(IsRunning));
            this.RaisePropertyChanged(nameof(IsOutcomeUnknown));
            InvalidateInspection();
        }
    }

    string? _result;
    /// The result text as the transcript carried it; set before Outcome.
    public string? Result {
        get => _result;
        internal set {
            if (_result == value) return;
            _result = value;
            this.RaisePropertyChanged();
            InvalidateInspection();
        }
    }

    bool _isAwaitingPermission;
    /// Owned by the permission cache, not the transcript: the two arrive in either order.
    public bool IsAwaitingPermission {
        get => _isAwaitingPermission && !_sessionOver;
        set {
            if (_isAwaitingPermission == value) return;
            _isAwaitingPermission = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(IsRunning));
            InvalidateInspection();
        }
    }

    bool _sessionOver;
    /// The session's end changes presentation, not the recorded outcome. An absent result
    /// stays pending so a late transcript result can still settle this same row.
    internal bool SessionOver {
        get => _sessionOver;
        set {
            if (_sessionOver == value) return;
            _sessionOver = value;
            this.RaisePropertyChanged(nameof(IsRunning));
            this.RaisePropertyChanged(nameof(IsAwaitingPermission));
            this.RaisePropertyChanged(nameof(IsOutcomeUnknown));
            InvalidateInspection();
        }
    }

    bool _isExpanded;
    /// Kept on the item so a recycled row container comes back open or closed as the reader left it.
    public bool IsExpanded {
        get => _isExpanded;
        private set {
            if (_isExpanded == value) return;
            _isExpanded = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(ToggleAccessibleName));
            InvalidateInspection();
        }
    }

    ReactiveCommand<Unit, Unit>? _toggleCommand;
    /// Created on first bind: a long chat holds thousands of rows and most are never opened.
    public ReactiveCommand<Unit, Unit> ToggleCommand => _toggleCommand ??= ReactiveCommand.Create(Toggle);

    public void Toggle() => IsExpanded = !IsExpanded;

    public string ToggleAccessibleName =>
        $"{(IsExpanded ? "Hide details" : "Show details")}: {string.Join(" ", new[] { Label, LineText }.Where(s => !string.IsNullOrEmpty(s)))}";

    ToolInspection? _inspection;
    /// Built only while the row is open, from what the item holds at that moment.
    public ToolInspection? Inspection =>
        _isExpanded ? _inspection ??= ToolInspection.Build(Name, InputJson, _result, _outcome, IsAwaitingPermission, _sessionOver) : null;

    void InvalidateInspection() {
        if (!_isExpanded && _inspection is null) return;
        _inspection = null;
        this.RaisePropertyChanged(nameof(Inspection));
    }

    public bool IsSettled => _outcome != ToolOutcome.Running;
    public bool IsError => _outcome == ToolOutcome.Error;
    public bool IsOutcomeUnknown => _sessionOver && !IsSettled;
    /// True while the call is in flight and not waiting on a permission prompt — drives the
    /// pulsing status pill so a live row is never blank.
    public bool IsRunning => _outcome == ToolOutcome.Running && !_isAwaitingPermission && !_sessionOver;

    public string? PreviewPath {
        get;
        set {
            if (field == value) return;
            field = value;
            this.RaisePropertyChanged();
            this.RaisePropertyChanged(nameof(HasPreview));
        }
    }
    public bool HasPreview => !string.IsNullOrEmpty(PreviewPath);

}

/// A run of consecutive tool calls. Settled calls fold into Summary when there are two or more
/// calls in the group; a lone call stays a single row with no "Ran a command" chrome.
/// VisibleCalls is the one list the view binds, swapped on toggle so a folded multi-call group
/// holds no containers for its settled rows.
public sealed class ToolGroupItem : ChatItemViewModel, IExpandableItem {
    readonly AvaloniaList<ToolCallItem> _calls = new();
    readonly AvaloniaList<ToolCallItem> _live = new();
    /// What a folded group shows: the live calls and every card, in call order.
    readonly AvaloniaList<ToolCallItem> _folded = new();

    public IAvaloniaReadOnlyList<ToolCallItem> Calls => _calls;
    public IAvaloniaReadOnlyList<ToolCallItem> LiveCalls => _live;
    public IAvaloniaReadOnlyList<ToolCallItem> VisibleCalls =>
        _calls.Count <= 1 || _isExpanded ? _calls : _folded;

    /// False when a multi-call group is folded and every call has settled — the list would
    /// otherwise still occupy a StackPanel slot under the summary.
    public bool HasVisibleCalls => VisibleCalls.Count > 0;

    bool _isExpanded;
    public bool IsExpanded {
        get => _isExpanded;
        private set {
            if (_isExpanded == value) return;
            _isExpanded = value;
            this.RaisePropertyChanged();
            NotifyVisible();
        }
    }

    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }

    public string Summary { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    bool _hasSummary;
    public bool HasSummary { get => _hasSummary; private set => this.RaiseAndSetIfChanged(ref _hasSummary, value); }

    /// Summary chrome only when folding would hide something — a single call is the row itself.
    public bool ShowsSummaryHeader => _hasSummary && _calls.Count > 1;

    /// A plain header for a group the summary cannot name: a lone call, or calls none of which has
    /// settled. Neutral wording, since an unsettled call may be waiting on permission or never resolve.
    public bool ShowsKindChip => _calls.Count == 1 || (_calls.Count > 1 && !_hasSummary);

    public string KindChip => _calls.Count switch {
        1 => _calls[0].Chip ?? ToolSummary.ChipLabel(_calls[0].Category),
        > 1 when !_hasSummary => $"{_calls.Count} tool calls",
        _ => "",
    };

    public LucideIconKind? HeaderIconKind {
        get {
            if (_calls.Count == 0) return null;
            if (_calls.Count == 1) return ToolCategoryIcons.ForCategory(_calls[0].Category);
            // Match the categories named by Summary; live rows are shown separately.
            var named = _hasSummary ? _calls.Where(c => c.IsSettled).ToList() : _calls.ToList();
            var category = named.Any(c => c.Category != named[0].Category) ? ToolCategory.Other : named[0].Category;
            return ToolCategoryIcons.ForCategory(category);
        }
    }

    bool _hasFailure;
    public bool HasFailure { get => _hasFailure; private set => this.RaiseAndSetIfChanged(ref _hasFailure, value); }

    /// A live card answering this group sits in the next row; the view drops the paragraph gap
    /// so the two read as one block.
    public bool PacksWithCard {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// While a question prompt is open, the centered card owns the turn — hide this system bubble.
    public bool SuppressedForPendingQuestion {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ToolGroupItem() {
        ToggleCommand = ReactiveCommand.Create(Toggle);
    }

    public void Toggle() => IsExpanded = !IsExpanded;

    public void Add(ToolCallItem call) {
        _calls.Add(call);
        RefreshLoneChrome();
        this.RaisePropertyChanged(nameof(ShowsSummaryHeader));
        call.PropertyChanged += OnCallChanged;
        if (call.IsSettled) {
            if (call.HasCard) _folded.Add(call);
            Recompute();
            return;
        }
        _live.Add(call);
        _folded.Add(call);
        // After the add: a folded group's VisibleCalls is _folded, and HasVisibleCalls read before
        // the add would publish false for the call's whole run.
        NotifyVisible();
    }

    void RefreshLoneChrome() {
        this.RaisePropertyChanged(nameof(ShowsKindChip));
        this.RaisePropertyChanged(nameof(KindChip));
        this.RaisePropertyChanged(nameof(HeaderIconKind));
    }

    void OnCallChanged(object? sender, PropertyChangedEventArgs e) {
        if (sender is not ToolCallItem call) return;
        if (e.PropertyName == nameof(ToolCallItem.Card)) {
            if (call.HasCard && !_folded.Contains(call)) InsertInCallOrder(_folded, call);
            NotifyVisible();
            return;
        }
        if (e.PropertyName != nameof(ToolCallItem.Outcome) || !call.IsSettled) return;
        _live.Remove(call);
        if (!call.HasCard) _folded.Remove(call);
        Recompute();
    }

    void InsertInCallOrder(AvaloniaList<ToolCallItem> list, ToolCallItem call) {
        var index = _calls.IndexOf(call);
        var at = 0;
        while (at < list.Count && _calls.IndexOf(list[at]) < index) at++;
        list.Insert(at, call);
    }

    void Recompute() {
        var settled = _calls.Where(c => c.IsSettled).ToList();
        Summary = ToolSummary.Describe(settled.Select(c => c.Category));
        var failed = settled.Any(c => c.IsError);
        // Rising edge only: the reader can still collapse after this opens the error pills.
        if (failed && !_hasFailure) IsExpanded = true;
        HasFailure = failed;
        HasSummary = settled.Count > 0;
        this.RaisePropertyChanged(nameof(ShowsSummaryHeader));
        RefreshLoneChrome();
        NotifyVisible();
    }

    void NotifyVisible() {
        this.RaisePropertyChanged(nameof(VisibleCalls));
        this.RaisePropertyChanged(nameof(HasVisibleCalls));
    }
}

/// A live prompt card sitting in the transcript list so it virtualizes with the thread.
public sealed class PendingCardItem(PendingCardViewModel card, bool packsWithPrevious = false) : ChatItemViewModel {
    public PendingCardViewModel Card { get; } = card;
    public bool PacksWithPrevious { get; } = packsWithPrevious;
    internal override bool IsTail => true;
}
