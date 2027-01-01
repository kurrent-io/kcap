using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Collections;
using Avalonia.Threading;
using Capacitor.App.ProgressiveDisclosure;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.Composer;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;
using DynamicData;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

public enum ChatTabPhase { Waiting, Reading, Missing, Unavailable, Failed }

/// The Chat tab: the session's transcript, drained from a feed into chat rows, plus the composer
/// that sends through whatever channel the session offers. Ctor-scoped; TeardownAsync is the one exit.
///
/// Feed identity is part of the read generation: a distinct feed key clears the rows and installs a
/// fresh feed in one UI-thread step, and any read still in flight for the old source completes
/// under a stale generation and is discarded.
public sealed class ChatTabViewModel : ReactiveObject, IComposer {
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    /// How long a send may go unechoed while the agent is not working before Enter is pressed once
    /// more, and again before the row says the agent has not picked it up. Outlasts the echo of a
    /// prompt the agent took; running over costs only an Enter in an empty composer.
    internal static readonly TimeSpan PickupWait = TimeSpan.FromSeconds(5);
    /// First retry gap after a failed withdraw; each further one doubles it.
    internal static readonly TimeSpan WithdrawRetryDelay = TimeSpan.FromSeconds(2);
    // Answering a card closes its dialog a status snapshot before the screen says so; a dialog
    // still there past this is one the hook left for the terminal.
    internal static readonly TimeSpan CoveredDialogGrace = TimeSpan.FromSeconds(2);
    internal const int MaxWithdrawRetries = 3;

    readonly ChatInput _input;
    readonly IAttachmentUploader _uploader;
    readonly PromptImageFiles _promptImages;
    readonly Func<string, IChatTranscriptFeed>? _openFeed;
    readonly string? _unavailableNote;
    readonly string? _missingNote;
    /// The last read's refusal, cleared by the next read that is not one. It stands in for the
    /// rows while there are none and sits under them otherwise.
    string? _failureNote;
    readonly IUrlOpener _opener;
    readonly TimeProvider _time;
    readonly IPermissionService _permissions;
    readonly SessionRuns _runs;
    readonly PlanActivity? _planActivity;
    readonly PendingWakeUps? _wakeUps;
    readonly WakeUpActivity _wakeUpActivity = new();
    readonly AgentTaskActivity _agentTaskActivity = new();
    SessionWakeUps? _shownWakeUps;
    string? _wakeUpFact;
    readonly Action<ToolCard>? _openCard;
    readonly MessageSenderLookup? _senders;
    readonly CompositeDisposable _disposables = new();
    readonly CancellationTokenSource _lifetime = new();
    // Read once: the source is disposed at teardown, and a retry waking after that still needs a
    // token it can ask without an ObjectDisposedException.
    readonly CancellationToken _lifetimeToken;
    readonly AvaloniaList<ChatItemViewModel> _items = new();
    ChatFindViewModel? _find;
    readonly ChatFindMemory? _findMemory;
    readonly DesktopUsage _usage;
    readonly AvaloniaList<QueuedChatMessage> _queuedMessages = new();
    // Keep retired sends eligible for late echoes without letting them consume a later send's receipt.
    readonly List<(QueuedChatMessage Old, QueuedChatMessage Replacement)> _superseded = new();
    // Rows retired as already taken by the agent. They are never listed or resent, but their transcript line still has
    // to be told from a harness block it resembles.
    readonly List<QueuedChatMessage> _takenUnechoed = new();
    int _nextSendOrder;
    /// The send the channel has not answered yet. It is tracked like a queued message but kept out
    /// of the strip: the composer still holds its text, and one prompt must not show in both.
    QueuedChatMessage? _sending;
    QueuedChatMessage? _lastSent;
    bool _sendCommandExecuting;
    // Row sends bypass SendCommand, so its IsExecuting cannot gate concurrent composer sends.
    readonly BehaviorSubject<bool> _queuedSendBusy = new(false);

    IEnumerable<QueuedChatMessage> Tracked => _sending is { } sending ? _queuedMessages.Append(sending) : _queuedMessages;
    readonly Dictionary<string, ToolCallItem> _pendingTools = new(StringComparer.Ordinal);
    // Every tool id with a result, not only the running ones: a replayed request can arrive after
    // the transcript's initial load, and then only this set can tell that its tool is done.
    readonly HashSet<string> _settledTools = new(StringComparer.Ordinal);
    // AskUserQuestion's permission hook carries no tool-use id, so a finished ask is recognized
    // by question text. The latest overlapping ask is the one a card belongs to.
    readonly List<AskedQuestion> _questionAsks = [];
    /// Results whose call lies before the oldest line a remote feed has delivered; an older page settles them.
    readonly Dictionary<string, AcpEventEnvelope> _orphanResults = new(StringComparer.Ordinal);
    readonly HashSet<string> _withdrawing = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _withdrawFailures = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, byte> _loggedFailures = new(StringComparer.Ordinal);
    readonly Dictionary<string, PendingPermissionRequest> _requests = new(StringComparer.Ordinal);
    readonly HashSet<ToolCallItem> _marked = new(ReferenceEqualityComparer.Instance);
    ToolGroupItem? _openGroup;
    /// The bang command waiting for the output record that follows it.
    ShellCommandItem? _openShell;
    /// The message the agent is writing and the row showing it, below every transcript row until the
    /// transcript holds that message finished.
    LiveReply? _liveReply;
    AssistantTextItem? _liveRow;
    readonly HashSet<string> _finishedReplies = new(StringComparer.Ordinal);
    LiveReply? _arrivedLiveReply;
    int _liveReplyPosted;

    /// The feed and its generation travel together so a switched-out read cannot be tagged as current.
    sealed class FeedLease : IDisposable {
        public IChatTranscriptFeed Feed { get; }
        public int Generation { get; }
        public int Pending = 1;
        public int WakePosted;
        readonly Action _changed;

        public FeedLease(IChatTranscriptFeed feed, int generation, Action<FeedLease> changed) {
            Feed = feed;
            Generation = generation;
            _changed = () => changed(this);
            if (feed is RemoteTranscriptFeed remote) remote.Changed += _changed;
        }

        public void Dispose() {
            if (Feed is RemoteTranscriptFeed remote) remote.Changed -= _changed;
            Feed.Dispose();
        }
    }

    int _generation;
    int _inputGeneration;
    int _baselineVersion;
    int _readInFlight;
    /// An older page taken from the feed that has not gone above the rows shown yet.
    bool _preparingOlder;
    string? _feedKey;
    bool _feedReleased;
    long _feedLines;
    /// The session the listed foreign rows belong to.
    string? _queueKey;
    // Dispatch ids are unique across sessions, and a snapshot can arrive late, so a discarded id
    // stays retired for the life of the pane.
    readonly HashSet<Guid> _discardedDispatches = [];
    sealed record ReceiptCandidates(string? QueueKey, QueuedChatMessage[] Attempts);
    readonly Dictionary<SenderLabel, ReceiptCandidates> _observedReceipts = [];
    readonly Dictionary<Guid, ReceiptCandidates> _unboundReceipts = [];
    const string DiscardFailedNotice = "Could not discard this attempt. Try again.";
    internal const string DiscardHeldNotice = "The session already has this message, so it can no longer be discarded.";
    bool _discardBusy;
    string? _root;

    volatile FeedLease? _lease;
    ITimer? _timer;
    bool _ticking;
    bool _writerDone;
    /// Bumped when the transcript's writer is done or the feed switches: a polled feed is read on
    /// until a read started after the bump lands, so the last lines written still arrive.
    int _settleEpoch;
    int _settledEpoch;
    volatile Task? _pendingRead;
    readonly BehaviorSubject<string?> _rootSubject = new(null);

    long? CurrentOffset => _lease?.Feed.CurrentOffset;

    public IAvaloniaReadOnlyList<ChatItemViewModel> Items => _items;

    internal event Action? NavigatorHistoryChanged;
    internal bool CanNavigateTranscript => CanUseTranscript;
    internal bool HasEarlierTurns => _lease?.Feed is RemoteTranscriptFeed { HasOlder: true };
    internal bool IsLoadingEarlierTurns => _lease?.Feed is RemoteTranscriptFeed { IsLoadingOlder: true };

    long _unloadedEvents;
    /// Events before the oldest row shown that the reader can still page in. It changes with the rows
    /// that take their place, so the transcript can hold their space without its range jumping.
    public long UnloadedEvents {
        get => _unloadedEvents;
        private set {
            if (_unloadedEvents == value) return;
            this.RaisePropertyChanging();
            Volatile.Write(ref _unloadedEvents, value);
            this.RaisePropertyChanged();
        }
    }

    ChatSelection? _selection;
    object? _selectionFeed;
    int _selectionAccess;
    bool _hasSelectionFeed;
    /// Text loaded under another account, or before a refusal, is neither copied nor navigated.
    bool CanUseTranscript => _hasSelectionFeed && !_feedReleased && _lease is { } lease && (lease.Feed switch {
        RemoteTranscriptFeed remote => remote.CanCopy(_selectionAccess) && remote.HasCurrentReadingAccount,
        RemoteSubagentFeed child => child.CanCopy(_selectionAccess),
        _ => true,
    });

    internal ChatSelection Selection => _selection ??= new(_items, () => CanUseTranscript ? _selectionFeed ??= new() : null);

    internal ChatReadingPositions? ReadingPositions { get; }
    internal string? ReadingFeedKey => _feedKey == _queueKey ? _feedKey : null;
    internal string? ReadingSourceStamp { get; private set; }
    internal bool ReadingPositionIsInvalid => _readingInvalidated;
    internal bool ReadingFeedReady => _readingFeedReady && CanUseTranscript;
    bool IsRemoteReadingFeed => _origin == AgentOrigin.Remote;
    internal event Action? ReadingFeedChanging;
    internal event Action? ReadingRowsReady;
    internal event Action? ReadingPositionInvalidated;
    bool _readingFeedReady;
    bool _readingInvalidated;
    string? _readingFeedSubject;

    internal bool AllowsReadingSubject(string subject, bool admit = false) {
        if (!IsRemoteReadingFeed) return true;
        if (admit) _readingFeedSubject ??= subject;
        return _readingFeedSubject is null || _readingFeedSubject == subject;
    }

    internal string ReadingScope(string subject, string feed) =>
        ReadingPositions!.Key(subject, _origin, _origin == AgentOrigin.Local ? _agentId : feed, feed);

    void ResetSelectionFeed(bool seeded = false, int? access = null) {
        _hasSelectionFeed = seeded;
        _selectionFeed = null;
        _selectionAccess = access ?? -1;
        _selection?.Clear();
        NavigatorHistoryChanged?.Invoke();
    }

    public ChatTopics Topics { get; }
    public ChatBookmarks Bookmarks { get; }

    /// Whether the user can make topics and bookmarks here: only where they are kept, which a chat
    /// given no <see cref="ChatMarks"/> is not.
    public bool ShowsMarks { get; }

    ChatSendMode _sendMode;
    /// Whether Send also starts or ends a topic; back to a plain send once a message goes out.
    public ChatSendMode SendMode {
        get => _sendMode;
        set {
            this.RaiseAndSetIfChanged(ref _sendMode, value);
            this.RaisePropertyChanged(nameof(SendLabel));
        }
    }

    public string SendLabel => _sendMode switch {
        ChatSendMode.NewTopic => "New topic",
        ChatSendMode.EndTopic => "End topic",
        _ => "Send",
    };

    public ChatFindViewModel Find => _find ??= CreateFind();

    ChatFindViewModel CreateFind() {
        var find = new ChatFindViewModel(_items, state => _findMemory?.Set(_origin, _agentId, state), _usage);
        if (_findMemory?.Get(_origin, _agentId) is { } state) find.Restore(state);
        return find;
    }
    // Both views follow _queuedMessages, which alone tracks a message until its echo: a settled one still has to be
    // matched to its transcript row.
    readonly AvaloniaList<QueuedChatMessage> _waiting = new();
    readonly AvaloniaList<QueuedChatMessage> _deliveryNotices = new();
    /// What still waits for the agent.
    public IAvaloniaReadOnlyList<QueuedChatMessage> QueuedMessages => _waiting;
    public bool HasQueuedMessages => _waiting.Count > 0;
    // A send an idle agent takes at once shows as its turn at the end of the chat, until the echo replaces it. One
    // that turns out to wait, or whose echo can no longer be told from history, goes to the banner instead.
    readonly Dictionary<QueuedChatMessage, UserTurnItem> _sendingTurns = new(ReferenceEqualityComparer.Instance);

    bool ShowsInChat(QueuedChatMessage queued) => !_ended
        && queued is { SentIdle: true, IsForeign: false, Acknowledged: false, IsUnconfirmed: false, IsNotPickedUp: false, IsServerHeld: false, DeliveryState: null };

    void SyncSendingTurns() {
        foreach (var (queued, row) in _sendingTurns.ToList()) {
            if (ShowsInChat(queued) && _queuedMessages.Contains(queued)) continue;
            _sendingTurns.Remove(queued);
            _items.Remove(row);
        }
        foreach (var queued in _queuedMessages.Where(q => ShowsInChat(q) && !_sendingTurns.ContainsKey(q)).ToList()) {
            var row = new UserTurnItem(queued.Text, [.. queued.Files.Select(static f => new UserAttachment(f.FileName, null))]) { IsSending = true };
            _sendingTurns.Add(queued, row);
            var at = _items.Count;
            while (at > 0 && _items[at - 1] is PendingCardItem) at--;
            _items.Insert(at, row);
        }
    }
    /// Messages to an attached agent the server has settled, delivered or not, which wait for nothing.
    public IAvaloniaReadOnlyList<QueuedChatMessage> DeliveryNotices => _deliveryNotices;
    public bool HasDeliveryNotices => _deliveryNotices.Count > 0;
    /// Unmatched server entries have no proven client identity.
    public string QueueSummary {
        get {
            var foreign     = _waiting.Count(q => q.ShowsForeignUnconfirmed);
            var unconfirmed = _waiting.Count(q => q.ShowsUnconfirmed);
            (int Count, string Word)[] segments =
                [(_waiting.Count - unconfirmed - foreign, "queued"), (unconfirmed + foreign, "unconfirmed")];

            return string.Join(" · ", segments.Where(s => s.Count > 0)
                .Select((s, i) => i == 0 ? $"{MessageCount(s.Count)} {s.Word}" : $"{s.Count} {s.Word}"));
        }
    }

    void SyncQueueViews() {
        Mirror(_waiting, [.. _queuedMessages.Where(q => !q.IsSettled && !ShowsInChat(q))]);
        Mirror(_deliveryNotices, [.. _queuedMessages.Where(q => q.IsSettled)]);
        SyncSendingTurns();
        this.RaisePropertyChanged(nameof(HasQueuedMessages));
        this.RaisePropertyChanged(nameof(HasDeliveryNotices));
        this.RaisePropertyChanged(nameof(QueueSummary));
        this.RaisePropertyChanged(nameof(ShowsComposerBand));
    }

    /// Moves rows rather than rebuilding the view, so a bound row keeps its container.
    static void Mirror(AvaloniaList<QueuedChatMessage> view, List<QueuedChatMessage> desired) {
        for (var i = view.Count - 1; i >= 0; i--)
            if (!desired.Contains(view[i])) view.RemoveAt(i);
        for (var i = 0; i < desired.Count; i++) {
            if (i < view.Count && ReferenceEquals(view[i], desired[i])) continue;
            var at = view.IndexOf(desired[i]);
            if (at >= 0) view.Move(at, i);
            else view.Insert(i, desired[i]);
        }
    }

    /// A foreign MCP call: the usual detail keys first, then whatever string it was given.
    (string Text, bool IsPath) FirstOrAny(string? inputJson, ToolCategory category) {
        var known = ToolDetail.ForRow(inputJson, _root, category);
        return known.Text.Length > 0 ? known : (ToolDetail.FirstString(inputJson), false);
    }

    Action? CardOpener(ToolCard card) {
        if (card.Url is null && card.DocumentPath is null) return null;
        if (_openCard is { } open) return () => open(card);
        if (card.Url is { } url) return () => LinkPolicy.Open(_opener, url);
        return null;
    }

    static string MessageCount(int count) => $"{count} message{(count == 1 ? "" : "s")}";

    void RefreshQueue() {
        RefreshQueuedSend();
        SyncQueueViews();
    }

    /// A foreground run is the turn's own Task row in the transcript, so the band lists only what
    /// was sent to the background.
    IEnumerable<RunRow> BackgroundRows => _runs.Running.Where(static r => r.IsBackground);

    public BackgroundTasksViewModel Tasks { get; } = new();

    /// The session's pending wake-ups above the composer; empty when the tab was given no store.
    public WakeUpsBannerViewModel WakeUps { get; }
    public AgentTaskCardViewModel AgentTasks { get; } = new();

    void RefreshRuns() {
        Tasks.Refresh(BackgroundRows);
        RefreshAgentStatus();
    }

    public PendingCardsViewModel Cards { get; }

    /// The messages held for the agent's owner; null where the agent cannot hold any.
    public HeldMessagesViewModel? Held { get; }

    readonly ObservableAsPropertyHelper<string?> _controlNote;
    /// Input guidance, with turn-control limitations only while the agent is working.
    public string? ControlNote => _controlNote.Value;
    public ReadOnlyObservableCollection<PendingCardViewModel> PendingCards => Cards.PendingCards;

    readonly ObservableAsPropertyHelper<bool> _hasPendingCards;
    public bool HasPendingCards => _hasPendingCards.Value;

    /// Stays true once a graded reply is seen, so trimming early rows never hides the controls that grade it.
    /// A switch to another session's feed clears it, and that feed's replay raises it again if it grades.
    public bool HasProgressiveDisclosureMarks {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Whether the current feed has delivered its first Reset. A remote send made before it has no
    /// baseline, and its echo can land inside the history that Reset replays, where nothing acknowledges it.
    public bool HasSeed {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            RefreshQueuedSend();
        }
    }

    ChatTabPhase _phase;
    public ChatTabPhase Phase {
        get => _phase;
        private set {
            if (_phase == value) return;
            this.RaiseAndSetIfChanged(ref _phase, value);
            RaisePhaseNote();
            RefreshActivityNote();
        }
    }

    public SessionConnectionPresentation? WorkspaceNotice {
        get;
        set {
            this.RaiseAndSetIfChanged(ref field, value);
            RaisePhaseNote();
            this.RaisePropertyChanged(nameof(ComposerHint));
            this.RaisePropertyChanged(nameof(ComposerFeedback));
        }
    }
    public bool HasWorkspaceNotice => WorkspaceNotice is not null;
    public bool HasMessages => _items.Count > 0;
    public bool ShowsConnectionBanner => HasWorkspaceNotice && HasMessages && !HasInlineWorkspaceRecovery;
    /// A composer that cannot take text while a failure notice offers the fix carries that fix beside
    /// the draft, so the notice over the chat keeps its reason but not a second copy of the button. A
    /// notice still in progress, such as a session starting, keeps its offer where it is.
    bool HasInlineWorkspaceRecovery => _showsComposer is { Value: true } && _input is { CanAcceptText: false }
        && WorkspaceNotice is { IsBusy: false, Action: not null };
    public bool ShowsEmptyState => EmptyState is not null;
    public SessionConnectionPresentation? EmptyState => HasMessages ? null :
        (HasInlineWorkspaceRecovery ? WorkspaceNotice! with { Action = null } : WorkspaceNotice) ??
        (ShowsNotResumed ? TerminalNotices.NotResumed(_interruption) :
         PhaseNote.Length == 0 ? null : new SessionConnectionPresentation(PhaseNote,
            ShowsTerminalOffer ? "The agent may be waiting for input in Terminal." : "",
            Phase is ChatTabPhase.Waiting or ChatTabPhase.Reading && !_launchPromptUnconfirmed,
            "Open Terminal", ShowsTerminalOffer ? ShowTerminalCommand : null));

