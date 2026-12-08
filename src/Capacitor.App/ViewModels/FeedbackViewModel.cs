using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Http;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// <summary>
/// One report, from the form to the lane. A pressed Send binds the report's content — category,
/// composed message, id — into a snapshot; an unchanged retry re-sends that snapshot, and any edit
/// releases it and mints a new id, so a retry can never quietly carry an older text or a newer
/// trailer under an id the server may already have accepted.
///
/// <para>With <c>mail</c> set (a local installation, which has no support intake) Send opens an email
/// draft instead of posting.</para>
/// </summary>
public sealed class FeedbackViewModel : ReactiveObject, IDisposable {
    const string ClientMarker = "Desktop ";

    readonly IFeedbackApi _api;
    readonly Func<FeedbackSubmission, FeedbackMailOutcome>? _mail;
    readonly string _os;
    readonly Action? _signIn;
    readonly CancellationTokenSource _lifetime;
    readonly CompositeDisposable _subscriptions = new();

    string _liveTrailer = "";
    FeedbackSubmission? _bound;
    string? _boundTrailer;
    Guid _id = Guid.NewGuid();
    FeedbackCategory _category;
    string _message = "";
    string? _prefill;
    bool _disposed;

    public FeedbackViewModel(IFeedbackApi api, FeedbackCategory initial, IObservable<string> trailer,
            string osDescription, Action? signIn, CancellationToken appLifetime = default,
            Func<FeedbackSubmission, FeedbackMailOutcome>? mail = null, string? initialMessage = null) {
        _api      = api;
        _mail     = mail;
        _os       = osDescription;
        _signIn   = signIn;
        _category = initial;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(appLifetime);

        trailer.Subscribe(t => { _liveTrailer = t; RaiseDerived(); }).DisposeWith(_subscriptions);
        if (initialMessage is not null) _message = _prefill = FeedbackMessageComposer.Prefill(initialMessage, _liveTrailer);

        SendCommand        = ReactiveCommand.CreateFromTask(SendAsync, this.WhenAnyValue(x => x.CanSend));
        SendAnotherCommand = ReactiveCommand.Create(() => StartNewReport(_category));
        SignInCommand      = ReactiveCommand.Create(() => { _signIn?.Invoke(); }, this.WhenAnyValue(x => x.SignInOffered));
    }

    public FeedbackCategory Category {
        get => _category;
        set {
            // A two-way chip binding can fire mid-send; the frozen snapshot is not touched, and the
            // re-announce snaps the control back to the category actually being sent.
            if (IsBusy) { this.RaisePropertyChanged(); return; }
            if (_category == value) return;
            Release();
            _category = value;
            this.RaisePropertyChanged();
            RaiseDerived();
        }
    }

    public string Message {
        get => _message;
        set {
            // The text box is disabled mid-send, but the guard belongs with the snapshot it
            // protects: an edit that reached here would release the report already in flight.
            if (IsBusy) { this.RaisePropertyChanged(); return; }
            if (_message == value) return;
            Release();
            _message = value;
            this.RaisePropertyChanged();
            RaiseDerived();
        }
    }

    public string Hint => BuildHint();

    public string Subtitle => _mail is null
        ? "Goes to Kurrent support. Replies arrive by email."
        : $"Opens an email to {FeedbackMail.Address} in your mail app. Replies arrive by email.";

    public string SendLabel => _mail is null ? "Send" : "Open email";

    public bool CanSend =>
        !IsBusy && !IsSent && _message.Trim().Length > 0 &&
        FeedbackMessageComposer.Remaining(_message, EffectiveTrailer) >= 0;

