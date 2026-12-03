using System.Reactive;
using System.Text.Json;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Inbox;

/// <summary>One inbox card. Holds no answer logic: whether an answer is taken is decided by the server, and the card
/// shows the sentence it returns.</summary>
public sealed class InboxItemViewModel : ReactiveObject {
    public const string ReplyAnswer = "reply";

    readonly Func<InboxItemViewModel, string, string?, Task<InboxAnswerOutcome>> _answer;
    // What the card was built from. The server renders a card per viewer and tracks read state outside the version, so
    // only the whole item tells whether a re-read changed it.
    readonly string _source;
    readonly DateTimeOffset _updatedAt;

    public string                         LogicalId     { get; }
    public long                           Version       { get; }
    public string                         Type          { get; }
    public bool                           IsUnread      { get; }
    public InboxTile                      Tile          { get; }
    public IReadOnlyList<InboxRun>        Headline      { get; }
    public string?                        Quote         { get; }
    public InboxSubject?                  Subject       { get; }
    public IReadOnlyList<InboxLine>       Lines         { get; }
    public IReadOnlyList<string>          Chips         { get; }
    public string?                        StatusLine    { get; }
    public IReadOnlyList<InboxButtonViewModel> Buttons  { get; }
    public string?                        ReplyLabel    { get; }
    public string When {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }
    public string?                        LinkUrl       { get; }
    public string                         LinkText      { get; }
    public bool                           LinkExternal  { get; }

    public bool HasQuote      => !string.IsNullOrWhiteSpace(Quote);
    public bool HasSubject    => Subject is not null;

    /// <summary>Whether a typed line runs past what three lines hold, so the card offers "More…".</summary>
    public bool Folds { get; }