    /// A working agent's chat is never empty for long, so an empty one is still waiting, read or not,
    /// until the session ends — unless a daemon restart left it with no process to wait for.
    public string PhaseNote => HasWorkspaceNotice || _items.Count > 0 ? "" : Phase switch {
        ChatTabPhase.Waiting or ChatTabPhase.Reading when ShowsNotResumed => TerminalNotices.NotResumed(_interruption).Title,
        ChatTabPhase.Waiting or ChatTabPhase.Reading when !_ended && _launchPromptUnconfirmed => LaunchPromptUnconfirmedNote,
        ChatTabPhase.Waiting or ChatTabPhase.Reading when !_ended => "Waiting for chat…",
        ChatTabPhase.Missing     => _missingNote ?? "The transcript file is missing",
        ChatTabPhase.Unavailable => _unavailableNote ?? "No chat view for this harness",
        ChatTabPhase.Failed      => FailureNote(_failureNote),
        _                        => "",
    };

    internal const string LaunchPromptUnconfirmedNote = "Your first message may not have been sent";

    bool _launchPromptUnconfirmed;

    /// Nothing in the chat yet can mean the agent is held at a prompt only its terminal shows, so
    /// the empty chat's note points there, unless the terminal-menu card already does.
    public bool ShowsTerminalOffer => ShowTerminal is not null && PhaseNote.Length > 0 && !_ended && !ShowsTerminalMenu && !NotResumed;

    /// The daemon restarted and did not resume this agent. Its row has no process and no transcript
    /// path, so no feed ever opens and nothing will arrive until a `kcap agent resume`.
    bool NotResumed => !_ended && _status == InterruptedStatus;

    /// An empty chat stands in for its rows with the not-resumed notice; a failed or missing read
    /// keeps its own reason.
    bool ShowsNotResumed => NotResumed && Phase is ChatTabPhase.Waiting or ChatTabPhase.Reading;

    /// The not-resumed notice stands in for the chat's rows, so it is on screen only while there are none.
    bool ShowsNotResumedNotice => !HasMessages && !HasWorkspaceNotice && ShowsNotResumed;

    const string InterruptedStatus = "Interrupted";

    /// The card standing in for the composer marks a session no restart resumed the way its status
    /// badge does, so the reason under the transcript reads as the same state.
    public bool ComposerHintIsInterrupted => NotResumed;

    /// The empty-chat offer sits over the messages, so a chat with history has this one beside the
    /// activity row's warning instead.
    public bool ShowsActivityTerminalOffer => ShowTerminal is not null && LaunchPromptUnsent && !ShowsTerminalMenu;

    bool LaunchPromptUnsent => _launchPromptUnconfirmed && !_ended && _items.Count > 0;

    void RaisePhaseNote() {
        this.RaisePropertyChanged(nameof(PhaseNote));
        this.RaisePropertyChanged(nameof(ShowsTerminalOffer));
        this.RaisePropertyChanged(nameof(HasWorkspaceNotice));
        this.RaisePropertyChanged(nameof(HasMessages));
        this.RaisePropertyChanged(nameof(ShowsConnectionBanner));
        this.RaisePropertyChanged(nameof(EmptyState));
        this.RaisePropertyChanged(nameof(ShowsEmptyState));
        this.RaisePropertyChanged(nameof(ComposerHint));
        this.RaisePropertyChanged(nameof(ComposerHintIsInterrupted));
        this.RaisePropertyChanged(nameof(ShowsComposerBand));
    }

    /// The chips staged for the next prompt. A send clears the ones it carried, never the tray.
    public AttachmentTray Tray { get; } = new();

    /// How many chips the upload in flight carries — the snapshot the send took, not the tray,
    /// which the user may go on staging into. Zero when nothing is uploading.
    public int UploadingFiles {
        get;
        private set {
            if (field == value) return;
            var was = Uploading;
            this.RaiseAndSetIfChanged(ref field, value);
            if (was != Uploading) this.RaisePropertyChanged(nameof(Uploading));
        }
    }

    /// The staged bytes are on their way to the server; the prompt itself has not left yet.
    public bool Uploading => UploadingFiles > 0;

    readonly BehaviorSubject<string?> _intakeNotice = new(null);

    void Notice(string? text) {
        if (!_lifetimeToken.IsCancellationRequested) _intakeNotice.OnNext(text);
    }

    static string FailureNote(string? reason) =>
        reason is null ? "The transcript could not be read" : $"The transcript could not be read: {reason}";

    string _composerText = "";
    int _composerEdits;
    public string ComposerText {
        get => _composerText;
        set {
            if (string.Equals(_composerText, value, StringComparison.Ordinal)) return;
            _composerEdits++;
            SetComposerSendRejected(false);
            Notice(null);
            this.RaiseAndSetIfChanged(ref _composerText, value);
            _drafts?.Set(_origin, _agentId, value);
        }
    }

    /// Adds a prompt to the composer for the user to read and send.
    public void Draft(string prompt) {
        ComposerText = WithDraft(_composerText, prompt);
        Drafted?.Invoke();
    }

    /// The draft the user has not sent stays, with the prompt after it; a draft already holding the prompt is left as is.
    internal static string WithDraft(string draft, string prompt) =>
        string.IsNullOrWhiteSpace(draft) ? prompt
        : draft.Contains(prompt, StringComparison.Ordinal) ? draft
        : draft.TrimEnd() + "\n\n" + prompt;

    public event Action? Drafted;

    readonly ComposerDrafts? _drafts;
    readonly AgentOrigin _origin;
    readonly string _agentId;

    // Counted as an edit, so a send settling in this tab cannot clear text it did not type.
    void OnStoredDraftChanged(string text) {
        if (!string.Equals(_composerText, text, StringComparison.Ordinal)) {
            _composerEdits++;
            SetComposerSendRejected(false);
            this.RaiseAndSetIfChanged(ref _composerText, text, nameof(ComposerText));
        }
        TakeBackReturnedSends();
    }

    /// Sends the session's other lane never confirmed: ComposerDrafts.Return already put their text in the draft, so
    /// their files go back in the tray and the notice says why the text is there.
    void TakeBackReturnedSends() {
        if (_drafts?.TakeReturned(_origin, _agentId) is not { } files) return;
        Notice(RefusalNotice.Render(Tray.AddAll(files)) is { } refused
            ? $"{QueuedChatMessage.ReturnedNote} Not every file came back: {refused}"
            : QueuedChatMessage.ReturnedNote);
    }

    /// Own sends no echo or server state has settled, in send order, retired from this tab so the session's workspace
    /// on its next lane can hand them back, with the one whose text the composer still shows unedited. A send still in
    /// flight goes too, and its late answer is not queued here. A message the server holds for an attached agent stays
    /// with the server.
    internal (IReadOnlyList<QueuedChatMessage> Sends, QueuedChatMessage? InComposer) TakeUnconfirmedSends() {
        var sends = Tracked.Where(q => q is { IsForeign: false, Acknowledged: false, DeliveryState: null })
            .OrderBy(q => q.SendOrder).ToList();
        foreach (var send in sends) {
            _queuedMessages.Remove(send);
            _unechoed.Remove(send);
            _superseded.RemoveAll(pair => ReferenceEquals(pair.Old, send) || ReferenceEquals(pair.Replacement, send));
            if (ReferenceEquals(_lastSent, send)) _lastSent = null;
            if (ReferenceEquals(_sending, send)) _handedOff = send;
        }
        var inComposer = sends.LastOrDefault(q =>
            q.ComposerEdits == _composerEdits && string.Equals(q.Text, _composerText, StringComparison.Ordinal));
        return (sends, inComposer);
    }

    QueuedChatMessage? _handedOff;

    readonly ComposerHistory _history = new();
    // Own sends, until the transcript echoes them into the history. The queue's acknowledgement
    // decides the echo, so a replay or a reworded receipt neither settles nor doubles one.
    readonly List<QueuedChatMessage> _unechoed = new();
    // Keep confirmed literal receipts for replay in this feed. Display cleanup must not hide a
    // user turn again after its queue row has retired. A different feed drops this evidence.
    readonly HashSet<(long Offset, string Text)> _literalInputHistory = [];
    int _recallEdits = -1;
    /// Replaces the composer text with the next older prompt; false when nothing changed.
    public bool RecallOlder() => !BoxHoldsOwnSend() && Recall(_history.Older(Recallable(), Unechoed()));
    /// Replaces the composer text with the next newer prompt, or the draft past the newest.
    public bool RecallNewer() => !BoxHoldsOwnSend() && Recall(_history.Newer(Recallable(), Unechoed()));

    /// Recall leaves the box alone until its own send settles: the outcome decides whether the
    /// text is cleared or stays as a draft, and a recall in between would take it from both.
    /// The edit count, not the text, decides: retyping the same words is a new draft.
    bool BoxHoldsOwnSend() => Tracked.Any(q => q is { IsForeign: false, Acknowledged: false }
        && q.ComposerEdits == _composerEdits && string.Equals(q.Text, _composerText, StringComparison.Ordinal));

    List<string> Unechoed() {
        _unechoed.RemoveAll(q => q.Acknowledged);
        return _unechoed.Select(q => q.Text).ToList();
    }

    /// Text equality cannot prove a recall was left alone — an edit undone by hand lands on the
    /// same string — so the edit count decides, as it does for the sent draft.
    string Recallable() {
        if (_composerEdits != _recallEdits) _history.EndNavigation();
        return ComposerText;
    }

    bool Recall(string? text) {
        if (text is null) return false;
        ComposerText = text;
        _recallEdits = _composerEdits;
        return true;
    }

    public ReactiveCommand<Unit, Unit> SendCommand { get; }

    readonly ObservableAsPropertyHelper<bool> _canChooseSendMode;
    /// The mode caret follows Send, except while a topic mode is chosen: that mode can be what holds
    /// Send back, so the caret stays open for a return to a plain send.
    public bool CanChooseSendMode => _canChooseSendMode.Value;
    public ReactiveCommand<QueuedChatMessage, Unit> SendQueuedCommand { get; }
    public ReactiveCommand<QueuedChatMessage, Unit> DiscardQueuedCommand { get; }
    public ReactiveCommand<Unit, Unit> InterruptCommand { get; }
    public ReactiveCommand<string, Unit> OpenLinkCommand { get; }
    public ReactiveCommand<UserAttachment, Unit> OpenAttachmentCommand { get; }
    public ReactiveCommand<string, Unit> RunCodeCommand { get; }

    readonly ObservableAsPropertyHelper<bool> _canSendText;
    /// Whether text can go to the agent from outside the composer right now.
    public bool CanSendText => _canSendText.Value;

    /// Sends text through the composer's own path without touching the draft or the tray.
    /// False means nothing was sent. An unconfirmed send counts as sent: the text may already
    /// have reached the agent, so a caller must not retry it.
    public async Task<bool> SendTextAsync(string text) {
        if (!CanSendText) return false;
        var outcome = await SendComposerAsync(text, includeTray: false, bypassRecall: true, ownsDraft: false);
        return outcome is ChatSendOutcome.Accepted or ChatSendOutcome.Unconfirmed;
    }

    // Projection can run on the UI thread, so the row shows at once and its preview follows from the disk.
    IEnumerable<UserAttachment> PromptAttachments(IReadOnlyList<PromptImage>? images) {
        foreach (var image in images ?? []) {
            var attachment = new UserAttachment(image.FileName, null);
            _ = FetchPreviewAsync(attachment, image);
            yield return attachment;
        }
    }