    public bool IsBusy {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanSend));
        }
    }

    public bool IsSent {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(CanSend));
        }
    }

    public string? ReporterEmail { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? SentMessage { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// <summary>The whole report as mailed, trailer included, shown to copy by hand when nothing else holds it.</summary>
    public string? FullReport { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string? Outcome { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool SignInOffered { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public ReactiveCommand<Unit, Unit> SendCommand { get; }
    public ReactiveCommand<Unit, Unit> SendAnotherCommand { get; }
    public ReactiveCommand<Unit, Unit> SignInCommand { get; }
    internal Guid CurrentId => _id;

    /// <summary>A second entry-point click. Ignored mid-send; a sent window starts over. A text given
    /// replaces the form's message only when it is empty or still the previous prefill: words the user typed stay.</summary>
    public void Reopen(FeedbackCategory category, string? initialMessage = null) {
        if (IsBusy) return;
        if (IsSent) StartNewReport(category);
        else Category = category;
        if (initialMessage is null || (_message.Trim().Length > 0 && _message != _prefill)) return;

        _prefill = FeedbackMessageComposer.Prefill(initialMessage, EffectiveTrailer);
        Message  = _prefill;
    }

    string EffectiveTrailer => _boundTrailer ?? _liveTrailer;

    /// <summary>The hint discloses the trailer it is sliced from, so the two can never disagree.</summary>
    string BuildHint() {
        var trailer   = EffectiveTrailer;
        var remaining = Math.Max(0, FeedbackMessageComposer.Remaining(_message, trailer));
        var marker    = trailer.IndexOf(ClientMarker, StringComparison.Ordinal);
        var client    = marker < 0 ? trailer : trailer[(marker + ClientMarker.Length)..];
        return $"Attached automatically: desktop {client} · {_os} · {remaining} characters left";
    }

    void RaiseDerived() {
        this.RaisePropertyChanged(nameof(Hint));
        this.RaisePropertyChanged(nameof(CanSend));
    }

    void Release() {
        if (_bound is null) return;
        _bound = null;
        _boundTrailer = null;
        _id = Guid.NewGuid();
        Outcome = null;
        FullReport = null;
        SignInOffered = false;
    }

    void StartNewReport(FeedbackCategory category) {
        _bound = null;
        _boundTrailer = null;
        _id = Guid.NewGuid();
        IsSent = false;
        ReporterEmail = null;
        SentMessage = null;
        Outcome = null;
        FullReport = null;
        SignInOffered = false;
        _category = category; this.RaisePropertyChanged(nameof(Category));
        _message = "";        this.RaisePropertyChanged(nameof(Message));
        RaiseDerived();
    }

    async Task SendAsync() {
        var submission = _bound;
        if (submission is null) {
            _boundTrailer = _liveTrailer;
            submission = _bound = new FeedbackSubmission(
                _category, FeedbackMessageComposer.Compose(_message, _boundTrailer), _id, FeedbackSource.Desktop);
            RaiseDerived();
        }

        IsBusy = true;
        Outcome = null;
        FullReport = null;
        SignInOffered = false;
        try {
            if (_mail is { } mail) {
                // The clipboard helper waits on a child process.
                var mailed = await Task.Run(() => mail(submission), _lifetime.Token);
                if (MailRefusal(mailed) is { } refusal) {
                    Outcome = refusal;
                    if (!mailed.Copied) FullReport = FeedbackMail.Body(submission);
                } else {
                    MarkSent(MailSent(mailed));
                }
                return;
            }

            var result = await _api.SubmitAsync(submission, _lifetime.Token);
            if (result is FeedbackResult.Sent(var email)) {
                ReporterEmail = email;
                MarkSent($"Sent. Replies go to {email}.");
            } else {
                Outcome = FeedbackResultMessages.ForRefusal(result);
            }
        } catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) {
            // The app is quitting; nothing to show.
        } catch (Exception ex) when (_mail is not null) {
            Console.Error.WriteLine($"kcap: could not prepare the feedback email: {ex.GetType().Name}");
            FullReport = FeedbackMail.Body(submission);
            Outcome = $"kcap couldn’t finish preparing the email. Copy the report below into the draft, or email it to {FeedbackMail.Address}.";
        } catch (CapacitorApiException ex) when (ex.Status == 401) {
            Outcome = HomeViewModel.SignInExpiredNotice;
            SignInOffered = _signIn is not null;
        } catch (Exception ex) {
            Console.Error.WriteLine($"kcap: could not send the feedback report: {ex.GetType().Name}");
            Outcome = "Couldn’t send the report. Check your connection and try again.";
        } finally {
            IsBusy = false;
        }
    }

    void MarkSent(string message) {
        SentMessage = message;
        IsSent = true;
        _bound = null;
        _boundTrailer = null;
        _id = Guid.NewGuid();
        RaiseDerived();
    }

    // Without a clipboard copy the form stays up: it is the only sure copy of the report, since a
    // launched mail handler is no proof a draft appeared.
    static string? MailRefusal(FeedbackMailOutcome mailed) => (mailed.Opened, mailed.Draft.CutShort, mailed.Copied) switch {
        (true, _, true)      => null,
        (false, _, true)     => $"Couldn't open a mail app. The report is on your clipboard: paste it into an email to {FeedbackMail.Address}.",
        (true, true, false)  => "Draft opened, cut short to fit a mail link, and the report couldn't be copied. Copy the full report below into the draft.",
        (true, false, false) => $"Draft opened, but the report couldn't be copied. If no draft appeared, copy the report below and email it to {FeedbackMail.Address}.",
        (false, _, false)    => $"Couldn't open a mail app or copy the report. Copy the report below and email it to {FeedbackMail.Address}.",
    };

    static string MailSent(FeedbackMailOutcome mailed) => mailed.Draft.CutShort
        ? "Draft opened, cut short to fit a mail link. The full report is on your clipboard: paste it over the draft's text before sending."
        : "Draft opened in your mail app. Send it from there; a copy is on your clipboard.";

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _subscriptions.Dispose();
    }
}
