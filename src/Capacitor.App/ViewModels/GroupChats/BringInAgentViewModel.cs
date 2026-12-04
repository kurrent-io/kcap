using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The side pane's "BRING IN ANOTHER AGENT" card on a solo hosted session: ask another agent something, joining read-only,
/// or let it continue the work in this chat and worktree. Once an agent joins, the session is a group and the crew bar
/// above the composer takes over.
public sealed class BringInAgentViewModel : ReactiveObject, IDisposable {
    public const string Eyebrow = "BRING IN ANOTHER AGENT";
    public const string Line = "Joins right here — same chat, same worktree.";
    public const string AskRow = "Ask it something";
    public const string ContinueRow = "Let it continue the work";
    const int MaxGlyphs = 3;

    readonly GroupParticipantsViewModel _participants;
    readonly CompositeDisposable _disposables = new();

    /// <param name="continueWith">Null where the session cannot hand its work to another agent.</param>
    public BringInAgentViewModel(GroupParticipantsViewModel participants, InviteChoicesViewModel invite, ContinueWithViewModel? continueWith) {
        _participants = participants;
        Invite = invite;
        ContinueWith = continueWith;
        participants.WhenAnyValue(p => p.IsGroup).Subscribe(_ => Refresh()).DisposeWith(_disposables);
        invite.WhenAnyValue(i => i.IsOffered, i => i.Harnesses).Subscribe(_ => Refresh()).DisposeWith(_disposables);
        if (continueWith is not null) continueWith.WhenAnyValue(c => c.IsOffered).Subscribe(_ => Refresh()).DisposeWith(_disposables);
    }

    public InviteChoicesViewModel Invite { get; }

    public ContinueWithViewModel? ContinueWith { get; }

    /// Where Invite is offered and the session is not a group yet.
    public bool IsShown { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    /// The harnesses the daemon offers beside this session's own, at most three.
    public IReadOnlyList<string> Vendors { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    public bool CanContinue { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    void Refresh() {
        IsShown = Invite.IsOffered && !_participants.IsGroup;
        var vendors = Invite.UninvitedVendors().Take(MaxGlyphs).ToList();
        if (!vendors.SequenceEqual(Vendors)) Vendors = vendors;
        CanContinue = IsShown && ContinueWith?.IsOffered == true;
    }

    public void Dispose() => _disposables.Dispose();
}