    public bool IsExpanded {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(MoreLabel));
            this.RaisePropertyChanged(nameof(TypedMaxLines));
        }
    }

    public string MoreLabel => IsExpanded ? "Less" : "More…";

    /// <summary>Three while folded; zero, which is no limit, once opened or when the card offers no "More…", so text that wraps
    /// past three lines is never clipped with no way to open it.</summary>
    public int TypedMaxLines => Folds && !IsExpanded ? FoldLines : 0;

    const int FoldLines  = 3;
    const int FoldChars  = 180;
    const int FoldBreaks = 2;
    public bool HasChips      => Chips.Count > 0;
    public bool HasStatusLine => !string.IsNullOrWhiteSpace(StatusLine);
    public bool HasButtons    => Buttons.Count > 0;
    public bool HasReply      => ReplyLabel is not null;
    public bool HasLink       => LinkUrl is not null;
    public bool CanAnswer     => HasButtons || HasReply;

    public string? ReplyText {
        get;
        set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool IsAnswering {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public string? Note {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ReactiveCommand<Unit, Unit> MarkReadCommand  { get; }
    public ReactiveCommand<Unit, Unit> DismissCommand   { get; }
    public ReactiveCommand<Unit, Unit> SendReplyCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenLinkCommand  { get; }
    public ReactiveCommand<Unit, Unit> OpenSubjectCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleMoreCommand  { get; }
    /// <summary>Opens a link carried by one of the card's runs.</summary>
    public ReactiveCommand<string, Unit> OpenUrlCommand { get; }

    public InboxItemViewModel(NotificationItemDto dto, DateTimeOffset now, Func<string, string?> resolve,
            Func<InboxItemViewModel, Task> markRead, Func<InboxItemViewModel, Task> dismiss,
            Func<InboxItemViewModel, string, string?, Task<InboxAnswerOutcome>> answer, Action<string> open) {
        _answer      = answer;
        _source      = JsonSerializer.Serialize(dto, RemoteModelsJsonContext.Default.NotificationItemDto);
        _updatedAt   = dto.UpdatedAt;
        LogicalId    = dto.LogicalId;
        Version      = dto.Version;
        Type         = dto.Type;
        IsUnread     = dto.IsUnread;
        Tile         = dto.Type switch { "file_collision" => InboxTile.Warning, "cli_update_available" => InboxTile.Update, _ => InboxTile.Info };
        Headline     = dto.Headline is { Count: > 0 } headline ? Runs(headline, resolve) : [new InboxRun(dto.Title, InboxRunStyle.Plain, null)];
        Quote        = dto.Quote;
        Subject      = dto.Subject is { } subject ? new InboxSubject(subject.Kind, subject.Title, subject.Summary, subject.Url is { } at ? resolve(at) : null) : null;
        Lines        = (dto.Lines ?? []).Select(l => Line(l, resolve)).ToList();
        Folds        = Lines.Where(l => l.IsTyped).Any(l => {
            var text = string.Concat(l.Runs.Select(r => r.Text));
            return text.Length > FoldChars || text.Count(c => c == '\n') > FoldBreaks;
        });
        Chips        = dto.Chips;
        StatusLine   = dto.StatusLine;
        ReplyLabel   = dto.ReplyLabel;
        When         = RelativeTime.Format(dto.UpdatedAt, now);
        LinkUrl      = dto.LinkUrl is { } url ? resolve(url) : null;
        LinkText     = string.IsNullOrWhiteSpace(dto.LinkLabel) ? "Open" : dto.LinkLabel;
        LinkExternal = dto.LinkExternal;

        var canAnswer = this.WhenAnyValue(x => x.IsAnswering, busy => !busy);
        Buttons = (dto.Buttons ?? []).Select(b => new InboxButtonViewModel(b.Answer, b.Label, b.Detail, b.Style == "primary", b.Style == "danger",
            ReactiveCommand.CreateFromTask(() => AnswerAsync(b.Answer, null), canAnswer))).ToList();
        MarkReadCommand  = ReactiveCommand.CreateFromTask(() => markRead(this));
        DismissCommand   = ReactiveCommand.CreateFromTask(() => dismiss(this));
        SendReplyCommand = ReactiveCommand.CreateFromTask(() => AnswerAsync(ReplyAnswer, ReplyText),
            this.WhenAnyValue(x => x.IsAnswering, x => x.ReplyText, (busy, text) => !busy && !string.IsNullOrWhiteSpace(text)));
        OpenLinkCommand  = ReactiveCommand.Create(() => { if (LinkUrl is { } link) open(link); });
        OpenUrlCommand   = ReactiveCommand.Create<string>(open);
        OpenSubjectCommand = ReactiveCommand.Create(() => { if (Subject?.Url is { } link) open(link); });
        ToggleMoreCommand  = ReactiveCommand.Create(() => { IsExpanded = !IsExpanded; });
    }

    /// <summary>Takes over the answer sentence, the unsent reply, an answer still in flight and an opened brief from the card this
    /// one replaces.</summary>
    public void Carry(string? note, string? replyText, bool answering, bool expanded) {
        Note ??= note;
        ReplyText ??= replyText;
        if (answering) IsAnswering = true;
        if (expanded) IsExpanded = true;
    }

    /// <summary>Whether this card was built from exactly this item, so a re-read can keep it.</summary>
    public bool Renders(NotificationItemDto dto) => _source == JsonSerializer.Serialize(dto, RemoteModelsJsonContext.Default.NotificationItemDto);

    public void Retime(DateTimeOffset now) => When = RelativeTime.Format(_updatedAt, now);

    /// <summary>Ends the answer this card took over from the card it replaced.</summary>
    public void AnswerSettled() => IsAnswering = false;

    /// <summary>Shows the sentence returned for an answer sent from the card this one replaced.</summary>
    public void ShowNote(string note) => Note = note;

    async Task AnswerAsync(string answer, string? text) {
        if (IsAnswering) return;
        IsAnswering = true;
        try {
            var outcome = await _answer(this, answer, text);
            Note = outcome.Note;
            // A refused or unsent reply keeps its draft, so the person can try again without retyping it; so does one typed
            // since this reply went out.
            if (text is not null && outcome.Accepted && ReplyText == text) ReplyText = null;
        } finally {
            IsAnswering = false;
        }
    }

    static IReadOnlyList<InboxRun> Runs(IEnumerable<NotificationRunDto> runs, Func<string, string?> resolve) =>
        runs.Select(r => new InboxRun(r.Text, StyleOf(r.Style), r.Url is { } url ? resolve(url) : null)).ToList();

    // The evidence-list shape: only unlinked code runs and whitespace gaps, shown as a column so paths stay readable.
    static InboxLine Line(IReadOnlyList<NotificationRunDto> line, Func<string, string?> resolve) {
        var evidence = line.Any(r => r.Style == "code" && r.Url is null)
                    && line.All(r => r.Url is null && (r.Style == "code" || (r.Style == "plain" && string.IsNullOrWhiteSpace(r.Text))));
        return evidence
            ? new InboxLine([], line.Where(r => r.Style == "code").Select(r => r.Text).ToList())
            : new InboxLine(Runs(line, resolve), [], line.Any(r => r.Verbatim));
    }

    static InboxRunStyle StyleOf(string style) => style switch {
        "strong" => InboxRunStyle.Strong,
        "code"   => InboxRunStyle.Code,
        _        => InboxRunStyle.Plain,
    };
}