    async Task FetchPreviewAsync(UserAttachment attachment, PromptImage image) {
        try {
            if (await _promptImages.FetchAsync(image, _lifetimeToken).ConfigureAwait(false) is { } path)
                RxSchedulers.MainThreadScheduler.Schedule(() => attachment.PreviewPath = path);
        } catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) {
        } catch (Exception ex) {
            LogOnce($"prompt image: {ex.Message}");
        }
    }

    // The opener launches whatever it is handed, so only a resolved image path reaches it: a
    // transcript line naming an executable must not run it.
    void OpenAttachment(UserAttachment attachment) {
        if (attachment.PreviewPath is not { } path) return;
        try { _opener.Open(path); }
        catch (Exception ex) { Console.Error.WriteLine($"kcap: open attachment failed: {ex.Message}"); }
    }

    // Shell-opening a file can launch it, so this is reached only through the row's warning.
    void OpenFile(string path) {
        try { _opener.Open(path); }
        catch (Exception ex) { Console.Error.WriteLine($"kcap: open file failed: {ex.Message}"); }
    }

    readonly ObservableAsPropertyHelper<string> _composerHint;
    /// A notice over the chat already says why nothing can be sent, so the composer does not repeat it.
    public string ComposerHint =>
        (HasWorkspaceNotice || ShowsNotResumedNotice) && _input.Availability != SendAvailability.Ready ? "" : _composerHint.Value;

    bool _composerSendRejected;
    void SetComposerSendRejected(bool rejected) {
        if (_composerSendRejected == rejected) return;
        _composerSendRejected = rejected;
        this.RaisePropertyChanged(nameof(ComposerFeedback));
    }

    /// The line between the draft and its actions: why Send is waiting or what went wrong, with the
    /// one action that recovers it. Null while Send is open, whose hint is the input's help text.
    public SessionConnectionPresentation? ComposerFeedback {
        get {
            if (HasInlineWorkspaceRecovery) return WorkspaceNotice;
            if (_input.Availability == SendAvailability.Reattach && !HasTerminalMenu && _input.ReattachCommand is { } reattach)
                return new(_composerHint.Value, "", false, "Reattach", reattach);
            if (_composerHint.Value is { Length: > 0 } hint && hint != ChatInput.ReadyHint) {
                var needsAttention = _composerSendRejected || _intakeNotice.Value is not null || HasTerminalMenu
                    || _input.Availability is SendAvailability.Unsupported or SendAvailability.ReadOnly;
                return new(hint, "", false, IsPlain: !needsAttention);
            }
            if (_composerSendRejected) return new(SendRejectedNote, "", false);
            // A notice over the chat already says what the session is waiting for.
            return !CanSendBeforeSeed && !HasWorkspaceNotice ? new(WaitingForHistoryNote, "", true) : null;
        }
    }

    internal const string SendRejectedNote = "Message wasn’t sent. Try Send again.";
    internal const string WaitingForHistoryNote = "Waiting for session history before sending…";

    void RaiseComposerFeedback() {
        this.RaisePropertyChanged(nameof(ShowsConnectionBanner));
        this.RaisePropertyChanged(nameof(EmptyState));
        this.RaisePropertyChanged(nameof(ShowsEmptyState));
        this.RaisePropertyChanged(nameof(ComposerFeedback));
    }

    /// A session no restart resumed has no process to message, so while its notice stands in for an
    /// empty chat the band under it leaves rather than reserving the space, unless it still holds
    /// messages the user can act on.
    public bool ShowsComposerBand =>
        HasQueuedMessages || HasDeliveryNotices || Held is { HasItems: true }
        || !(ShowsNotResumedNotice && _input.Availability != SendAvailability.Ready);

    UsageLimitNoticeDto? _usageLimit;
    TerminalDialogDto? _terminalDialog;
    string? _interruption;
    bool _terminalDialogShown;
    TerminalDialogDto? _coveredDialog;
    bool _coverReleasing;
    int _coverGeneration;
    IReadOnlyList<TerminalMenuChoiceViewModel> _terminalMenuChoices = [];
    TerminalMenuChoiceViewModel? _terminalMenuClose;
    bool _terminalMenuChoiceTaken;
    // A send still in flight when its menu is replaced must not reopen the replacement.
    int _terminalMenuGeneration;
    // The daemon's verdict that Claude's sign-in lapsed, and whether the sign-in card is the menu on screen.
    bool _signedOut;
    bool _signInShown;
    // Whether the lapse put the unsent message back in the composer, so the card only says so when it did.
    bool _signInRestored;
    bool _signInRestorePending;

    /// A vendor menu is on the terminal: a usage-limit question or a select dialog. Text sent now
    /// would be typed into it. Stays set while a pending card hides the card itself.
    public bool HasTerminalMenu {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsComposerInput));
        }
    }

    /// The menu card. A pending hook card hides the screen's copy of the dialog it raised.
    public bool ShowsTerminalMenu {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsTerminalOffer));
            this.RaisePropertyChanged(nameof(ShowsActivityTerminalOffer));
            this.RaisePropertyChanged(nameof(EmptyState));
            this.RaisePropertyChanged(nameof(ShowsEmptyState));
        }
    }

    public string TerminalMenuTitle {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string TerminalMenuHeading {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    /// The dialog as the terminal shows it, for a dialog whose choices could not be read.
    public string TerminalMenuScreen {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    /// Set by the workspace hosting this chat when the agent has a terminal; the menu card's fallback
    /// and the empty chat's offer send the user there.
    public Action? ShowTerminal { get; set; }
    /// Called with the session id as a prompt goes out; the action it returns runs only if the
    /// channel accepts the prompt. A reply answers the session's open questions, and no permission
    /// response will ever say so.
    public Func<string, Action>? InputSending { get; init; }
    public ComposerPicker? Picker { get; init; }
    public HeapReclaimer? Reclaimer { get; init; }
    /// Raised once a turn has gone to the channel and was not refused.
    public event Action? TurnSubmitted;
    volatile string? _sessionId;
    public ReactiveCommand<Unit, Unit> ShowTerminalCommand { get; }

    public string TerminalMenuSummary {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string TerminalMenuPrompt {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string TerminalMenuHint {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public string TerminalMenuError {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = "";

    public IReadOnlyList<TerminalMenuChoiceViewModel> TerminalMenuChoices {
        get => _terminalMenuChoices;
        private set => this.RaiseAndSetIfChanged(ref _terminalMenuChoices, value);
    }

    /// Escape for a dialog whose choices could not be read. It sits beside Open Terminal rather
    /// than among the choices, since the terminal is where such a dialog gets answered.
    public TerminalMenuChoiceViewModel? TerminalMenuClose {
        get => _terminalMenuClose;
        private set => this.RaiseAndSetIfChanged(ref _terminalMenuClose, value);
    }

    /// False once a choice has been sent, until the menu changes. A failed send turns it back on.
    public bool TerminalMenuChoicesOpen => !_terminalMenuChoiceTaken;

    readonly ObservableAsPropertyHelper<bool> _showsComposer;
    /// Input + Send stay in the tree only while messaging is still possible. An ended session
    /// hides them and leaves the hint — a greyed empty box is the wrong affordance.
    public bool ShowsComposer => _showsComposer.Value;

    /// The message box itself. Text typed while a terminal menu is up would land in the menu, so
    /// the box leaves rather than sitting empty and greyed under the card.
    public bool ShowsComposerInput => ShowsComposer && !HasTerminalMenu;

    /// A session the daemon steers.
    public bool IsAttached {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(InterruptTip));
        }
    }

    /// The attached session's mod stops its turn on Escape. Without it the server refuses the key, so the interrupt
    /// shows disabled.
    public bool ModInterrupts {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(InterruptTip));
        }
    }

    public string InterruptTip => IsAttached && !ModInterrupts ? AttachedAgentCopy.InterruptWhereItRuns : "Interrupt the current turn without ending the session";

    /// An attached agent that has gone ended nothing in its session, so it never reads as a finished one.
    static readonly AgentStatusPresentation SteeringEnded = new(AgentStatusKind.Done, AttachedAgentCopy.SteeringEnded,
        AttachedAgentCopy.SteeringEnded, [new(AttachedAgentCopy.SteeringEnded, "Status")]) { Ended = true };

    readonly ObservableAsPropertyHelper<bool> _showsInterrupt;
    public bool ShowsInterrupt => _showsInterrupt.Value;

    readonly ObservableAsPropertyHelper<bool> _canInterruptWithEscape;
    public bool CanInterruptWithEscape => _canInterruptWithEscape.Value;

    readonly ObservableAsPropertyHelper<string> _interruptLabel;
    public string InterruptLabel => _interruptLabel.Value;

    string _vendor = "";
    IReadOnlyList<HarnessOption> _options = HostedHarnessCatalog.Build(null);

    string _vendorLabel = "";
    public string VendorLabel {
        get => _vendorLabel;
        private set {
            if (_vendorLabel == value) return;
            this.RaiseAndSetIfChanged(ref _vendorLabel, value);
            this.RaisePropertyChanged(nameof(AssistantTitle));
        }
    }

    /// Small title on assistant prose: the harness name once the session has one, else a role.
    public string AssistantTitle => string.IsNullOrEmpty(_vendorLabel) ? "Assistant" : _vendorLabel;

    bool _isOwnedByCurrentUser;
    public string UserTitle => _origin == AgentOrigin.Local || _isOwnedByCurrentUser ? "You" : "User";

    public string ModelLabel { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "default";

    SessionModelCatalog _models = SessionModelCatalog.Empty;
    ChatSessionInfo? _labelledSession;

    void RefreshModelLabel() {
        if (_labelledSession is { } info) ModelLabel = _models.LabelFor(info.Host, info.Vendor, info.Model, info.AccountId);
    }

    /// The label and the bars come from one snapshot row, so they are swapped as one value.
    sealed record AccountStripState(string? Label, AccountUsageView? Usage);

    AccountStripState _accountStrip = new(null, null);

    public string? AccountLabel => _accountStrip.Label;

    public string? AccountDirectory { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public string AccountVendor { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public bool ShowsAccountStrip {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsLimitsBar));
        }
    }

    /// The limits describe the next message, so the bar goes once none can be sent.
    public bool ShowsLimitsBar => ShowsAccountStrip && ShowsComposer;

    readonly bool _tracksAccountReadings;

    /// The session's account id and its launch-time label, which stands in for the row's label
    /// until the snapshot has the row.
    readonly BehaviorSubject<(string? Id, string? Fallback)> _accountSources = new((null, null));

    /// The session's account reading on its host, or null when the host is not drawable or the
    /// account has no registry id there.
    public AccountUsageView? AccountStripUsage => _accountStrip.Usage;

    void SetAccountStrip(AccountStripState next) {
        if (Equals(_accountStrip, next)) return;
        _accountStrip = next;
        this.RaisePropertyChanged(nameof(AccountLabel));
        this.RaisePropertyChanged(nameof(AccountStripUsage));
        this.RaisePropertyChanged(nameof(AccountLimitsSummary));
        this.RaisePropertyChanged(nameof(AccountLimitsStatus));
        this.RaisePropertyChanged(nameof(AccountLimitsHelp));
        this.RaisePropertyChanged(nameof(ShowsAccountUsage));
        this.RaisePropertyChanged(nameof(ShowsAccountDirectory));
        this.RaisePropertyChanged(nameof(AccountReadingNote));
    }

    public bool ShowsAccountUsage => _accountStrip.Usage is { } usage && usage.LineText != AccountUsage.NoReading;

    /// The limits panel's summary line: the reading's own state, or why there is none to show.
    public string? AccountLimitsSummary => AccountStripUsage switch {
        { AwaitingReading: true } => null,
        { } usage => usage.LineText,
        null => NoUsageReading,
    };

    internal const string NoUsageReading = "No usage reading available";

    /// What the bar says in place of usage bars, or null when it has bars to draw.
    public string? AccountLimitsStatus => AccountStripUsage is { } usage ? usage.LineText : NoUsageReading;

    /// The bar's content as one sentence list, since its accessible name replaces what it draws.
    public string AccountLimitsHelp {
        get {
            var usage = AccountStripUsage;
            string?[] parts = [
                AccountLabel,
                AccountLimitsStatus,
                usage is { Bars.Count: > 0 } ? string.Join(", ", usage.Bars.Select(b => $"{b.Label} {b.PercentText}")) : null,
                usage is { LimitHit: true } ? usage.BlockedText ?? ModelLimitHit : usage?.NextResetText,
            ];
            return string.Join(". ", parts.Where(p => !string.IsNullOrEmpty(p)));
        }
    }

    internal const string ModelLimitHit = "A model’s limit is hit";

    public bool ShowsAccountDirectory => !ShowsAccountUsage;

    public string? AccountReadingNote => _accountStrip.Usage?.LineText == AccountUsage.NoReading ? "· " + AccountUsage.NoReading : null;

    static AccountStripState StripState((string? Id, string? Fallback) source, AccountsSnapshotDto? snapshot, DateTimeOffset now) =>
        source.Id is not null && snapshot?.Accounts?.FirstOrDefault(a => a.Id == source.Id) is { } account
            ? new(string.IsNullOrWhiteSpace(account.Label) ? source.Fallback : account.Label, AccountUsage.Project(account, now, TimeZoneInfo.Local))
            : new(source.Fallback, null);

    public string StatusText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    public AgentStatusPresentation AgentStatus {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = AgentStatusPresentation.None;

    public bool ShowsActivityNote {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool ShowsLiveNote {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// Live elapsed time throughout a busy turn, including while output is streaming.
    public string ActivityNote {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
        }
    } = "";

    string _status = "";
    bool _ended;
    bool? _awaitingInput;
    bool _turnAttested;
    bool _waitsOnUser;
    int? _liveSubagents;
    long? _workingSince;
    TimeSpan _worked;
    DateTime? _daemonWorkingSince;
    bool _turnBaselined;

    void RefreshActivityNote() {
        var inTurn = AgentAttention.IsWorking(_status, _awaitingInput);
        var working = inTurn && !HasPendingCards && !HasTerminalMenu;
        if (!inTurn) {
            _workingSince = null;
            _worked = TimeSpan.Zero;
            _turnBaselined = false;
        } else if (!_turnBaselined) {
            // A pane built mid-turn picks up the time the daemon has already seen pass, read when the
            // turn is first seen so time spent behind a card afterwards stays excluded.
            _turnBaselined = true;
            if (_daemonWorkingSince is { } started && _time.GetUtcNow().UtcDateTime - started is { Ticks: > 0 } before)
                _worked = before;
        }
        if (working) {
            _workingSince ??= _time.GetTimestamp();
        } else if (_workingSince is { } pausedAt) {
            _worked += _time.GetElapsedTime(pausedAt);
            _workingSince = null;
        }
        // History hides the empty-chat note, so a launch prompt that has not gone says so here.
        var unsent = LaunchPromptUnsent;
        ActivityNote = _failureNote is { } failure && Phase != ChatTabPhase.Failed
            ? FailureNote(failure)
            : unsent
                ? LaunchPromptUnconfirmedNote
                : _status == "Starting"
                    ? VendorLabel.Length > 0 ? $"Starting {VendorLabel}…" : "Starting…"
                    : working && _workingSince is { } since
                        ? WorkingNote(_worked + _time.GetElapsedTime(since)) : "";
        ShowsActivityNote = (unsent || (_failureNote is not null && Phase != ChatTabPhase.Failed)) && ActivityNote.Length > 0;
        ShowsLiveNote = !ShowsActivityNote && ActivityNote.Length > 0;
        this.RaisePropertyChanged(nameof(ShowsActivityTerminalOffer));
        RefreshAgentStatus();
        NoteTurnStarts();
        RefreshQueuedSend();
    }

    /// An attested turn seen once the agent was idle with a row unechoed, whether at the send or after
    /// the turn a mid-turn send queued behind, began after the send. The turn already running at a
    /// mid-turn send does not count, and neither does working without attestation: the submit alone
    /// clears the wait, even when its Enter only became a newline.
    void NoteTurnStarts() {
        var working = !_ended && AgentAttention.IsWorking(_status, _awaitingInput);
        var idle = !working;
        var attested = working && _turnAttested;
        foreach (var queued in Tracked) {
            if (queued.IsForeign || queued.Acknowledged) continue;
            if (idle) queued.SawIdle = true;
            else if (attested && queued.SawIdle) queued.TurnSeen = true;
        }
    }

    bool AgentIsIdle => !_ended && !AgentAttention.IsWorking(_status, _awaitingInput);

    /// Idle, and the channel will take text: a queued prompt is not waiting on a step.
    /// A send still uploading keeps CanAcceptText true, so the busy flag closes that window too.
    bool AgentCanTakeQueuedNow =>
        AgentIsIdle && !IsReadOnlyParticipant && !HasTerminalMenu && _input.CanAcceptText
        && !_sendCommandExecuting && !_queuedSendBusy.Value && CanSendBeforeSeed;

    /// A remote send needs the transcript's seed to be acknowledged against; a local one does not.
    bool CanSendBeforeSeed => HasSeed || _origin != AgentOrigin.Remote;

    void RefreshQueuedSend() {
        bool? idle = _status == "Running" && _awaitingInput is null ? null : AgentIsIdle;
        // A discard in flight keeps its row from being sent again under it.
        var can = AgentCanTakeQueuedNow && !_discardBusy;
        var discard = !_discardBusy && !IsReadOnlyParticipant;
        foreach (var queued in _queuedMessages)
            queued.SetPickup(idle, can, discard && (_origin != AgentOrigin.Remote || queued.DispatchId is not null), discard && _input.CanDiscardQueued);
    }

    void RefreshAgentStatus() {
        var question = UsageLimitNoticeDto.IsQuestion(_usageLimit);
        var elapsed = ActivityNote.StartsWith("Working for ", StringComparison.Ordinal) ? ActivityNote : null;
        var stage = ActivityNote.StartsWith("Starting ", StringComparison.Ordinal) ? ActivityNote : null;
        var answerExpected = Cards.PendingCards.Any(static c => c is QuestionCardViewModel or AcpQuestionCardViewModel);
        var work = _runs.Work;
        AgentStatus = SessionStatusDots.Present(
            _status, _awaitingInput, _waitsOnUser, SessionStatusDots.LiveSubagents(_liveSubagents, work), HasPendingCards,
            question ? _usageLimit!.Summary : null, stage, elapsed,
            answerExpected: answerExpected, ended: _ended, liveCommands: work.Commands,
            terminalDialog: _terminalDialog is not null, interruption: _interruption, agentId: _agentId,
            turnAttested: _turnAttested, wakeUp: _wakeUpFact);
        if (IsAttached && _ended) AgentStatus = SteeringEnded;
        StatusText = AgentStatus.Label;
    }

    static string WorkingNote(TimeSpan elapsed) => $"Working for {RunRow.Duration(elapsed)}";

    void ShowWakeUps(SessionWakeUps? wakeUps) {
        _shownWakeUps = wakeUps;
        WakeUps.Show(wakeUps);
        RefreshWakeUpFact();
    }

    /// The strip ticks every second; the status card's fact changes at most once a minute.
    void RefreshWakeUpFact() {
        var fact = WakeUpText.Fact(_shownWakeUps, _time);
        if (fact == _wakeUpFact) return;
        _wakeUpFact = fact;
        RefreshAgentStatus();
    }

    void ClearAgentTasks() {
        _agentTaskActivity.Clear();
        AgentTasks.Show([]);
    }

    void NoteWakeUpCalls(IEnumerable<ChatProjectionResult> lines) {
        if (_wakeUpActivity.Apply(lines)) _wakeUps?.Refresh(_sessionId);
    }

    /// True for a flow participant (any kind other than "agent"): the view swaps the composer
    /// input for the read-only banner, and the send gate refuses regardless of the terminal
    /// attach — the kind, not the handshake, is what makes the session unmessageable.
    public bool IsReadOnlyParticipant {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsReadOnlyBanner));
        }
    }

    internal bool TakesAttachments { get; set => this.RaiseAndSetIfChanged(ref field, value); } = true;

    internal const string NoAttachmentsHint = "a review agent takes no attachments";

    /// An ended session's hand-off composer, shown in the composer's place; the host owns its lifetime.
    public HandoffComposerViewModel? Handoff {
        get;
        set {
            if (ReferenceEquals(field, value)) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ShowsReadOnlyBanner));
        }
    }

    public bool ShowsReadOnlyBanner => IsReadOnlyParticipant && Handoff is null;

    /// What the hand-off carried over from the previous session, shown above the transcript.
    public HandoffOutcomeViewModel? HandoffOutcome { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public string ReadOnlyNotice {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(ReadOnlyBannerText));
        }
    } = "";
    /// Empty rather than a bare "Read-only: " prefix, so its live region falls quiet with the notice.
    public string ReadOnlyBannerText => string.IsNullOrWhiteSpace(ReadOnlyNotice) ? "" : $"Read-only: {ReadOnlyNotice}";

    /// Why this session cannot be messaged, or "" when it can. Mirrors the wording of the daemon's
    /// attach-time ProtectionReason so the chat banner and the terminal banner name the same block
    /// identically.
    internal static string ParticipantNotice(AgentStatusDto dto) {
        if (AgentAttention.AcceptsTypedInput(dto.Kind)) return "";
        var role = string.IsNullOrEmpty(dto.FlowRole) ? "" : $", role {dto.FlowRole}";
        var flow = string.IsNullOrEmpty(dto.FlowRunId) ? "" : $" (flow {dto.FlowRunId}{role})";
        return $"{dto.Kind} agent{flow}";
    }

    /// The daemon cache as session facts: an add or update is the dto, a removal keeps the last
    /// facts under a Completed status. Identical revisions are not republished.
    static IObservable<ChatSessionInfo> LocalSession(string agentId, IDaemonClientService daemon) =>
        daemon.Agents.Connect()
            .Filter(dto => dto.Id == agentId)
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Scan((ChatSessionInfo?)null, (last, changes) => {
                var info = last;
                foreach (var change in changes) {
                    if (change.Reason == ChangeReason.Remove)
                        info = (info ?? ChatSessionInfo.Gone) with {
                            Status = "Completed", StatusLabel = "Done", Ended = true, UsageLimit = null,
                            TerminalDialog = null, WaitsOnUser = false, WriterDone = true,
                        };
                    else if (change.Reason is ChangeReason.Add or ChangeReason.Update)
                        info = ChatSessionInfo.FromLocal(change.Current, ended: false);
                }
                return info;
            })
            .Where(info => info is not null)
            .Select(info => info!)
            .DistinctUntilChanged();

    /// The dedup is per pane, not per feed: a projection failure that survives a transcript switch
    /// would otherwise be logged again by every feed the pane opens.
    static Func<string, IChatTranscriptFeed> LocalFeed(string agentId, IChatTranscriptProjection projection, TimeProvider time, LocalTranscripts? transcripts, ChatReadingPositions? positions) {
        var logged = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        Action<string> log = reason => { if (logged.TryAdd(reason, 0)) Console.Error.WriteLine($"kcap: chat transcript: {reason}"); };
        return path => transcripts?.Open(path, projection, agentId, time, log, positions) ?? new LocalTranscriptFeed(path, projection, agentId, time, log, positions);
    }

    /// Test-only seam: the read in flight, or the last one started. A switch that loses the
    /// in-flight CAS starts no read of its own, so this still points at the previous file's read —
    /// await that, advance one tick, then await again to see the new path's first rows.
    internal Task? PendingReadForTesting => _pendingRead;

    /// Test-only seam: withdraws sent and not yet acknowledged, or failed.
    internal int WithdrawsInFlightForTesting => _withdrawing.Count;

    public ChatTabViewModel(
            string agentId, IDaemonClientService daemon, ChatInput input, IAttachmentUploader uploader,
            IChatTranscriptProjection? projection, IUrlOpener opener, TimeProvider time, IPermissionService permissions,
            SessionRuns runs, string? unavailableNote = null, IObservable<string?>? sessionId = null,
            IObservable<bool>? localDaemonOnAppServer = null, PlanActivity? planActivity = null,
            Action<ToolCard>? openCard = null, ComposerDrafts? drafts = null, LocalTranscripts? transcripts = null,
            IMessageSenderSource? senders = null, IObservable<AccountsSnapshotDto?>? accountReadings = null,
            IObservable<DateTimeOffset>? usageClock = null, IObservable<Unit>? signInCompleted = null,
            IObservable<HandoffOutcomeViewModel?>? handoffOutcome = null, Action<string>? openLink = null,
            IObservable<AgentViewerAccess>? viewerAccess = null, ChatFindMemory? findMemory = null,
            IObservable<SessionModelCatalog>? models = null, PendingWakeUps? wakeUps = null,
            ChatMarks? chatMarks = null, IObservable<LiveReply?>? liveReply = null, PromptImageFiles? promptImages = null,
            ChatReadingPositions? readingPositions = null, DesktopUsage? usage = null)
        : this(agentId, AgentOrigin.Local, LocalSession(agentId, daemon), daemon.Snapshots.Select(s => s.Daemon.SupportedVendors),
               input, uploader, projection is null ? null : LocalFeed(agentId, projection, time, transcripts, readingPositions), opener, time, permissions,
               runs, unavailableNote, null, sessionId, localDaemonOnAppServer, planActivity: planActivity, openCard: openCard,
               drafts: drafts, senders: senders, accountReadings: accountReadings, usageClock: usageClock,
               signInCompleted: signInCompleted, handoffOutcome: handoffOutcome, openLink: openLink, viewerAccess: viewerAccess,
               findMemory: findMemory, models: models, wakeUps: wakeUps, chatMarks: chatMarks, liveReply: liveReply,
               promptImages: promptImages, readingPositions: readingPositions, usage: usage) { }

    public ChatTabViewModel(
            string agentId, AgentOrigin origin, IObservable<ChatSessionInfo> session, IObservable<string[]?> supportedVendors,
            ChatInput input, IAttachmentUploader uploader, Func<string, IChatTranscriptFeed>? openFeed, IUrlOpener opener, TimeProvider time,
            IPermissionService permissions, SessionRuns runs, string? unavailableNote = null, string? missingNote = null,
            IObservable<string?>? sessionId = null, IObservable<bool>? localDaemonOnAppServer = null,
            IObservable<IReadOnlyList<QueuedInputItem>>? serverQueue = null, PlanActivity? planActivity = null,
            Action<ToolCard>? openCard = null, ComposerDrafts? drafts = null, IMessageSenderSource? senders = null,
            IObservable<AccountsSnapshotDto?>? accountReadings = null, IObservable<DateTimeOffset>? usageClock = null,
            IObservable<Unit>? signInCompleted = null, IObservable<HandoffOutcomeViewModel?>? handoffOutcome = null,
            Action<string>? openLink = null, IObservable<AgentViewerAccess>? viewerAccess = null,
            HeldMessagesViewModel? heldMessages = null, ChatFindMemory? findMemory = null,
            IObservable<SessionModelCatalog>? models = null, PendingWakeUps? wakeUps = null,
            ChatMarks? chatMarks = null, IObservable<LiveReply?>? liveReply = null, PromptImageFiles? promptImages = null,
            ChatReadingPositions? readingPositions = null, DesktopUsage? usage = null) {
        ReadingPositions = readingPositions;
        Topics = new(_items, chatMarks);
        _promptImages = promptImages ?? PromptImageFiles.Local;
        _usage = usage ?? DesktopUsage.Off;
        Bookmarks = new(Topics, chatMarks, _usage) { LoadOlder = LoadOlderForBookmark };
        ShowsMarks = chatMarks is not null;
        _tracksAccountReadings = accountReadings is not null;
        _drafts = drafts;
        _findMemory = findMemory;
        Held = heldMessages;
        if (heldMessages is not null) {
            _disposables.Add(heldMessages);
            heldMessages.WhenAnyValue(h => h.HasItems)
                .Subscribe(_ => this.RaisePropertyChanged(nameof(ShowsComposerBand)))
                .DisposeWith(_disposables);
        }
        _origin = origin;
        _agentId = agentId;
        _composerText = drafts?.Get(origin, agentId) ?? "";
        _history.Stash(drafts?.TakeStash(origin, agentId) ?? "");
        drafts?.Watch(origin, agentId, OnStoredDraftChanged).DisposeWith(_disposables);
        TakeBackReturnedSends();
        _planActivity = planActivity;
        _openCard = openCard;
        // Null clears the card: the outcome belonged to a session the chat no longer shows.
        handoffOutcome?.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(card => HandoffOutcome = card, ex => LogOnce($"hand-off outcome: {ex.Message}"))
            .DisposeWith(_disposables);
        _input = input;
        _uploader = uploader;
        _disposables.Add(input);
        _openFeed = openFeed;
        _unavailableNote = unavailableNote;
        _missingNote = missingNote;
        _opener = opener;
        _time = time;
        _permissions = permissions;
        _runs = runs;
        _wakeUps = wakeUps;
        WakeUps = new WakeUpsBannerViewModel(time);
        Tasks.Refresh(BackgroundRows);
        _runs.Changed += RefreshRuns;
        _lifetimeToken = _lifetime.Token;
        _senders = senders is null ? null : new MessageSenderLookup(senders, time, _lifetimeToken, LogOnce, ConfirmAttributedDispatch);
        _phase = openFeed is null ? ChatTabPhase.Unavailable : ChatTabPhase.Waiting;

        // A local session's id names an app-server session only while the local daemon reports
        // that server; otherwise a match is another session's.
        var onAppServer = origin == AgentOrigin.Remote ? Observable.Return(true) : localDaemonOnAppServer ?? Observable.Return(true);
        var admittedSessionId = sessionId?.CombineLatest(onAppServer, (id, admitted) => admitted ? id : null);
        admittedSessionId?.Subscribe(id => _sessionId = id).DisposeWith(_disposables);
        if (wakeUps is not null) {
            // Another session's change republishes the map but leaves this session's entry the same object.
            (admittedSessionId ?? Observable.Return<string?>(null))
                .CombineLatest(wakeUps.Changes, (id, map) => id is null ? null : map.GetValueOrDefault(id))
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(ShowWakeUps)
                .DisposeWith(_disposables);
            WakeUps.Ticked += RefreshWakeUpFact;
        }
        if (_senders is { } lookup) {
            admittedSessionId?.ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(id => lookup.SetSession(id, SenderLabels(Topics.Everything()))).DisposeWith(_disposables);
            signInCompleted?.ObserveOn(RxSchedulers.MainThreadScheduler)
                .Subscribe(_ => lookup.Restart(SenderLabels(Topics.Everything()))).DisposeWith(_disposables);
        }
        Cards = new PendingCardsViewModel(
            agentId, origin, sessionId ?? Observable.Return<string?>(null), permissions, _rootSubject,
            localDaemonOnAppServer, viewerAccess);
        _hasPendingCards = Cards.WhenAnyValue(c => c.HasPendingCards)
            .ToProperty(this, x => x.HasPendingCards, initialValue: Cards.HasPendingCards)
            .DisposeWith(_disposables);

        this.WhenAnyValue(x => x.HasPendingCards)
            .Subscribe(_ => {
                RefreshActivityNote();
                ApplyTerminalMenu(_usageLimit, _terminalDialog);
            })
            .DisposeWith(_disposables);

        _queuedMessages.CollectionChanged += (_, _) => SyncQueueViews();

        // The note follows whether the chat is empty, which every path that adds or clears rows changes.
        var empty = true;
        _items.CollectionChanged += (_, e) => {
            AssistantReplies.Refresh(_items, e);
            if (!HasProgressiveDisclosureMarks && (e.NewItems ?? (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset ? _items : null)) is { } added
                && added.OfType<AssistantTextItem>().Any(static item => ProgressiveDisclosureMarks.Grades(item.Text)))
                HasProgressiveDisclosureMarks = true;
            if (empty == (_items.Count == 0)) return;
            empty = _items.Count == 0;
            RaisePhaseNote();
            RefreshActivityNote();
        };
        liveReply?.Subscribe(OnLiveReply, ex => LogOnce($"live reply: {ex.Message}")).DisposeWith(_disposables);
        ShowTerminalCommand = ReactiveCommand.Create(() => ShowTerminal?.Invoke());
        _disposables.Add(ShowTerminalCommand);

        Cards.Requests
            .Subscribe(changes => {
                foreach (var change in changes) {
                    switch (change.Reason) {
                        case ChangeReason.Add or ChangeReason.Update:
                            _requests[change.Key] = change.Current;
                            if (_intakeNotice.Value == AttachedAgentCopy.AnsweredInSession) Notice(null);
                            break;
                        case ChangeReason.Remove:
                            _requests.Remove(change.Key);
                            _withdrawing.Remove(change.Key);
                            _withdrawFailures.Remove(change.Key);
                            if (IsAttached && change.Current.AnsweredAtTerminal) Notice(AttachedAgentCopy.AnsweredInSession);
                            break;
                    }
                }
                Reconcile();
                SyncPendingCardItems();
                // HasPendingCards stays true when a question is replaced by a permission, so the
                // header status has to be recomputed from the cards themselves.
                RefreshAgentStatus();
            })
            .DisposeWith(_disposables);

        session
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(OnSession)
            .DisposeWith(_disposables);
        models?.ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(catalog => {
                _models = catalog;
                RefreshModelLabel();
            })
            .DisposeWith(_disposables);

        if (accountReadings is not null)
            _accountSources.DistinctUntilChanged()
                .CombineLatest(accountReadings, usageClock ?? Observable.Return(time.GetUtcNow()),
                    (source, snapshot, now) => (Source: source, State: StripState(source, snapshot, now)))
                .DistinctUntilChanged()
                .ObserveOn(RxSchedulers.MainThreadScheduler)
                .Where(computed => computed.Source == _accountSources.Value)
                .Subscribe(computed => SetAccountStrip(computed.State))
                .DisposeWith(_disposables);

        _timer = time.CreateTimer(_ => OnTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        UpdateTicking();

        supportedVendors
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(vendors => {
                _options = HostedHarnessCatalog.Build(vendors);
                VendorLabel = HostedHarnessCatalog.LabelFor(_options, _vendor);
                RefreshActivityNote();
            })
            .DisposeWith(_disposables);

        _showsInterrupt = Observable.CombineLatest(
                _input.WhenAnyValue(i => i.CanInterrupt),
                this.WhenAnyValue(x => x.IsReadOnlyParticipant),
                this.WhenAnyValue(x => x.HasTerminalMenu),
                this.WhenAnyValue(x => x.AgentStatus),
                this.WhenAnyValue(x => x.IsAttached),
                (can, readOnly, menu, status, attached) => (can || attached) && !readOnly && !menu
                    && (status.Kind == AgentStatusKind.Working || status.IsRunningUnknownTurn))
            .ToProperty(this, x => x.ShowsInterrupt,
                initialValue: (_input.CanInterrupt || IsAttached) && !IsReadOnlyParticipant && !HasTerminalMenu
                    && (AgentStatus.Kind == AgentStatusKind.Working || AgentStatus.IsRunningUnknownTurn))
            .DisposeWith(_disposables);

        // An attached session shows the button without its input being able to send the key, to point at the session.
        var canInterrupt = Observable.CombineLatest(
                this.WhenAnyValue(x => x.ShowsInterrupt, x => x.IsAttached, x => x.ModInterrupts,
                    (shows, attached, mod) => shows && (!attached || mod)),
                _input.WhenAnyValue(i => i.CanInterrupt),
                (offered, can) => offered && can)
            .DistinctUntilChanged();

        // The button still interrupts an unproven turn; only the shortcut, which a user presses
        // without looking, needs the daemon's proof that a prompt is not sitting idle.
        _canInterruptWithEscape = Observable.CombineLatest(canInterrupt, this.WhenAnyValue(x => x.AgentStatus),
                (can, status) => can && status.InForegroundTurn)
            .ToProperty(this, x => x.CanInterruptWithEscape, initialValue: false)
            .DisposeWith(_disposables);

        _interruptLabel = this.WhenAnyValue(x => x.CanInterruptWithEscape,
                escape => escape ? "Interrupt (Esc)" : "Interrupt")
            .ToProperty(this, x => x.InterruptLabel, initialValue: "Interrupt")
            .DisposeWith(_disposables);

        // The banner carries the read-only explanation for a flow participant, so the hint
        // goes blank there instead of offering a reply that can never be sent.
        _composerHint = Observable.CombineLatest(
                _input.WhenAnyValue(i => i.Hint),
                _input.WhenAnyValue(i => i.Availability),
                this.WhenAnyValue(x => x.IsReadOnlyParticipant),
                this.WhenAnyValue(x => x.UploadingFiles),
                this.WhenAnyValue(x => x.TerminalMenuHint),
                _intakeNotice,
                this.WhenAnyValue(x => x.IsAttached),
                (hint, availability, readOnly, uploading, menuHint, notice, attached) =>
                    availability == SendAvailability.Ended ? (readOnly ? "" : attached ? AttachedAgentCopy.SteeringEnded : hint)
                        : uploading > 0 ? $"Uploading {uploading} file{(uploading == 1 ? "" : "s")}…"
                        : notice ?? (readOnly ? ""
                            : menuHint.Length > 0 ? menuHint
                            : hint))
            .ToProperty(this, x => x.ComposerHint, initialValue: IsReadOnlyParticipant ? "" : _input.Hint)
            .DisposeWith(_disposables);
        // The feedback reads the hint beneath ComposerHint, which a notice over the chat blanks; a
        // value filter on ComposerHint would miss one refusal replacing another under that notice.
        PropertyChanged += (_, e) => {
            if (e.PropertyName is nameof(ComposerHint) or nameof(HasSeed)) this.RaisePropertyChanged(nameof(ComposerFeedback));
        };

        _showsComposer = Observable.CombineLatest(
                _input.WhenAnyValue(i => i.Availability),
                this.WhenAnyValue(x => x.IsReadOnlyParticipant),
                this.WhenAnyValue(x => x.Handoff),
                (availability, readOnly, handoff) => !readOnly && availability != SendAvailability.Ended && handoff is null)
            .ToProperty(this, x => x.ShowsComposer,
                initialValue: !IsReadOnlyParticipant && _input.Availability != SendAvailability.Ended && Handoff is null)
            .DisposeWith(_disposables);
        this.WhenAnyValue(x => x.ShowsComposer)
            .Subscribe(_ => {
                this.RaisePropertyChanged(nameof(ShowsComposerInput));
                this.RaisePropertyChanged(nameof(ShowsLimitsBar));
            })
            .DisposeWith(_disposables);
        Observable.CombineLatest(
                _input.WhenAnyValue(i => i.Availability, i => i.CanAcceptText),
                this.WhenAnyValue(x => x.ShowsComposer, x => x.HasTerminalMenu),
                (state, ui) => (state, ui))
            .DistinctUntilChanged().Skip(1)
            .Subscribe(_ => RaiseComposerFeedback())
            .DisposeWith(_disposables);

        _controlNote = _input.WhenAnyValue(i => i.ControlNote)
            .ToProperty(this, x => x.ControlNote, initialValue: _input.ControlNote)
            .DisposeWith(_disposables);

        _input.WhenAnyValue(i => i.Availability)
            .Subscribe(_ => {
                SyncPendingCardItems();
                this.RaisePropertyChanged(nameof(ShowsComposerBand));
            })
            .DisposeWith(_disposables);

        // The view reaches the gate through the sink, so its two members are the ones the binding
        // listens for: the channel's own notifications are republished under those names.
        Observable.Merge(
                _input.WhenAnyValue(i => i.CanAttach).Select(_ => Unit.Default),
                _input.WhenAnyValue(i => i.AttachHint).Select(_ => Unit.Default),
                this.WhenAnyValue(x => x.IsReadOnlyParticipant).Select(_ => Unit.Default),
                this.WhenAnyValue(x => x.TakesAttachments).Select(_ => Unit.Default),
                this.WhenAnyValue(x => x.IsAttached).Select(_ => Unit.Default),
                this.WhenAnyValue(x => x.HasTerminalMenu).Select(_ => Unit.Default))
            .Subscribe(_ => {
                this.RaisePropertyChanged(nameof(IAttachmentSink.CanAttach));
                this.RaisePropertyChanged(nameof(IAttachmentSink.AttachHint));
            })
            .DisposeWith(_disposables);

        // A paste stays in flight after the row is added. The note is already right; the button
        // waits until the channel will take another send. A terminal menu is the same: the channel
        // may still accept text, but that text would land in the menu.
        Observable.Merge(
                _input.WhenAnyValue(i => i.CanAcceptText).Select(_ => Unit.Default),
                _input.WhenAnyValue(i => i.CanDiscardQueued).Select(_ => Unit.Default),
                this.WhenAnyValue(x => x.HasTerminalMenu).Select(_ => Unit.Default))
            .Subscribe(_ => RefreshQueuedSend())
            .DisposeWith(_disposables);

        _queuedSendBusy.DisposeWith(_disposables);
        var canSend = Observable.CombineLatest(
            this.WhenAnyValue(x => x.ComposerText),
            _input.WhenAnyValue(i => i.CanAcceptText),
            this.WhenAnyValue(x => x.IsReadOnlyParticipant),
            this.WhenAnyValue(x => x.HasTerminalMenu),
            _queuedSendBusy,
            this.WhenAnyValue(x => x.HasSeed),
            Tray.WhenAnyValue(t => t.HasAttachments),
            this.WhenAnyValue(x => x.SendMode),
            // A topic mark needs the seed: the replay that brings it clears the chat, mark and all.
            (text, can, readOnly, menu, busy, seed, files, mode) => can && !readOnly && !menu && !busy
                && (files || !string.IsNullOrWhiteSpace(text)) && CanSendBeforeSeed && (seed || mode == ChatSendMode.Send));
        // The composer keeps whatever the user typed while the channel was deciding: only the
        // snapshot that was actually sent is cleared, and only once the channel commits it. The
        // edit count is what the text alone cannot say — an edit that lands back on the sent text
        // is still the user's own draft, not the snapshot.
        SendCommand = ReactiveCommand.CreateFromTask(async () => {
            // The mark goes in before the message goes out, so the message's echo lands after it.
            QueuedChatMessage? sent = null;
            // A retry carries the send on, so its echo counts as this send's.
            bool IsEcho(UserTurnItem turn) {
                for (var queued = sent; queued is not null; queued = queued.RetriedAs)
                    if (queued.EchoLine is { } line ? turn.Key?.Line == line : queued.Acknowledged && queued.MatchesEcho(turn.Text)) return true;
                return false;
            }
            ChatItemViewModel? opened = SendMode switch {
                ChatSendMode.NewTopic => Topics.Start(IsEcho),
                ChatSendMode.EndTopic => Topics.End(IsEcho),
                _ => null,
            };
            var edits = _composerEdits;
            SetComposerSendRejected(false);
            var outcome = await SendComposerAsync(ComposerText, includeTray: true, bypassRecall: false, onQueued: queued => sent = queued);
            // An edit since Send is a new draft, which the refusal no longer describes.
            if (outcome == ChatSendOutcome.Rejected && _composerEdits == edits) SetComposerSendRejected(true);
            if (outcome is ChatSendOutcome.Accepted or ChatSendOutcome.Unconfirmed) SendMode = ChatSendMode.Send;
            else if (opened is not null) Topics.Discard(opened);
        }, canSend);
        _disposables.Add(SendCommand);
        _canChooseSendMode = Observable.CombineLatest(SendCommand.CanExecute, this.WhenAnyValue(x => x.SendMode),
                (can, mode) => can || mode != ChatSendMode.Send)
            .ToProperty(this, x => x.CanChooseSendMode, initialValue: false)
            .DisposeWith(_disposables);
        SendCommand.IsExecuting
            .Subscribe(executing => {
                _sendCommandExecuting = executing;
                RefreshQueuedSend();
            })
            .DisposeWith(_disposables);

        // Only unchanged submitted or recalled text belongs to this row.
        SendQueuedCommand = ReactiveCommand.CreateFromTask<QueuedChatMessage>(async message => {
            if (_lifetimeToken.IsCancellationRequested || !AgentCanTakeQueuedNow
                || !message.CanSendNow || !_queuedMessages.Contains(message)) return;
            var ownsDraft = ComposerText == message.Text
                && (_composerEdits == _recallEdits || _composerEdits == message.ComposerEdits);
            _queuedMessages.Remove(message);
            _unechoed.Remove(message);
            if (ReferenceEquals(_lastSent, message)) _lastSent = null;
            RefreshQueue();
            _queuedSendBusy.OnNext(true);
            RefreshQueuedSend();
            ChatSendOutcome? outcome;
            QueuedChatMessage? replacement = null;
            try {
                outcome = await SendComposerAsync(
                    message.Text, includeTray: false, bypassRecall: true, ownsDraft: ownsDraft,
                    onQueued: row => {
                        replacement = row;
                        message.RetriedAs = row;
                        RetargetSuperseded(message, row);
                        _superseded.Add((message, row));
                    });
            } finally {
                // Teardown disposes this subject after cancelling the send. The await can resume
                // once that has happened, and OnNext on a disposed subject throws.
                if (!_lifetimeToken.IsCancellationRequested) {
                    _queuedSendBusy.OnNext(false);
                    RefreshQueuedSend();
                }
            }
            // A retry handed to the other lane took this row's text with it.
            if (_lifetimeToken.IsCancellationRequested || (replacement is not null && ReferenceEquals(replacement, _handedOff))) return;
            if (outcome is null or ChatSendOutcome.Rejected) {
                _superseded.RemoveAll(pair => ReferenceEquals(pair.Old, message));
                message.RetriedAs = null;
                if (replacement?.Acknowledged == true) {
                    message.Acknowledged = true;
                    message.ReleaseFiles();
                }
                else if (replacement is not null) RetargetSuperseded(replacement, message);
                RestoreQueuedRow(message);
            }
        });
        _disposables.Add(SendQueuedCommand);

        // Discarding stops tracking a message; it cannot recall one the agent may already have.
        // A row no server holds is this pane's alone to drop.
        DiscardQueuedCommand = ReactiveCommand.CreateFromTask<QueuedChatMessage>(async message => {
            if (!message.CanDiscard || _discardBusy || !_queuedMessages.Contains(message)) return;
            if (!message.IsServerHeld) {
                RetireDiscarded(message);
                return;
            }
            if (message.DispatchId is not { } id) return;
            var queueKey = _queueKey;
            _discardBusy = true;
            RefreshQueuedSend();
            try {
                var discarded = await _input.DiscardQueuedAsync(id, _lifetimeToken);
                if (_lifetimeToken.IsCancellationRequested) return;
                if (discarded is QueuedDiscard.Discarded or QueuedDiscard.Taken) {
                    if (_intakeNotice.Value is DiscardFailedNotice or DiscardHeldNotice) Notice(null);
                    if (discarded == QueuedDiscard.Taken) {
                        // One line is owed: the agent has this attempt, and those it replaced may never have arrived.
                        // Its line may have been read while the server answered; a delivered listing reads none.
                        if (message.EchoLine is null && _queueKey == queueKey) _takenUnechoed.Add(message);
                        foreach (var (old, _) in _superseded.Where(pair => ReferenceEquals(pair.Replacement, message)).ToList()) {
                            AbsorbSuperseded(old);
                            RetireDiscarded(old, restorePredecessors: false);
                        }
                    }
                    RetireDiscarded(message);
                } else if (_queueKey == queueKey) Notice(discarded == QueuedDiscard.Held ? DiscardHeldNotice : DiscardFailedNotice);
            } finally {
                _discardBusy = false;
                if (!_lifetimeToken.IsCancellationRequested) RefreshQueuedSend();
            }
        });
        _disposables.Add(DiscardQueuedCommand);

        InterruptCommand = ReactiveCommand.CreateFromTask(() => _input.InterruptAsync(_lifetimeToken), canInterrupt);
        _disposables.Add(InterruptCommand);

        OpenLinkCommand = ReactiveCommand.Create(openLink ?? (url => LinkPolicy.Open(_opener, url)));
        _disposables.Add(OpenLinkCommand);

        OpenAttachmentCommand = ReactiveCommand.Create<UserAttachment>(OpenAttachment);
        _disposables.Add(OpenAttachmentCommand);

        // A code block's command goes out the composer's own path rather than straight to the
        // channel, so it is queued, recalled and cleared exactly as a typed prompt is. Whatever
        // draft is sitting there is replaced, which is what putting it in the composer means.
        // A send that is still uploading has not reached the channel, so the channel still reports
        // it can take text: without the command's own executing state a code block could start a
        // second send over the same tray, and whichever upload lands first takes the chips while
        // the other send is refused.
        var canRun = Observable.CombineLatest(
            _input.WhenAnyValue(i => i.CanAcceptText),
            this.WhenAnyValue(x => x.IsReadOnlyParticipant),
            SendCommand.IsExecuting,
            _queuedSendBusy,
            (can, readOnly, sending, busy) => can && !readOnly && !sending && !busy);
        RunCodeCommand = ReactiveCommand.CreateFromTask<string>(async text => {
            ComposerText = text;
            await SendCommand.Execute();
        }, canRun);
        _disposables.Add(RunCodeCommand);

        _canSendText = Observable.CombineLatest(
                canRun,
                this.WhenAnyValue(x => x.HasTerminalMenu),
                this.WhenAnyValue(x => x.HasSeed),
                (run, menu, _) => run && !menu && CanSendBeforeSeed)
            .DistinctUntilChanged()
            .ToProperty(this, x => x.CanSendText, initialValue: false)
            .DisposeWith(_disposables);

        serverQueue?.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(ApplyServerQueue).DisposeWith(_disposables);
    }

    /// Reconcile pending server dispatches; only a transcript echo confirms an own send.
    void ApplyServerQueue(IReadOnlyList<QueuedInputItem> items) {
        var listed = new HashSet<Guid>();
        // A retry can precede its original's first listing. Match both attempts in send order.
        var attempts = Tracked.Concat(_superseded.Select(pair => pair.Old))
            .Distinct().OrderBy(q => q.SendOrder).ToList();
        foreach (var item in items.OrderBy(item => item.DispatchedAt)) {
            // Empty ids cannot distinguish dispatches or establish ownership. One its sender discarded is over, and
            // listed it would tell them to send again what they withdrew.
            if (item.DispatchId == Guid.Empty || _discardedDispatches.Contains(item.DispatchId)
             || AttachedAgentCopy.DiscardedBySender(item.DeliveryState, item.DeliveryReason)) continue;
            if (_senders?.HasReceipt(item.DispatchId) == true) {
                // The receipt can precede the first listing, but only an attempt present when
                // that message was observed can acquire its id. A later identical send cannot.
                if (_unboundReceipts.TryGetValue(item.DispatchId, out var candidates) && candidates.QueueKey == _queueKey) {
                    var received = candidates.Attempts.FirstOrDefault(q => attempts.Contains(q) && q.DispatchId is null
                        && !q.Acknowledged && SameSender(q, item) && q.MatchesText(item.Text));
                    if (received is not null) {
                        received.MarkQueued(item.DispatchId);
                        ConfirmAttributedDispatch(item.DispatchId, null);
                        _unboundReceipts.Remove(item.DispatchId);
                    }
                }
                continue;
            }
            if (!listed.Add(item.DispatchId)) continue;
            // Snapshots have no revision; listing a known own row must disable its retry.
            if (attempts.FirstOrDefault(q => q.DispatchId == item.DispatchId) is { } known) {
                known.SetDelivery(item.DeliveryState, item.DeliveryReason);
                if (!known.IsForeign) {
                    known.MarkQueued(item.DispatchId);
                    if (!known.Acknowledged && !Tracked.Contains(known)) _queuedMessages.Add(known);
                    NoteRefused(known);
                }
                continue;
            }
            var own = attempts.FirstOrDefault(q => q.DispatchId is null && !q.Acknowledged && SameSender(q, item) && q.MatchesText(item.Text));
            if (own is not null) {
                own.MarkQueued(item.DispatchId);
                own.SetDelivery(item.DeliveryState, item.DeliveryReason);
                if (!Tracked.Contains(own)) _queuedMessages.Add(own);
                NoteRefused(own);
            } else _queuedMessages.Add(QueuedChatMessage.FromServer(item));
        }
        // The server stops listing a message it listed with a state only once that message is over: credited to its
        // transcript row, superseded by the sender's next message, discarded, or ended with its process.
        // A delivered one also settles every attempt it replaced.
        foreach (var over in _queuedMessages.Where(q => q.DeliveryState is not null && q.DispatchId is { } id && !listed.Contains(id)).ToList()) {
            if (over is { IsDelivered: true, IsForeign: false, Acknowledged: false }) Acknowledge(over);
            RetireDiscarded(over, restorePredecessors: !over.IsDelivered);
        }
        foreach (var gone in _queuedMessages.Where(q => q is { IsForeign: true, DispatchId: { } id } && !listed.Contains(id)).ToList())
            _queuedMessages.Remove(gone);
        foreach (var own in _queuedMessages.Where(q => q is { IsForeign: false, DispatchId: { } id } && !listed.Contains(id)))
            own.MarkUnlisted();
        RefreshQueue();
    }

    static bool SameSender(QueuedChatMessage own, QueuedInputItem item) =>
        item.SenderUserId is { Length: > 0 } sender && own.SenderIdentity?.Owns(sender) == true;

    ReceiptCandidates CaptureReceiptCandidates() => new(_queueKey,
        Tracked.Concat(_superseded.Select(pair => pair.Old)).Distinct()
            .Where(q => q.DispatchId is null && !q.Acknowledged).OrderBy(q => q.SendOrder).ToArray());

    void OnSession(ChatSessionInfo info) {
        if (_isOwnedByCurrentUser != info.IsOwnedByCurrentUser) {
            _isOwnedByCurrentUser = info.IsOwnedByCurrentUser;
            this.RaisePropertyChanged(nameof(UserTitle));
        }
        ReadOnlyNotice = info.ReadOnlyNotice;
        IsReadOnlyParticipant = info.ReadOnlyNotice.Length > 0;
        IsAttached = info.IsAttached;
        ModInterrupts = info.ModInterrupts;
        TakesAttachments = info.TakesAttachments;
        _vendor = info.Vendor;
        _root = info.Root;
        _rootSubject.OnNext(info.Root);
        VendorLabel = HostedHarnessCatalog.LabelFor(_options, info.Vendor);
        _labelledSession = info;
        RefreshModelLabel();
        ApplyAccount(info);
        var wasNotResumed = NotResumed;
        var previousInterruption = _interruption;
        _status = info.Status;
        _interruption = info.Interruption;
        if (wasNotResumed != NotResumed || NotResumed && previousInterruption != _interruption) RaisePhaseNote();
        var writerDone = info is { Ended: true, WriterDone: true };
        if (writerDone && !_writerDone) _settleEpoch++;
        _writerDone = writerDone;
        if (_ended != info.Ended) {
            _ended = info.Ended;
            foreach (var call in Topics.Everything().OfType<ToolGroupItem>().SelectMany(static group => group.Calls).Where(static call => !call.IsSettled))
                call.SessionOver = _ended;
            RaisePhaseNote();
        }
        if (_launchPromptUnconfirmed != (info.LaunchPromptUnconfirmed == true)) {
            _launchPromptUnconfirmed = info.LaunchPromptUnconfirmed == true;
            RaisePhaseNote();
            RefreshActivityNote();
        }
        _waitsOnUser = info.WaitsOnUser;
        if (info.Ended)
            foreach (var queued in Tracked.Where(q => !q.IsForeign)) queued.MarkUnconfirmed();
        _awaitingInput = info.AwaitingInput;
        _turnAttested = info.TurnAttested == true;
        _liveSubagents = info.LiveSubagents;
        _daemonWorkingSince = info.WorkingSince;
        if (!_feedReleased) _runs.SessionOver = info.Ended;
        _planActivity?.SessionOver = info.Ended;
        AgentTasks.SessionOver = info.Ended;
        // A foreign row is the server's answer for one session. Moving to another — or to none,
        // where no snapshot can ever arrive to retire it — leaves nothing to keep it honest.
        if (info.FeedKey != _queueKey) {
            if (info.FeedKey is null) ReadingFeedChanging?.Invoke();
            _queueKey = info.FeedKey;
            if (_queueKey is not null && _queueKey == _feedKey) ReadingRowsReady?.Invoke();
            foreach (var foreign in _queuedMessages.Where(q => q.IsForeign).ToList()) _queuedMessages.Remove(foreign);
        }
        var switched = _openFeed is not null && info.FeedKey is { } key && key != _feedKey;
        if (switched) SwitchFeed(info.FeedKey!, _openFeed!);
        var signedOut = info.SignInRequired == true;
        if (signedOut != _signedOut) (_signInRestorePending, _signInRestored) = (signedOut, false);
        _signedOut = signedOut;
        RestoreLapsedMessage();
        ApplyTerminalMenu(info.UsageLimit, info.TerminalDialog);
        RefreshActivityNote();
        if (!switched) RefreshQueue();
        UpdateTicking();
    }

    /// The tick drives the elapsed-time note, the pickup check, the runs' clocks and a polled feed's
    /// reads; only the reads can still change once the session has ended. A remote session's feed
    /// signals its own reads. A feed whose writer is never reported done, such as a subagent's,
    /// keeps its cadence.
    void UpdateTicking() {
        if (_timer is not { } timer) return;
        var wanted = !_ended
            || _lease is { Feed: not RemoteTranscriptFeed }
                && (!_writerDone || Volatile.Read(ref _settledEpoch) != _settleEpoch);
        if (wanted == _ticking) return;
        _ticking = wanted;
        var period = wanted ? PollInterval : Timeout.InfiniteTimeSpan;
        timer.Change(period, period);
    }

    internal bool IsTickingForTesting => _ticking;

    void ApplyAccount(ChatSessionInfo info) {
        var directory = info.AccountDirectory;
        var fallback  = string.IsNullOrWhiteSpace(info.AccountLabel) && directory is not null ? AccountRows.LastSegment(directory) : info.AccountLabel;
        var source    = (info.AccountId, fallback);
        // A new account must not show the previous one's bars while its row arrives, so the launch label stands
        // until then. The same account keeps its bars: a relabel is an ordinary pipeline change.
        if (!_tracksAccountReadings || info.AccountId is null || info.AccountId != _accountSources.Value.Id) SetAccountStrip(new(fallback, null));
        AccountVendor = info.Vendor;
        AccountDirectory = directory;
        ShowsAccountStrip = directory is not null
            && (string.Equals(info.Vendor, HarnessId.Claude.VendorId, StringComparison.OrdinalIgnoreCase)
             || string.Equals(info.Vendor, HarnessId.Codex.VendorId, StringComparison.OrdinalIgnoreCase));
        if (_tracksAccountReadings) _accountSources.OnNext(source);
    }

    /// A panel command such as /status writes nothing to the transcript, so the panel opening
    /// right after it at an idle prompt is the only receipt it leaves. Any later send, or one
    /// made mid-turn, could be what the dialog answers instead.
    void RetireCommandThatOpened() {
        var latest = Tracked.FirstOrDefault(q => !q.IsForeign && q.SendOrder == _nextSendOrder);
        if (latest is { Acknowledged: false, SentIdle: true, IsSlashCommand: true }) Acknowledge(latest);
    }

    /// A hook-driven card already asks the same question as the dialog it raised, so the screen's
    /// copy stays out of the way while one is pending.
    void ApplyTerminalMenu(UsageLimitNoticeDto? limit, TerminalDialogDto? dialog) {
        var question = UsageLimitNoticeDto.IsQuestion(limit);
        // Claude's own sign-in picker is answered by the daemon, so the card stands in for the dialog it raises.
        var signIn = _signedOut && !question && !_ended;
        TrackCoveredDialog(dialog);
        var shown = !question && !signIn && dialog is not null && !HasPendingCards && _coveredDialog is null;
        if (Equals(_usageLimit, limit) && Equals(_terminalDialog, dialog) && _terminalDialogShown == shown && _signInShown == signIn) return;
        var wasSignIn = _signInShown;
        _signInShown = signIn;
        // Cursor redraws and pending cards hiding the dialog do not make a new menu. Keep an
        // answered menu closed until the underlying menu changes or leaves the screen.
        var sameMenu = question
            ? Equals(_usageLimit, limit)
            : signIn ? wasSignIn
            : dialog is not null && !wasSignIn && _terminalDialog is { } previous && SameDialog(previous, dialog);
        if (dialog is not null && _terminalDialog is null) RetireCommandThatOpened();
        _usageLimit = limit;
        _terminalDialog = dialog;
        _terminalDialogShown = shown;
        foreach (var old in _terminalMenuChoices) old.Choose.Dispose();
        _terminalMenuClose?.Choose.Dispose();
        TerminalMenuChoiceViewModel? close = null;
        if (!sameMenu) {
            _terminalMenuGeneration++;
            SetTerminalMenuChoiceTaken(false);
        }
        TerminalMenuError = "";
        List<(string Label, byte[] Keys)> choices = [];
        (TerminalMenuTitle, TerminalMenuHeading, TerminalMenuSummary, TerminalMenuPrompt, TerminalMenuScreen, TerminalMenuHint) =
            ("", "", "", "", "", "");
        if (question) {
            TerminalMenuSummary = limit!.Summary;
            TerminalMenuPrompt = limit.Prompt;
            TerminalMenuHint = "Choose how to handle the usage limit. The chat continues once you do.";
            choices = limit.Options.Where(o => o.Index is >= 1 and <= 9)
                .Select(o => (o.Label, new[] { (byte)('0' + o.Index) })).ToList();
        } else if (signIn) {
            TerminalMenuTitle = "Sign in to Claude";
            TerminalMenuSummary = SignInSummary();
            TerminalMenuHint = _input.CanSendKeys
                ? "Claude opens the subscription sign-in in your browser and carries on here once it succeeds."
                : "Type /login in the agent's terminal to sign in. Then send the message again.";
        } else if (shown && !_input.CanSendKeys) {
            // This channel cannot type into the dialog, so the card sends the viewer to the terminal.
            TerminalMenuTitle = "Waiting for you in Terminal";
            TerminalMenuHint = "Answer the dialog in the agent's terminal. The chat continues once it closes.";
            TerminalMenuScreen = dialog!.Screen;
        } else if (shown) {
            TerminalMenuTitle = "Waiting for you in Terminal";
            TerminalMenuHint = "Answer the terminal dialog first";
            if (dialog!.Options.Count > 0) {
                TerminalMenuHeading = dialog.Heading;
                TerminalMenuSummary = dialog.Body;
                choices = dialog.Options
                    .Select((label, i) => (label, TerminalInputEncoder.ChooseMenuOption(dialog.Selected, i))).ToList();
            } else {
                TerminalMenuScreen = dialog.Screen;
                close = TerminalMenuChoice("Close", [0x1b]);
            }
        }
        HasTerminalMenu = question || dialog is not null || signIn;
        ShowsTerminalMenu = question || shown || signIn;
        TerminalMenuChoices = signIn && _input.CanSendKeys
            ? [SignInChoice()]
            : choices.Select(choice => TerminalMenuChoice(choice.Label, choice.Keys)).ToList();
        TerminalMenuClose = close;
    }

    string SignInSummary() => _signInRestored
        ? "Claude's sign-in has lapsed, so the agent stopped before it read your message. The message is back in the composer."
        : "Claude's sign-in has lapsed, so the agent stopped before it read your message.";

    /// A lapsed sign-in stopped the agent before it read the message, so the message comes back to the composer
    /// for the user to send again once Claude is signed in. A send the transcript has not echoed is the one the lapse
    /// stopped; otherwise it is the transcript's newest input, so the restore waits until the history has loaded.
    /// A send still in flight holds its text in the composer until it settles, so the restore waits for that too.
    /// A restored send leaves the queue, as a refused one does: its resend is the attempt the echo settles.
    void RestoreLapsedMessage() {
        if (!_signInRestorePending || _sending is not null) return;
        _unechoed.RemoveAll(q => q.Acknowledged);
        var send = _unechoed.LastOrDefault();
        var lost = send?.Text ?? _history.Latest;
        if (lost is null) return;
        _signInRestorePending = false;
        _signInRestored = string.IsNullOrWhiteSpace(ComposerText) && Tray.Count == 0;
        if (!_signInRestored) return;
        ComposerText = lost;
        if (send is not null) {
            if (Tray.Count == 0 && send.Files.Count > 0) Tray.AddAll(send.Files);
            RetireDiscarded(send, restorePredecessors: false);
        }
        if (_signInShown) TerminalMenuSummary = SignInSummary();
    }

    TerminalMenuChoiceViewModel TerminalMenuChoice(string label, byte[] keys) =>
        TerminalMenuChoice(label, ct => _input.SendKeysAsync(keys, ct), "The terminal is not attached, so that choice was not sent.");

    /// The daemon types the sign-in only for what the agent's screen asks for, so the choice is a request, not keys.
    TerminalMenuChoiceViewModel SignInChoice() =>
        TerminalMenuChoice("Sign in to Claude", _input.ConfirmSignInAsync,
            "kcap could not confirm that sign-in started. If the agent's terminal still asks you to sign in, try again.");

    TerminalMenuChoiceViewModel TerminalMenuChoice(string label, Func<CancellationToken, Task<bool>> send, string failure) =>
        new(label, ReactiveCommand.CreateFromTask(
            () => ChooseTerminalMenuAsync(send, failure),
            this.WhenAnyValue(x => x.TerminalMenuChoicesOpen)));

    static bool SameDialog(TerminalDialogDto a, TerminalDialogDto b) =>
        a.Heading == b.Heading && a.Options.SequenceEqual(b.Options);

    /// A dialog a card covered stays hidden after the card goes, until it changes, leaves the
    /// screen, or outlasts the grace.
    void TrackCoveredDialog(TerminalDialogDto? dialog) {
        if (_coveredDialog is { } covered && (dialog is null || !SameDialog(covered, dialog))) {
            _coveredDialog = null;
            _coverReleasing = false;
            _coverGeneration++;
        }
        if (dialog is null) return;
        if (HasPendingCards) {
            _coveredDialog = dialog;
            if (_coverReleasing) { _coverReleasing = false; _coverGeneration++; }
        } else if (_coveredDialog is not null && !_coverReleasing) {
            _coverReleasing = true;
            _ = ReleaseCoveredDialogAsync(++_coverGeneration);
        }
    }

    async Task ReleaseCoveredDialogAsync(int generation) {
        try { await Task.Delay(CoveredDialogGrace, _time, _lifetimeToken); }
        catch (OperationCanceledException) { return; }
        if (generation != _coverGeneration) return;
        _coveredDialog = null;
        _coverReleasing = false;
        ApplyTerminalMenu(_usageLimit, _terminalDialog);
    }

    void SetTerminalMenuChoiceTaken(bool taken) {
        if (_terminalMenuChoiceTaken == taken) return;
        _terminalMenuChoiceTaken = taken;
        this.RaisePropertyChanged(nameof(TerminalMenuChoicesOpen));
    }

    // The keys are written before the menu leaves the screen, so another click would land on
    // the next prompt. A failed send is the only reason to try the same menu again.
    async Task ChooseTerminalMenuAsync(Func<CancellationToken, Task<bool>> send, string failure) {
        if (_terminalMenuChoiceTaken) return;
        var generation = _terminalMenuGeneration;
        SetTerminalMenuChoiceTaken(true);
        TerminalMenuError = "";
        var sent = await send(_lifetimeToken);
        if (sent || _lifetimeToken.IsCancellationRequested || generation != _terminalMenuGeneration) return;
        TerminalMenuError = failure;
        SetTerminalMenuChoiceTaken(false);
    }

    void SwitchFeed(string key, Func<string, IChatTranscriptFeed> open) {
        // A released tab's runs belong to the monitor that took its feed; this tab reads nothing more.
        if (_feedReleased) return;
        ReadingFeedChanging?.Invoke();
        _readingFeedReady = _readingInvalidated = false;
        ReadingSourceStamp = null;
        _readingFeedSubject = null;
        ResetSelectionFeed();
        Topics.Reset(key);
        Bookmarks.Reset(key);
        HasProgressiveDisclosureMarks = false;
        _items.Clear();
        // A recall on screen gives way to the draft it replaced, or that draft would be stranded.
        var restore = _history.IsShowing(Recallable()) ? _history.TakeDraft() : null;
        _history.Clear();
        if (restore is not null) ComposerText = restore;
        _literalInputHistory.Clear();
        _unechoed.Clear();
        _superseded.Clear();
        _takenUnechoed.Clear();
        _pendingTools.Clear();
        _settledTools.Clear();
        _questionAsks.Clear();
        _orphanResults.Clear();
        _openGroup = null;
        _openShell = null;
        _liveRow = null;
        _finishedReplies.Clear();
        _marked.Clear();
        _runs.Clear();
        _planActivity?.StartFeed(key);
        _wakeUpActivity.Clear();
        ClearAgentTasks();
        _senders?.Clear();
        _observedReceipts.Clear();
        _unboundReceipts.Clear();
        _feedKey = key;
        _settleEpoch++;
        var previous = _lease;
        _lease = new FeedLease(open(key), Interlocked.Increment(ref _generation), SignalFeedRead);
        ReadingRowsReady?.Invoke();
        _runs.KeepsHistory = _lease.Feed is RemoteTranscriptFeed;
        HasSeed = false;
        previous?.Dispose();
        Reclaimer?.Released(_feedLines);
        _feedLines = 0;
        UnloadedEvents = 0;
        RebaseQueuedMessages(CurrentOffset);
        _failureNote = null;
        var wasWaiting = _phase == ChatTabPhase.Waiting;
        Phase = ChatTabPhase.Waiting;
        // The rows are gone, so the view has to re-read what stands in for them even when the phase
        // is unchanged — and only then, since the setter itself raises the note on a real change.
        if (wasWaiting) RaisePhaseNote();
        SyncPendingCardItems();
        OnTick();
        UpdateTicking();
    }

    void RebaseQueuedMessages(long? offset) {
        _inputGeneration++;
        foreach (var queued in Tracked.Where(q => !q.IsForeign)) queued.Rebase(_inputGeneration, offset);
        foreach (var (old, replacement) in _superseded) {
            old.Rebase(_inputGeneration, offset);
            replacement.Rebase(_inputGeneration, offset);
        }
        foreach (var taken in _takenUnechoed) taken.Rebase(_inputGeneration, offset);
        RefreshQueue();
    }

    void ClearSentDraft(QueuedChatMessage queued) {
        if (_composerEdits == queued.ComposerEdits && ComposerText == queued.Text) ComposerText = DraftAfterSending(queued.Text);
    }

    /// The stashed draft goes back in the box, unless it is the very text that went out.
    string DraftAfterSending(string sent) {
        var draft = _history.TakeDraft();
        return string.Equals(draft, sent, StringComparison.Ordinal) ? "" : draft;
    }

    /// The history dies with the tab, so its stash goes to the store: as the draft itself when the
    /// box only shows a recall, beside the draft when the box holds other text of the user's own.
    /// Either write takes a new revision, so a send settling after teardown cannot clear it.
    void PreserveStash() {
        if (_drafts is null) return;
        if (_history.IsShowing(Recallable())) _drafts.Set(_origin, _agentId, _history.TakeDraft());
        else _drafts.SetStash(_origin, _agentId, _history.TakeDraft());
    }

    /// A daemon refusal arrives after the hub has already taken the send, which is when the composer
    /// was cleared. A reason written as a sentence is one the sender can resend. The text and chips
    /// go back only when the composer and the tray are both empty, and the row drops once they are.
    /// Text the user typed again is a new draft, even when it reads the same. A token stays a notice.
    void NoteRefused(QueuedChatMessage message) {
        if (message.IsForeign || message.Acknowledged || message.DeliveryState != "rejected" || message.RefusalNoted) return;
        if (message.DeliveryReason is not { Length: > 0 } reason || !reason.Contains(' ')) return;
        message.RefusalNoted = true;
        var owned = ComposerText.Length == 0 && Tray.Count == 0;
        if (owned && message.Text.Length > 0) ComposerText = message.Text;
        if (owned && message.Files.Count > 0) Tray.AddAll(message.Files);
        Notice(message.DeliveryNote ?? AttachedAgentCopy.SendAgain);
        if (owned) RetireDiscarded(message);
    }

    void RestoreQueuedRow(QueuedChatMessage message, bool isPredecessor = false) {
        if (message.Acknowledged) return;
        if (!_queuedMessages.Contains(message)) {
            var next = isPredecessor ? _queuedMessages.FirstOrDefault(q => !q.IsForeign && q.SendOrder > message.SendOrder) : null;
            if (next is null) _queuedMessages.Add(message);
            else _queuedMessages.Insert(_queuedMessages.IndexOf(next), message);
        }
        if (!_unechoed.Contains(message)) {
            var next = isPredecessor ? _unechoed.FindIndex(q => q.SendOrder > message.SendOrder) : -1;
            if (next < 0) _unechoed.Add(message);
            else _unechoed.Insert(next, message);
        }
        if (!isPredecessor) _lastSent ??= message;
        RefreshQueue();
    }

    void RetireDiscarded(QueuedChatMessage message, bool restorePredecessors = true) {
        var predecessors = !restorePredecessors ? [] : _superseded
            .Where(pair => ReferenceEquals(pair.Replacement, message) && !pair.Old.Acknowledged)
            .Select(pair => pair.Old).Distinct().OrderBy(q => q.SendOrder).ToArray();
        if (message.DispatchId is { } id) {
            _discardedDispatches.Add(id);
            _queuedMessages.RemoveAll(_queuedMessages.Where(q => q.DispatchId == id).ToList());
        }
        _queuedMessages.Remove(message);
        _unechoed.Remove(message);
        _superseded.RemoveAll(pair => ReferenceEquals(pair.Old, message) || ReferenceEquals(pair.Replacement, message));
        if (ReferenceEquals(_lastSent, message)) _lastSent = null;
        foreach (var predecessor in predecessors) {
            _queuedMessages.Remove(predecessor);
            _unechoed.Remove(predecessor);
            RestoreQueuedRow(predecessor, isPredecessor: true);
        }
        RefreshQueue();
    }

    void Acknowledge(QueuedChatMessage queued) {
        queued.Acknowledged = true;
        queued.ReleaseFiles();
        _queuedMessages.Remove(queued);
        ConfirmDelivery(queued);
    }

    // Text alone cannot distinguish a retry from its predecessor. The server's attribution
    // identifies the dispatch whose transcript receipt it actually matched.
    void ConfirmAttributedDispatch(Guid dispatchId, SenderLabel? label) {
        var attempts = Tracked.Concat(_superseded.Select(pair => pair.Old)).Distinct()
            .Where(queued => queued.DispatchId == dispatchId).ToArray();
        if (attempts.Length == 0 && label is not null && _observedReceipts.TryGetValue(label, out var candidates)
            && candidates.Attempts.Length > 0) _unboundReceipts.TryAdd(dispatchId, candidates);
        foreach (var queued in attempts) {
            if (!queued.Acknowledged) Acknowledge(queued);
            AbsorbSuperseded(queued);
        }
        RefreshQueue();
    }

    // Every predecessor follows the newest retry's ordering and transcript boundary. On refusal,
    // only surviving links return to the previous attempt; an echo already consumed stays consumed.
    void RetargetSuperseded(QueuedChatMessage previous, QueuedChatMessage replacement) {
        for (var i = 0; i < _superseded.Count; i++) {
            var pair = _superseded[i];
            if (ReferenceEquals(pair.Replacement, previous)) _superseded[i] = (pair.Old, replacement);
        }
    }

    // A server-held retry cannot claim its known predecessor's delayed echo. Otherwise the
    // replacement owns the first eligible echo; the predecessor absorbs a further copy only
    // when no later send can claim it. Transcript offsets cannot identify a dispatch.
    bool TakeSupersededEcho(string text, long offset) {
        for (var i = 0; i < _superseded.Count; i++) {
            var (old, replacement) = _superseded[i];
            if (old.Acknowledged || !old.Matches(text, _inputGeneration, offset)) continue;
            if (replacement.Baseline is { } fence && offset < fence) {
                AbsorbSuperseded(old);
                return true;
            }
            // A known server predecessor can echo after its removal snapshot and after a
            // retry was queued. That echo cannot prove delivery of a retry the server still holds.
            if (old.DispatchId is not null && replacement.IsServerHeld) {
                old.EchoLine = offset;
                Acknowledge(old);
                AbsorbSuperseded(old);
                return true;
            }
            if (!replacement.Acknowledged && Tracked.Contains(replacement)
                && replacement.Matches(text, _inputGeneration, offset)) {
                replacement.EchoLine = offset;
                Acknowledge(replacement);
                return true;
            }
            if (replacement.Acknowledged) {
                if (ClaimEchoForLaterSend(replacement, text, offset)) return true;
                AbsorbSuperseded(old);
                return true;
            }
        }
        return false;
    }

    // The earliest send handed to the channel after the replacement owns this line.
    // A row already queued before that resend keeps waiting.
    bool ClaimEchoForLaterSend(QueuedChatMessage replacement, string text, long offset) {
        QueuedChatMessage? earliest = null;
        foreach (var queued in Tracked) {
            if (queued.Acknowledged || queued.IsForeign || queued.SendOrder <= replacement.SendOrder) continue;
            if (!queued.Matches(text, _inputGeneration, offset)) continue;
            if (earliest is null || queued.SendOrder < earliest.SendOrder) earliest = queued;
        }
        if (earliest is null) return false;
        earliest.EchoLine = offset;
        Acknowledge(earliest);
        return true;
    }

    // Lines arrive in send order, so a send still waiting that went out first owns this one.
    bool TakeTakenEcho(string text, long offset) {
        if (_takenUnechoed.Where(q => q.Matches(text, _inputGeneration, offset)).MinBy(q => q.SendOrder) is not { } taken) return false;
        bool Earlier(QueuedChatMessage q) => !q.Acknowledged && q.SendOrder < taken.SendOrder && q.Matches(text, _inputGeneration, offset);
        if (Tracked.Any(q => !q.IsForeign && Earlier(q)) || _superseded.Any(pair => Earlier(pair.Old) || Earlier(pair.Replacement))) return false;
        _takenUnechoed.Remove(taken);
        // Not Acknowledge: the row has left the tray, and the composer may hold a new draft.
        taken.EchoLine = offset;
        taken.Acknowledged = true;
        return true;
    }

    void AbsorbSuperseded(QueuedChatMessage old) {
        old.Acknowledged = true;
        old.ReleaseFiles();
        _superseded.RemoveAll(pair => ReferenceEquals(pair.Old, old));
    }

    async Task<ChatSendOutcome?> SendComposerAsync(string snapshot, bool includeTray, bool bypassRecall, bool ownsDraft = true, Action<QueuedChatMessage>? onQueued = null) {
        var edits = _composerEdits;
        // An unchanged recall is already queued; typing the same words is a separate send.
        if (!bypassRecall) {
            var already = edits == _recallEdits
                ? _queuedMessages.FirstOrDefault(q =>
                    q is { IsForeign: false, Acknowledged: false, AttachmentIds.Count: 0 } && q.MatchesText(snapshot))
                : null;
            if (already is not null && Tray.Snapshot().Count == 0) {
                if (_composerEdits == edits && ComposerText == snapshot) ComposerText = DraftAfterSending(snapshot);
                return null;
            }
        }
        var draftRevision = ownsDraft ? _drafts?.Revision(_origin, _agentId) ?? 0 : 0;
        var files = includeTray ? Tray.Snapshot() : [];
        if (files.Count > 0 && !CanSendAttachments) { Notice(SendAttachmentsHint); return null; }
        IReadOnlyList<string> ids = [];
        if (files.Count > 0) {
            // The bytes have to be on the server before the prompt names them: a prompt that
            // arrives first points the agent at ids the store has never seen.
            UploadingFiles = files.Count;
            UploadOutcome upload;
            try { upload = await _uploader.UploadAsync(files, _lifetimeToken); }
            catch (OperationCanceledException) { return null; }
            finally { UploadingFiles = 0; }
            if (_lifetimeToken.IsCancellationRequested) return null;
            if (upload.Kind != UploadKind.Uploaded) {
                Notice(upload.Kind == UploadKind.Unauthorized ? "sign in to attach files" : upload.FailureText);
                return null;
            }
            ids = upload.Ids;
            // Re-asked after the upload: the window is long enough for the session to end or the
            // daemon to drop the capability, and the channel would otherwise refuse the send with
            // the chips still staged and nothing said about them.
            if (!CanSendAttachments) {
                Notice(SendAttachmentsHint ?? LocalFrameChatInput.AttachmentsRefused);
                return null;
            }
        }
        // The upload can finish after the menu is on screen. The text would be typed into
        // that menu, so the draft and the chips stay where they are. Or after the pane moved to a
        // feed not yet seeded, or the input gate shut; the draft waits for Send to open again.
        if (HasTerminalMenu || IsReadOnlyParticipant || !_input.CanAcceptText || !CanSendBeforeSeed) return null;
        var chipIds = files.Select(f => f.Id).ToList();
        var sender = _input.SenderIdentity;
        var queued = new QueuedChatMessage(snapshot, ownsDraft ? edits : -1, _inputGeneration, CurrentOffset, chipIds) {
            SendOrder = ++_nextSendOrder,
            SentIdle = AgentIsIdle && _awaitingInput == true && !HasTerminalMenu,
            SawIdle = AgentIsIdle,
            SenderIdentity = sender is null ? null : sender with { Ids = sender.Ids.ToArray() },
            Files = files,
        };
        if (!queued.HasBaseline) Interlocked.Increment(ref _baselineVersion);
        _lastSent = queued;
        _sending = queued;
        _unechoed.Add(queued);
        if (_unechoed.Count > ComposerHistory.Capacity) _unechoed.RemoveAt(0);
        onQueued?.Invoke(queued);
        var delivered = _sessionId is { Length: > 0 } sid ? InputSending?.Invoke(sid) : null;
        ChatSendOutcome outcome;
        try { outcome = await _input.SendAsync(snapshot, ids, _lifetimeToken); }
        catch (OperationCanceledException) { outcome = ChatSendOutcome.Unconfirmed; }
        catch (Exception ex) {
            LogOnce($"send: {ex.Message}");
            outcome = ChatSendOutcome.Unconfirmed;
        }
        finally { _sending = null; }
        if (_lifetimeToken.IsCancellationRequested || ReferenceEquals(queued, _handedOff)) {
            // The tab is gone, or the send went back to the composer on the session's other lane, so nothing else
            // will clear the stored copy of a delivered prompt.
            if (outcome == ChatSendOutcome.Accepted) {
                _drafts?.ClearDelivered(draftRevision);
                delivered?.Invoke();
            }
            return outcome;
        }
        if (outcome == ChatSendOutcome.Rejected) _unechoed.Remove(queued);
        else TurnSubmitted?.Invoke();
        var waits = !queued.Acknowledged && outcome switch {
            ChatSendOutcome.Accepted    => _openFeed is not null,
            ChatSendOutcome.Unconfirmed => true,
            _                           => false,
        };
        if (waits) {
            if (outcome == ChatSendOutcome.Unconfirmed) queued.MarkUnconfirmed();
            _queuedMessages.Add(queued);
        }
        RefreshQueue();
        if (outcome == ChatSendOutcome.Accepted) {
            ClearSentDraft(queued);
            Tray.RemoveAll(chipIds);
            delivered?.Invoke();
        }
        if (queued.Acknowledged) ConfirmDelivery(queued);
        RestoreLapsedMessage();
        return outcome;
    }

    bool _resubmitting;

    /// An idle agent that has not echoed a send may have taken its Enter as a newline, as a large
    /// paste still arriving does: Enter is pressed once more, then the row is marked not picked up
    /// rather than left waiting. The clock runs only while the agent is not working, so a send
    /// queued behind a turn waits for that turn first. A row a turn has started after is left
    /// waiting: its Enter landed, and another would submit whatever is typed in the terminal.
    void CheckPickup() {
        var idle = !_ended && _status == "Running" && !AgentAttention.IsWorking(_status, _awaitingInput)
            && !HasTerminalMenu && !IsReadOnlyParticipant && _input.CanResubmit && _sending is null;
        var now = _time.GetTimestamp();
        var resubmit = false;
        var notPickedUp = false;
        foreach (var queued in _queuedMessages) {
            if (queued.IsForeign || queued.Acknowledged || queued.IsUnconfirmed || queued.IsServerHeld || queued.IsNotPickedUp || queued.TurnSeen) continue;
            if (!idle) { queued.IdleSince = null; continue; }
            if (queued.IdleSince is not { } since) { queued.IdleSince = now; continue; }
            if (_time.GetElapsedTime(since, now) < PickupWait) continue;
            if (queued.Resubmitted) {
                queued.MarkNotPickedUp();
                notPickedUp = true;
                continue;
            }
            queued.Resubmitted = true;
            queued.IdleSince = now;
            // Files go through the daemon, which presses its own Enter, not this paste's.
            resubmit |= queued.AttachmentIds.Count == 0;
        }
        if (notPickedUp) SyncQueueViews();
        if (resubmit && !_resubmitting) _ = ResubmitAsync();
    }

    async Task ResubmitAsync() {
        _resubmitting = true;
        try { await _input.ResubmitAsync(_lifetimeToken); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LogOnce($"resubmit: {ex.Message}"); }
        finally { _resubmitting = false; }
    }

    void ConfirmDelivery(QueuedChatMessage queued) {
        if (ReferenceEquals(queued, _lastSent)) _input.ConfirmLastSend();
        ClearSentDraft(queued);
        Tray.RemoveAll(queued.AttachmentIds);
    }

    /// The one surface every intake source hands its result to.
    public IAttachmentSink Attachments => this;

    /// Staging stops while a terminal menu is up: the message the files would go with cannot be
    /// written until the menu closes. Files already staged stay and go with that message.
    bool IAttachmentSink.CanAttach => CanSendAttachments && !HasTerminalMenu;
    string? IAttachmentSink.AttachHint => CanSendAttachments && HasTerminalMenu ? TerminalMenuAttachHint : SendAttachmentsHint;

    internal const string TerminalMenuAttachHint = "answer the terminal dialog first";

    string NotAttachedNotice(IReadOnlyList<StagedAttachment> files) {
        var (what, them) = files.Count == 1 ? ($"`{files[0].FileName}` was not attached", "it") : ($"{files.Count} files were not attached", "them");
        return CanSendAttachments && HasTerminalMenu
            ? $"{what} because a terminal dialog opened. Add {them} again once it closes"
            : $"{what}: {SendAttachmentsHint ?? LocalFrameChatInput.AttachmentsRefused}";
    }

    bool CanSendAttachments => _input.CanAttach && !IsReadOnlyParticipant && TakesAttachments;
    string? SendAttachmentsHint => TakesAttachments ? _input.AttachHint : IsAttached ? AttachedAgentCopy.NoFiles : NoAttachmentsHint;
    int IAttachmentSink.FreeSlots => Tray.FreeSlots;

    void IAttachmentSink.Accept(IntakeResult result) {
        // Each source checks the gate when it starts, but a read can outlast it: a picker still open
        // when a terminal menu appears stages nothing and says so.
        if (result.Accepted.Count > 0 && !Attachments.CanAttach) {
            Notice(RefusalNotice.Render(result.Refused) is { } others
                ? $"{NotAttachedNotice(result.Accepted)}; {others}"
                : NotAttachedNotice(result.Accepted));
            return;
        }
        var refused = Tray.AddAll(result.Accepted).Concat(result.Refused).ToList();
        Notice(RefusalNotice.Render(refused));
    }

    void SignalFeedRead(FeedLease lease) {
        Interlocked.Exchange(ref lease.Pending, 1);
        if (Interlocked.Exchange(ref lease.WakePosted, 1) != 0) return;
        Dispatcher.UIThread.Post(() => {
            Volatile.Write(ref lease.WakePosted, 0);
            if (ReferenceEquals(lease, _lease)) OnTick();
        });
    }

    void OnTick() {
        if (!Dispatcher.UIThread.CheckAccess()) {
            Dispatcher.UIThread.Post(OnTick);
            return;
        }
        if (_lifetimeToken.IsCancellationRequested) return;
        UpdateTicking();
        RefreshActivityNote();
        CheckPickup();
        _runs.Tick();
        if (_lease is not { } lease) return;
        // A settled poll reads nothing new, and a failure there would stand with no tick left to retry it.
        if ((lease.Feed is RemoteTranscriptFeed || !_ticking) && Volatile.Read(ref lease.Pending) == 0) return;
        if (Interlocked.CompareExchange(ref _readInFlight, 1, 0) != 0) return;
        Interlocked.Exchange(ref lease.Pending, 0);
        _pendingRead = ReadAndApplyAsync(lease, _settleEpoch);
    }

    async Task ReadAndApplyAsync(FeedLease lease, int settleEpoch) {
        var baselineVersion = Volatile.Read(ref _baselineVersion);
        var inputGeneration = _inputGeneration;
        // An empty read can be the older pages reaching the session's start, which seeds the runs.
        var canSkipEmpty = Phase == ChatTabPhase.Reading && _failureNote is null
            && Tracked.All(queued => queued.IsForeign || queued.HasBaseline)
            && (_runs.Seeded || lease.Feed is not RemoteTranscriptFeed);
        try {
            var read = lease.Feed is RemoteTranscriptFeed
                ? lease.Feed.ReadAppended()
                : await Task.Run(lease.Feed.ReadAppended).ConfigureAwait(false);
            if (read.Older.Count > 0) Volatile.Write(ref _preparingOlder, true);
            if (read.Status != FeedStatus.Failed) Volatile.Write(ref _settledEpoch, settleEpoch);
            if (canSkipEmpty && read is { Status: FeedStatus.Ok, Lines.Count: 0, Runs.Count: 0, Older.Count: 0 }
                && (read.CopyRevision is not { } access || access == Volatile.Read(ref _selectionAccess))
                && (read.Earlier ?? 0) == Volatile.Read(ref _unloadedEvents)
                && (ReadingPositions is null
                    || !ReadingAccessRevoked && !_readingInvalidated && (read.SourceStamp is null || read.SourceStamp == ReadingSourceStamp))
                && baselineVersion == Volatile.Read(ref _baselineVersion) && inputGeneration == Volatile.Read(ref _inputGeneration)) {
                if (NavigatorHistoryChanged is not null && lease.Feed is RemoteTranscriptFeed or RemoteSubagentFeed)
                    await Dispatcher.UIThread.InvokeAsync(() => NotifyNavigatorHistory(lease));
                return;
            }
            await Dispatcher.UIThread.InvokeAsync(() => ApplyAsync(lease.Generation, read));
        } catch (Exception ex) {
            LogOnce($"read: {ex.Message}");
        } finally {
            Volatile.Write(ref _preparingOlder, false);
            Volatile.Write(ref _readInFlight, 0);
            if (_lease is { } current && (Volatile.Read(ref current.Pending) != 0
                || current.Feed is RemoteTranscriptFeed { HasPendingChanges: true }))
                SignalFeedRead(current);
        }
    }

    void NotifyNavigatorHistory(FeedLease lease) {
        if (ReferenceEquals(lease, _lease)) NavigatorHistoryChanged?.Invoke();
    }

    async Task ApplyAsync(int generation, FeedRead read) {
        // Projection may run in the background after Prepare enables Send. Those later sends
        // cannot acquire dispatches from the history this read is already replaying.
        var candidates = CaptureReceiptCandidates();
        if (!Prepare(generation, read)) {
            NavigatorHistoryChanged?.Invoke();
            return;
        }
        // A Reset replaces the rows on screen, so its lines replace the count.
        _feedLines = (read.Status == FeedStatus.Reset ? 0 : _feedLines) + read.Lines.Count + read.Older.Count;
        if (read.Older.Count > 0) {
            var history = new HashSet<(long Offset, string Text)>(_literalInputHistory);
            var older = await Task.Run(() => ProjectLines(read with { Lines = read.Older }, LineCursor.Empty(), matchSends: false, history));
            if (generation != Volatile.Read(ref _generation)) return;
            // Cleared as the rows go in, so a bookmark they do not reach asks for the next page.
            Volatile.Write(ref _preparingOlder, false);
            InsertOlder(older, candidates, read.Earlier ?? 0);
        }
        if (read.Lines.Count == 0) {
            Finish(read, cursor: null, candidates);
            NavigatorHistoryChanged?.Invoke();
            return;
        }
        // Building every row shares the UI thread with the switch cover's timer, so a long
        // transcript holds the launcher on screen until the replay returns.
        var cursor = LineCursor.Copy(this);
        if (CanProjectAway()) {
            var history = new HashSet<(long Offset, string Text)>(_literalInputHistory);
            cursor = await Task.Run(() => ProjectLines(read, cursor, matchSends: false, history));
        } else
            cursor = ProjectLines(read, cursor, matchSends: true, _literalInputHistory);
        if (generation != Volatile.Read(ref _generation)) return;
        Finish(read, cursor, candidates);
        NavigatorHistoryChanged?.Invoke();
    }

    // A queued send is matched as the lines are replayed. An open group or shell is already on
    // screen, and a pending call is the same row a later result settles. Those stay on the UI
    // thread: settling raises the group's bound lists.
    bool CanProjectAway() =>
        _openGroup is null && _openShell is null && _superseded.Count == 0 && _takenUnechoed.Count == 0
        && _pendingTools.Count == 0
        && !Tracked.Any(static q => q is { IsForeign: false, Acknowledged: false });

    bool Prepare(int generation, FeedRead read) {
        if (generation != Volatile.Read(ref _generation)) return false;

        _selection?.CheckFeed();
        if (ReadingPositions is not null && ReadingAccessRevoked) InvalidateReadingPosition();
        switch (read.Status) {
            case FeedStatus.Ok when read.CopyRevision is { } access:
                if (_selectionAccess == access) break;
                ResetSelectionFeed(seeded: true, access);
                if (_readingFeedReady) ReadingRowsReady?.Invoke();
                break;
            // A local file that went missing and came back whole admits the rows it kept as well as new ones.
            case FeedStatus.Ok when _lease?.Feed is not (RemoteTranscriptFeed or RemoteSubagentFeed) && (read.Lines.Count > 0 || _items.Count > 0):
                _hasSelectionFeed = true;
                break;
            case FeedStatus.Missing:
                UnloadedEvents = 0;
                InvalidateReadingPosition();
                ResetSelectionFeed();
                Phase = ChatTabPhase.Missing;
                return false;
            case FeedStatus.Failed:
                var reason = read.Failure ?? "read failed";
                UnloadedEvents = read.Earlier ?? 0;
                LogOnce(reason);
                var changed = !string.Equals(_failureNote, reason, StringComparison.Ordinal);
                _failureNote = reason;
                // No rows on screen: the reason stands in for them. Rows already shown stay, with
                // the reason beneath them.
                if (_items.Count == 0) Phase = ChatTabPhase.Failed;
                if (changed) {
                    RaisePhaseNote();
                    RefreshActivityNote();
                }
                return false;
            case FeedStatus.Reset:
                if (_readingFeedReady) {
                    if (IsRemoteReadingFeed) {
                        ReadingFeedChanging?.Invoke();
                        _readingFeedReady = false;
                    } else InvalidateReadingPosition();
                }
                // The replay replaces every row, so the account it was read as may claim them.
                _readingFeedSubject = null;
                ResetSelectionFeed(seeded: true, read.CopyRevision);
                HasSeed = true;
                // Skip everything the new source replays: it may be history, not receipts. The feed
                // names where that history ends — anything past it arrived after and can acknowledge.
                RebaseQueuedMessages(read.SnapshotOffset ?? CurrentOffset ?? 0);
                Topics.Reset(_feedKey);
                Bookmarks.Reset(_feedKey);
                _items.Clear();
                UnloadedEvents = read.Earlier ?? 0;
                _history.ClearForReplay();
                _pendingTools.Clear();
                _settledTools.Clear();
                _questionAsks.Clear();
                _orphanResults.Clear();
                _openGroup = null;
                _openShell = null;
                _liveRow = null;
                _finishedReplies.Clear();
                _marked.Clear();
                _runs.Clear();
                _planActivity?.Clear();
                _wakeUpActivity.Clear();
                ClearAgentTasks();
                _senders?.Clear();
                _observedReceipts.Clear();
                break;
        }

        // Any read that is not a refusal clears one: how long a refusal lasts is the feed's to
        // say, and a feed whose refusal stands keeps answering with it.
        if (_failureNote is not null) {
            _failureNote = null;
            RefreshActivityNote();
        }
        // A send made before the transcript existed is measured from the first line it delivers:
        // an agent that creates the file on its first prompt writes that prompt's echo there. A read with no
        // complete line names no baseline: its snapshot can already include the echo, half written.
        if (read.Lines is [{ Offset: var start }, ..])
            foreach (var queued in Tracked.Where(q => q is { HasBaseline: false, IsForeign: false }))
                queued.Anchor(_inputGeneration, start);
        return true;
    }

    LineCursor ProjectLines(FeedRead read, LineCursor cursor, bool matchSends, HashSet<(long Offset, string Text)> history) {
        foreach (var (line, offset) in read.Lines) {
            var projected = line.RestoreSubmittedInputs(text => {
                if (!matchSends) return false;
                if (!Tracked.Any(q => q is { IsForeign: false, Acknowledged: false } && q.Matches(text, _inputGeneration, offset))
                    && !_superseded.Any(pair => !pair.Old.Acknowledged && pair.Old.Matches(text, _inputGeneration, offset))
                    && !_takenUnechoed.Any(q => q.Matches(text, _inputGeneration, offset))) return false;
                _literalInputHistory.Add((offset, text));
                return true;
            }, text => history.Contains((offset, text)));
            cursor.Restored.Add(projected);
            if (matchSends) {
                foreach (var text in projected.SubmittedInputs) {
                    if (TakeTakenEcho(text, offset)) continue;
                    if (TakeSupersededEcho(text, offset)) continue;
                    var acknowledged = Tracked.FirstOrDefault(q => !q.Acknowledged && q.Matches(text, _inputGeneration, offset));
                    if (acknowledged is null) continue;
                    acknowledged.EchoLine = offset;
                    Acknowledge(acknowledged);
                }
            }
            var message = 0;
            var other = int.MinValue;
            foreach (var e in projected.Envelopes) {
                switch (e.Kind) {
                    case AcpEventKind.UserMessage when e.ToolKind == ChatDisplayKind.Shell:
                        cursor.OpenGroup = null;
                        cursor.OpenShell = new ShellCommandItem(e.Text ?? "", SenderOf(e, offset)) { SelectionKey = new(offset, other++) };
                        cursor.Fresh.Add(cursor.OpenShell);
                        break;
                    case AcpEventKind.UserMessage:
                        cursor.OpenGroup = null;
                        cursor.OpenShell = null;
                        var (typed, files) = AttachmentTrailer.Split(e.Text ?? "");
                        cursor.Fresh.Add(new UserTurnItem(typed,
                            [.. files.Select(file => UserAttachment.From(file, _origin == AgentOrigin.Local ? _root : null)), .. PromptAttachments(e.Images)],
                            SenderOf(e, offset), TimeOf(e), undelivered: e.ToolKind == ChatDisplayKind.Undelivered) { Key = new(offset, message++) });
                        break;
                    // A whitespace-only message, often written beside a tool call, would be a row with nothing in
                    // it. It still takes its index, so the keys of the messages after it, and their bookmarks, hold.
                    case AcpEventKind.AssistantText when string.IsNullOrWhiteSpace(e.Text):
                        cursor.OpenGroup = null;
                        cursor.OpenShell = null;
                        if (e.ItemId is { } blank) cursor.FinishedReplies.Add(blank);
                        message++;
                        break;
                    case AcpEventKind.AssistantText:
                        cursor.OpenGroup = null;
                        cursor.OpenShell = null;
                        if (e.ItemId is { } finished) cursor.FinishedReplies.Add(finished);
                        cursor.Fresh.Add(new AssistantTextItem(e.Text!, TimeOf(e)) { Key = new(offset, message++) });
                        break;
                    case AcpEventKind.AssistantThinking when !string.IsNullOrWhiteSpace(e.Text):
                        cursor.OpenGroup = null;
                        cursor.OpenShell = null;
                        cursor.Fresh.Add(new AssistantThinkingItem(e.Text) { SelectionKey = new(offset, other++) });
                        break;
                    case AcpEventKind.SystemNote when e.ToolKind == ChatDisplayKind.Shell && cursor.OpenShell is { HasOutput: false } shell:
                        cursor.OpenGroup = null;
                        shell.Output = e.Text ?? "";
                        break;
                    case AcpEventKind.SystemNote when e.ToolKind == ChatDisplayKind.Shell:
                        cursor.OpenGroup = null;
                        cursor.OpenShell = null;
                        cursor.Fresh.Add(new ShellCommandItem("") { Output = e.Text ?? "", SelectionKey = new(offset, other++) });
                        break;
                    case AcpEventKind.SystemNote:
                        cursor.OpenGroup = null;
                        cursor.OpenShell = null;
                        cursor.Fresh.Add(new SystemNoteItem(e.Text ?? "", e.ToolKind switch {
                            ChatDisplayKind.AgentReport      => SystemNoteItem.AgentReportLabel,
                            ChatDisplayKind.AgentMessage     => SystemNoteItem.AgentMessageLabel,
                            ChatDisplayKind.TaskNotification => SystemNoteItem.TaskNotificationLabel,
                            ChatDisplayKind.CompactSummary   => SystemNoteItem.CompactSummaryLabel,
                            ChatDisplayKind.Interrupted      => SystemNoteItem.InterruptedLabel,
                            ChatDisplayKind.Trigger or ChatDisplayKind.PeerSession => e.ToolName is { Length: > 0 } trigger ? trigger : SystemNoteItem.NoteLabel,
                            _                                => SystemNoteItem.NoteLabel,
                        }, e.ToolKind == ChatDisplayKind.PeerSession ? ToolCategoryIcons.AgentMessageIcon : null) { SelectionKey = new(offset, other++) });
                        break;
                    case AcpEventKind.ToolCall: {
                        cursor.OpenShell = null;
                        var name = e.ToolName ?? "tool";
                        var entry = KcapToolCatalogue.Match(name);
                        var isToolSearch = entry is null && KcapToolCatalogue.IsToolSearch(name);
                        var category = entry?.Category ?? ToolSummary.Categorize(name, e.ToolInputJson);
                        var foreignLabel = entry is null && !isToolSearch ? KcapToolCatalogue.ForeignLabel(name) : null;
                        var (detail, detailIsPath) = entry is not null ? ToolDetail.ForKeyInRow(e.ToolInputJson, entry.DetailKey, _root)
                            : isToolSearch ? (TextElision.End(KcapToolCatalogue.FormatToolSearchQuery(ToolDetail.RawForKey(e.ToolInputJson, "query")), 80), false)
                            : foreignLabel is not null ? FirstOrAny(e.ToolInputJson, category)
                            : ToolDetail.ForRow(e.ToolInputJson, _root, category);
                        var label = entry?.Label ?? (isToolSearch ? "Looked up tools" : foreignLabel ?? ToolSummary.RowLabel(name, category, e.ToolInputJson));
                        var chip = foreignLabel is not null ? KcapToolCatalogue.ForeignServer(name) : null;
                        var item = new ToolCallItem(name, detail, category, label, entry?.Card ?? ToolCardKind.None, e.ToolInputJson, chip, detailIsPath) { SessionOver = _ended };
                        if (detailIsPath && _origin == AgentOrigin.Local
                            && ToolDetail.FilePath(e.ToolInputJson, entry?.DetailKey, category, _root) is { } file)
                            item.EnableOpenFile(file, OpenFile);
                        if (e.ToolCallId is { } id) {
                            cursor.Pending[id] = item;
                            if (name == ClaudeElicitation.ToolName) NoteQuestionCall(cursor, id, e.ToolInputJson);
                        }
                        if (cursor.OpenGroup is null) {
                            cursor.OpenGroup = new ToolGroupItem { SelectionKey = new(offset, other++) };
                            cursor.Fresh.Add(cursor.OpenGroup);
                        }
                        cursor.OpenGroup.Add(item);
                        break;
                    }
                    case AcpEventKind.ToolResult:
                        if (e.ToolCallId is not { } resultId) break;
                        cursor.Settled.Add(resultId);
                        NoteQuestionResult(cursor, resultId, e.TimestampIso);
                        if (cursor.Pending.Remove(resultId, out var call)) Settle(call, e);
                        else cursor.Orphans[resultId] = e;
                        break;
                }
            }
        }
        return cursor;
    }

    /// Pieces can arrive far faster than a row can be laid out, and each is the whole text so far, so only the newest
    /// one waiting is shown.
    void OnLiveReply(LiveReply? reply) {
        Volatile.Write(ref _arrivedLiveReply, reply);
        if (Interlocked.Exchange(ref _liveReplyPosted, 1) != 0) return;
        RxSchedulers.MainThreadScheduler.Schedule(() => {
            Volatile.Write(ref _liveReplyPosted, 0);
            if (_lifetimeToken.IsCancellationRequested) return;
            _liveReply = Volatile.Read(ref _arrivedLiveReply);
            ShowLiveReply();
        });
    }

    /// The newest piece goes below every transcript row; once the transcript holds its message finished, that row
    /// stands in for it, and a piece arriving after never shows.
    void ShowLiveReply() {
        var reply = _liveReply is { } live && !_finishedReplies.Contains(live.ItemId) && !string.IsNullOrWhiteSpace(live.Text) ? live : null;
        var at = -1;
        if (_liveRow is { } row)
            for (var i = _items.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_items[i], row)) { at = i; break; }
        if (at >= 0 && reply?.Text == _liveRow!.Text) return;
        if (at >= 0) _items.RemoveAt(at);
        _liveRow = reply is null ? null : new AssistantTextItem(reply.Text) { IsLive = true };
        if (_liveRow is null) return;
        var tail = _items.Count;
        while (tail > 0 && _items[tail - 1].IsTail) tail--;
        _items.Insert(tail, _liveRow);
    }

    void Settle(ToolCallItem call, AcpEventEnvelope e) {
        if (!e.ToolIsError && call.CardKind != ToolCardKind.None
            && ToolCards.Build(call.CardKind, call.InputJson, e.ToolResult) is { } card)
            call.SetCard(card, CardOpener(card));
        call.Result = e.ToolResult;
        call.Outcome = e.ToolIsError ? ToolOutcome.Error : ToolOutcome.Done;
        if (!e.ToolIsError && _origin == AgentOrigin.Local && call.Category == ToolCategory.Read)
            call.PreviewPath = ToolDetail.ResolvePreviewPath(ToolDetail.ImageFile(call.InputJson), _root);
    }

    /// Asks the feed for the lines before the oldest one shown; false when it has none or cannot page.
    /// A <paramref name="far"/> reader, well above the rows shown, takes larger pages.
    public bool RequestOlder(bool far = false) => _lease?.Feed is RemoteTranscriptFeed remote && remote.RequestOlder(far);

    // A page already on its way counts as asked for, fetched but not yet shown included: its rows come back
    // through the bookmarks' outline.
    bool LoadOlderForBookmark() {
        if (_lease?.Feed is not RemoteTranscriptFeed remote) return false;
        if (Volatile.Read(ref _preparingOlder)) return true;
        if (!remote.HasOlder) return remote.HasUndrainedOlder;
        remote.RequestOlder();
        return true;
    }

    /// Older rows go above the ones on screen. A call they leave open is settled by a result already
    /// shown, and the runs fold again from the start of what is loaded.
    /// A page that adds no rows asks for the next one at once: no scroll would ask for it. A live session
    /// pages all the way back, so a run started before the window still shows as running.
    void InsertOlder(LineCursor older, ReceiptCandidates candidates, long unloaded) {
        var matched = new List<AcpEventEnvelope>();
        foreach (var (id, call) in older.Pending) {
            if (_orphanResults.Remove(id, out var result)) {
                Settle(call, result);
                NoteQuestionResult(older, id, result.TimestampIso);
                older.Settled.Add(id);
                matched.Add(result);
            } else if (_pendingTools.TryAdd(id, call)) {
                call.SessionOver = _ended;
            }
        }
        // Kept until the feed changes or resets: the feed can reach the stream's start while a page this
        // read has not applied yet still holds the calls these results settle.
        foreach (var (id, result) in older.Orphans) _orphanResults.TryAdd(id, result);
        var hasOlder = _lease?.Feed is RemoteTranscriptFeed { HasOlder: true };
        _settledTools.UnionWith(older.Settled);
        _questionAsks.InsertRange(0, older.Questions);
        var earlier = older.Restored.Append(new ChatProjectionResult(matched, [], [])).ToList();
        _planActivity?.Apply(earlier);
        NoteWakeUpCalls(earlier);
        if (_agentTaskActivity.Prepend(earlier)) AgentTasks.Show(_agentTaskActivity.Items);
        _runs.Prepend(older.Restored);
        _history.ObserveEarlier([.. older.Restored.SelectMany(static projected => projected.SubmittedInputs).Select(AttachmentTrailer.Strip)]);
        // A shell command at the page's end owns the output row that opens the rows already shown.
        if (older.OpenShell is { HasOutput: false } shell && _items.Count > 0 && _items[0] is ShellCommandItem { HasCommand: false } output) {
            shell.Output = output.Output;
            _items.RemoveAt(0);
        }
        // With no transcript rows shown, the page's open group or command is the newest row, which live events continue.
        if (ShowsNoTranscriptRows()) {
            _openGroup = older.OpenGroup;
            _openShell = older.OpenShell;
        }
        // Before the rows go in, so the space held for them shrinks in the same layout pass.
        UnloadedEvents = unloaded;
        if (older.Fresh.Count > 0) {
            foreach (var call in older.Fresh.OfType<ToolGroupItem>().SelectMany(static group => group.Calls))
                call.SessionOver = _ended;
            _items.InsertRange(0, older.Fresh);
            _senders?.Track(SenderLabels(older.Fresh, candidates));
        }
        Reconcile();
        SyncPendingCardItems();
        Topics.Restore();
        if (hasOlder && (older.Fresh.Count == 0 || !_ended)) RequestOlder();
    }

    bool ReadingAccessRevoked => _lease?.Feed switch {
        RemoteTranscriptFeed remote => remote.ReadingAccessRevoked,
        RemoteSubagentFeed child => child.ReadingAccessRevoked,
        _ => false,
    };

    internal void InvalidateReadingPosition(string? deniedFeed = null) {
        if (ReadingPositions is not { } positions) return;
        if (deniedFeed is not null) {
            _ = WithdrawReadingPositionAsync(positions, deniedFeed, expectedSubject: null);
            if (deniedFeed != ReadingFeedKey) return;
        }
        _readingFeedReady = false;
        if (_readingInvalidated) return;
        _readingInvalidated = true;
        ReadingPositionInvalidated?.Invoke();
        if (deniedFeed is null && ReadingFeedKey is { } feed
            && _lease?.Feed is not RemoteTranscriptFeed { HasCurrentReadingAccount: false })
            _ = WithdrawReadingPositionAsync(positions, feed, _readingFeedSubject);
    }

    async Task WithdrawReadingPositionAsync(ChatReadingPositions positions, string feed, string? expectedSubject) {
        var subject = await positions.Subjects.FirstOrDefaultAsync();
        if (string.IsNullOrEmpty(subject) || expectedSubject is not null && subject != expectedSubject) return;
        var key = ReadingScope(subject, feed);
        // Queue the removal before any asynchronous load so a fast regrant can save a new position.
        positions.Remember(key, null);
        await positions.FlushAsync();
    }

    void PublishReadingRows() {
        if (ReadingPositions is null || _readingFeedReady || !CanUseTranscript || ShowsNoTranscriptRows()) return;
        _readingFeedReady = true;
        _readingInvalidated = false;
        ReadingRowsReady?.Invoke();
    }

    void Finish(FeedRead read, LineCursor? cursor, ReceiptCandidates candidates) {
        ReadingSourceStamp = read.SourceStamp ?? ReadingSourceStamp;
        // A page whose events show no rows still shrinks what remains to load.
        if (read.Earlier is { } earlier) UnloadedEvents = earlier;
        if (cursor is not null) {
            _openGroup = cursor.OpenGroup;
            _openShell = cursor.OpenShell;
            _pendingTools.Clear();
            foreach (var (id, call) in cursor.Pending) {
                call.SessionOver = _ended;
                _pendingTools.Add(id, call);
            }
            _settledTools.Clear();
            _settledTools.UnionWith(cursor.Settled);
            _questionAsks.Clear();
            _questionAsks.AddRange(cursor.Questions);
            // Not gated on HasOlder: the last page can be fetched, ending it, before the pane applies that page.
            if (_lease?.Feed is RemoteTranscriptFeed)
                foreach (var (id, result) in cursor.Orphans) _orphanResults[id] = result;
            _planActivity?.Apply(read.Lines.Select(line => line.Projection));
            NoteWakeUpCalls(read.Lines.Select(line => line.Projection));
            if (_agentTaskActivity.Apply(read.Lines.Select(line => line.Projection))) AgentTasks.Show(_agentTaskActivity.Items);
            _runs.ApplyAll(cursor.Restored);
            foreach (var projected in cursor.Restored)
                foreach (var text in projected.SubmittedInputs)
                    _history.Observe(AttachmentTrailer.Strip(text));
            RestoreLapsedMessage();
            if (cursor.Fresh.Count > 0) {
                // A session update can land while a historical read projects off the UI thread.
                // Apply its current verdict here, just before the new rows become visible.
                foreach (var call in cursor.Fresh.OfType<ToolGroupItem>().SelectMany(static group => group.Calls))
                    call.SessionOver = _ended;
                var at = _items.Count;
                while (at > 0 && _items[at - 1].IsTail) at--;
                _items.InsertRange(at, cursor.Fresh);
                _senders?.Track(SenderLabels(cursor.Fresh, candidates));
            }
            _finishedReplies.UnionWith(cursor.FinishedReplies);
        }
        ShowLiveReply();
        Phase = ChatTabPhase.Reading;
        ApplyFeedRuns(read);
        // A remote feed answers empty until its seed lands, so only a read after the seed counts. Here, not
        // where an older page is inserted: the same read's live lines can still end a run that page started.
        if (HasSeed || _lease?.Feed is not RemoteTranscriptFeed) MarkRunsSeeded();
        if (cursor is null) {
            if (read.Status == FeedStatus.Reset) {
                SyncPendingCardItems();
                RefreshActivityNote();
                RequestOlderUnasked();
            }
            Topics.Restore();
            PublishReadingRows();
            return;
        }
        RefreshQueue();
        Reconcile();
        SyncPendingCardItems();
        RefreshActivityNote();
        Topics.Restore();
        PublishReadingRows();
        if (read.Status == FeedStatus.Reset) RequestOlderUnasked();
    }

    /// History that fits in one more read is read at once, so a short session opens whole. A seed whose
    /// events show no rows leaves nothing to scroll, so older pages are read until one does; a live
    /// session's are read regardless, for the runs they start.
    void RequestOlderUnasked() {
        if (_lease?.Feed is RemoteTranscriptFeed { ReadsAheadWithin: var ahead } && UnloadedEvents > 0 && UnloadedEvents <= ahead) RequestOlder(far: true);
        else if (ShowsNoTranscriptRows() || !_ended) RequestOlder();
    }

    /// A remote seed holds only the latest window, and a run started before it is learned only from
    /// an older page, so the runs count as read once the session's start is folded. A refused older
    /// page never reaches it, leaving the full-history monitor counted. A pending replacement history
    /// can restore runs the rows on screen have lost.
    void MarkRunsSeeded() {
        if (_lease?.Feed is RemoteTranscriptFeed { ReachedStart: false } or RemoteTranscriptFeed { HasUndrainedOlder: true }
            or RemoteTranscriptFeed { HasPendingReset: true }) return;
        _runs.MarkSeeded();
    }

    bool ShowsNoTranscriptRows() => _items.All(static item => item.IsTail);

    /// A remote feed's offset is the line's number in the session's root stream; a local one's is a file
    /// position, so only the envelope's own keys name it there. A journaled message with no dispatch is the
    /// owner's own input and keeps the fallback.
    SenderLabel SenderOf(AcpEventEnvelope e, long offset) =>
        new(new MessageKeys(e.SourceEventId, _origin == AgentOrigin.Remote ? offset : null, e.DispatchId), Timestamp(e.TimestampIso));

    ChatTimestamp? TimeOf(AcpEventEnvelope e) => ChatTimestamp.Of(Timestamp(e.TimestampIso), _time);

    IEnumerable<SenderLabel> SenderLabels(IEnumerable<ChatItemViewModel> items, ReceiptCandidates? candidates = null) {
        foreach (var item in items) {
            var label = item is UserTurnItem turn ? turn.Sender
                : item is ShellCommandItem { HasCommand: true } shell ? shell.Sender : null;
            if (label is null) continue;
            if (!_observedReceipts.ContainsKey(label))
                _observedReceipts.Add(label, candidates ?? CaptureReceiptCandidates());
            yield return label;
        }
    }

    /// Test-only seam: the sender read in flight, or the last one started.
    internal Task? PendingSenderReadForTesting => _senders?.PendingReadForTesting;

    void ApplyFeedRuns(FeedRead read) {
        if (read.Runs.Count > 0) _runs.Apply(new ChatProjectionResult([], [], read.Runs));
    }

    /// The one group carrying the pack/suppress flags. Only the trailing group ever carries them,
    /// and it stops being the trailing group without any card changing, so it is cleared by
    /// identity rather than by sweeping every row on each drain.
    ToolGroupItem? _flaggedGroup;

    /// The group a question card has stood in for, so the row can come back the moment that card
    /// retires rather than waiting for the transcript to carry the answer.
    ToolGroupItem? _questionCardHost;

    /// Cards ride the same virtualizing list as the thread, always last, so a path switch or a
    /// transcript reset cannot bury them in the middle of replayed rows.
    void SyncPendingCardItems() {
        var cards = PendingCards;
        var start = _items.Count;
        while (start > 0 && _items[start - 1] is PendingCardItem) start--;
        var trailingGroup = start > 0 && _items[start - 1] is ToolGroupItem g ? g : null;
        var questionPending = cards.Any(static c => c is QuestionCardViewModel or AcpQuestionCardViewModel);
        if (questionPending && trailingGroup is not null) _questionCardHost = trailingGroup;
        var suppressGroup = trailingGroup is not null && HidesBehindQuestionCard(trailingGroup, questionPending);
        var packs = trailingGroup is not null && !suppressGroup;

        // Rows paged in ahead of the cards change what the first card packs with while the cards stay put.
        if (!TrailingCardsMatch(start, cards) || (cards.Count > 0 && ((PendingCardItem)_items[start]).PacksWithPrevious != packs)) {
            for (var i = _items.Count - 1; i >= 0; i--)
                if (_items[i] is PendingCardItem) _items.RemoveAt(i);
            var first = true;
            foreach (var card in cards) {
                _items.Add(new PendingCardItem(card, packsWithPrevious: first && packs));
                first = false;
            }
        }

        if (!ReferenceEquals(_flaggedGroup, trailingGroup) && _flaggedGroup is { } stale) {
            stale.PacksWithCard = false;
            stale.SuppressedForPendingQuestion = false;
        }
        _flaggedGroup = trailingGroup;
        if (trailingGroup is not null) {
            trailingGroup.PacksWithCard = cards.Count > 0 && !suppressGroup;
            trailingGroup.SuppressedForPendingQuestion = suppressGroup;
        }
    }

    /// The centered card is where a question is answered, so the left card for the same call is
    /// chrome while the question is live. Hiding keys off the call, not off the card: the card
    /// lands a round trip later, and waiting for it shows the left card only to take it away
    /// again. Two cases hand the row back — an ended session, which is getting no card at all,
    /// and a card that has already retired, after which the row is the only record of the call
    /// until the transcript carries its result.
    bool HidesBehindQuestionCard(ToolGroupItem group, bool questionPending) =>
        _input.Availability != SendAvailability.Ended
        && (questionPending || !ReferenceEquals(_questionCardHost, group))
        && group.Calls.Any(static c => c is { Category: ToolCategory.Question, IsSettled: false });

    bool TrailingCardsMatch(int start, ReadOnlyObservableCollection<PendingCardViewModel> cards) {
        if (_items.Count - start != cards.Count) return false;
        for (var i = 0; i < cards.Count; i++)
            if (!ReferenceEquals(((PendingCardItem)_items[start + i]).Card, cards[i])) return false;
        return true;
    }

    /// A row is marked iff some pending request targets it: by tool-use id when the request has
    /// one, else the sole running call. Recomputed whole on every change to either set and diffed
    /// against the last marks, because a settled call has already left _pendingTools by the time
    /// its outcome flips, so the running set alone could never reach it to clear it.
    void Reconcile() {
        var targets = new HashSet<ToolCallItem>(ReferenceEqualityComparer.Instance);
        var sole = _pendingTools.Count == 1 ? _pendingTools.Values.First() : null;
        foreach (var request in _requests.Values) {
            if (request.ToolUseId is { } id) {
                if (_pendingTools.TryGetValue(id, out var call)) targets.Add(call);
            } else if (sole is not null) {
                targets.Add(sole);
            }
        }
        foreach (var call in _marked) if (!targets.Contains(call)) call.IsAwaitingPermission = false;
        foreach (var call in targets) call.IsAwaitingPermission = true;
        _marked.Clear();
        _marked.UnionWith(targets);
        WithdrawSettled();
    }

    /// A pending request whose tool already has a result was answered where the daemon cannot see
    /// (the vendor's own terminal prompt), so this tab is the one party that can retire it.
    /// AskUserQuestion's hook carries no tool-use id, so that card matches the latest ask with
    /// the same question text, and only once that ask's result is at or after the card. A card
    /// whose requested time did not parse is left: that stamp is not an ordering. Sent once per
    /// request; a failed send reopens it and retries on a bounded backoff.
    void WithdrawSettled() {
        if (_lifetimeToken.IsCancellationRequested) return;
        foreach (var request in _requests.Values) {
            if (!ShouldWithdraw(request) || !_withdrawing.Add(request.Key)) continue;
            _ = WithdrawAsync(request);
        }
    }

    bool ShouldWithdraw(PendingPermissionRequest request) {
        if (request.ToolUseId is { } id && _settledTools.Contains(id)) return true;
        if (!request.IsQuestion || request.RequestedAt == DateTimeOffset.MinValue) return false;
        AskedQuestion? latest = null;
        foreach (var ask in _questionAsks)
            if (request.OverlapsQuestion(ask.Fingerprints)) latest = ask;
        return latest is { SettledAt: { } settled } && request.RequestedAt <= settled;
    }

    void NoteQuestionCall(LineCursor cursor, string callId, string? inputJson) {
        if (cursor.Questions.Exists(a => a.CallId == callId)) return;
        if (PendingPermissionRequest.QuestionTexts(inputJson) is not { } texts) return;
        var ask = new AskedQuestion(callId, texts);
        if (cursor.Settled.Contains(callId)) ask.SettledAt = _time.GetUtcNow();
        cursor.Questions.Add(ask);
    }

    void NoteQuestionResult(LineCursor cursor, string callId, string? timestampIso) {
        var ask = cursor.Questions.LastOrDefault(a => a.CallId == callId);
        if (ask is null || ask.SettledAt is not null) return;
        ask.SettledAt = Timestamp(timestampIso) ?? _time.GetUtcNow();
    }

    sealed class LineCursor {
        public List<ChatItemViewModel> Fresh { get; } = [];
        public List<ChatProjectionResult> Restored { get; } = [];
        public ToolGroupItem? OpenGroup;
        public ShellCommandItem? OpenShell;
        public Dictionary<string, ToolCallItem> Pending { get; }
        public HashSet<string> Settled { get; }
        public List<AskedQuestion> Questions { get; }
        public Dictionary<string, AcpEventEnvelope> Orphans { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FinishedReplies { get; } = new(StringComparer.Ordinal);

        LineCursor(ToolGroupItem? openGroup, ShellCommandItem? openShell,
            Dictionary<string, ToolCallItem> pending, HashSet<string> settled, List<AskedQuestion> questions) {
            OpenGroup = openGroup;
            OpenShell = openShell;
            Pending = pending;
            Settled = settled;
            Questions = questions;
        }

        public static LineCursor Copy(ChatTabViewModel tab) => new(
            tab._openGroup,
            tab._openShell,
            new Dictionary<string, ToolCallItem>(tab._pendingTools, StringComparer.Ordinal),
            new HashSet<string>(tab._settledTools, StringComparer.Ordinal),
            new List<AskedQuestion>(tab._questionAsks));

        public static LineCursor Empty() => new(null, null, new(StringComparer.Ordinal), new(StringComparer.Ordinal), []);
    }

    static DateTimeOffset? Timestamp(string? iso) =>
        iso is not null && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    sealed class AskedQuestion(string callId, HashSet<string> fingerprints) {
        public string CallId { get; } = callId;
        public HashSet<string> Fingerprints { get; } = fingerprints;
        public DateTimeOffset? SettledAt { get; set; }
    }

    async Task WithdrawAsync(PendingPermissionRequest request) {
        var id = request.Key;
        try {
            var outcome = await _permissions.WithdrawAsync(request, _lifetimeToken);
            if (outcome.Kind != PermissionResolveKind.TransportFailure) { _withdrawFailures.Remove(id); return; }
        } catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) {
            return;
        } catch (Exception ex) {
            LogOnce($"withdraw: {ex.Message}");
        }

        // The resolve rides a one-shot socket that can fail while the subscription stays healthy,
        // and an empty poll never reconciles, so the retry has to be this method's own. Past the
        // cap, the next resubscribe or permission/transcript change is what tries again.
        _withdrawing.Remove(id);
        var failures = _withdrawFailures.GetValueOrDefault(id) + 1;
        _withdrawFailures[id] = failures;
        if (failures > MaxWithdrawRetries) return;
        try { await Task.Delay(WithdrawRetryDelay * (1 << (failures - 1)), _time, _lifetimeToken); }
        catch (OperationCanceledException) { return; }
        WithdrawSettled();
    }

    void LogOnce(string reason) {
        if (_loggedFailures.TryAdd(reason, 0)) Console.Error.WriteLine($"kcap: chat transcript: {reason}");
    }

    /// <summary>Gives up a local feed to whoever carries on reading it after this tab closes. Only between reads,
    /// so two readers never share it; null otherwise, and the caller reads afresh. The tab reads nothing after.</summary>
    public TranscriptFeedHandoff? ReleaseFeed() {
        if (_lease is not { Feed: LocalTranscriptFeed or LocalTranscripts.Reader } lease || _feedKey is not { } key) return null;
        if (Interlocked.CompareExchange(ref _readInFlight, 1, 0) != 0) return null;
        Interlocked.Increment(ref _generation);
        ReadingFeedChanging?.Invoke();
        _feedReleased = true;
        ResetSelectionFeed();
        _lease = null;
        return new TranscriptFeedHandoff(lease.Feed, key, _runs);
    }

    public Task TeardownAsync() {
        ReadingFeedChanging?.Invoke();
        ResetSelectionFeed();
        PreserveStash();
        Interlocked.Increment(ref _generation);
        var lease = _lease;
        _lease = null;
        lease?.Dispose();
        Reclaimer?.Released(_feedLines);
        _feedLines = 0;
        _timer?.Dispose();
        _timer = null;
        _runs.Changed -= RefreshRuns;
        // Ahead of the disposables: the input is one of them, and an in-flight send has to see
        // the cancellation before the channel it is sending through goes away.
        foreach (var choice in _terminalMenuChoices) choice.Choose.Dispose();
        _terminalMenuClose?.Choose.Dispose();
        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }
        // The bookmark list outlives the tab, so the tab lets go of it.
        Bookmarks.Reset(null);
        _disposables.Dispose();
        Cards.Dispose();
        Tasks.Dispose();
        WakeUps.Dispose();
        AgentTasks.Dispose();
        Tray.Clear();
        _rootSubject.Dispose();
        _intakeNotice.Dispose();
        _lifetime.Dispose();
        return ReadingPositions?.FlushAsync() ?? Task.CompletedTask;
    }
}
