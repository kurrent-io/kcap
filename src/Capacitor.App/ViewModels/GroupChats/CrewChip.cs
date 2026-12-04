using System.Windows.Input;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// One participant in the crew bar: the main or a read-only guest, its status, and what can be done about it. A re-read
/// updates it in place, so an open menu keeps its chip.
public sealed class CrewChip(string participantId) : ReactiveObject {
    public string ParticipantId { get; } = participantId;
    public string Vendor { get; internal set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public string Label { get; internal set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public bool IsMain { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool IsGuest => !IsMain;
    public string StatusText { get; internal set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public CrewTone Tone { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool IsActive => Tone == CrewTone.Active;
    public bool NeedsOwner => Tone == CrewTone.Attention;
    public bool HasFailed => Tone == CrewTone.Failure;
    /// A guest with nothing running, queued, failed or waiting on the owner; it may fold into the idle chip.
    public bool IsIdleGuest { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }
    /// Its turn's Stop, while it runs one.
    public ICommand? StopCommand { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }
    public bool ShowsStop => StopCommand is not null;
    public string StopName => $"Stop {Label}";
    /// The full sentence behind the status, a refusal among them.
    public string? Detail { get; internal set => this.RaiseAndSetIfChanged(ref field, value); }
    public IReadOnlyList<CrewMenuItem> Menu { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    /// When its running turn started counting, and whether that turn is a question; null while nothing runs.
    internal (DateTimeOffset Since, bool IsAsk)? Clock { get; set; }

    /// Replaces the menu only when it reads differently, so an open one keeps its entries.
    internal void SetMenu(IReadOnlyList<CrewMenuItem> menu) {
        if (!CrewMenuItem.SameMenu(menu, Menu)) Menu = menu;
    }

    public string AccessibleName => $"{Label}, {(IsMain ? "main agent" : "read-only guest")}, {StatusText}";

    internal void RaiseDerived() {
        this.RaisePropertyChanged(nameof(IsGuest));
        this.RaisePropertyChanged(nameof(IsActive));
        this.RaisePropertyChanged(nameof(NeedsOwner));
        this.RaisePropertyChanged(nameof(HasFailed));
        this.RaisePropertyChanged(nameof(ShowsStop));
        this.RaisePropertyChanged(nameof(StopName));
        this.RaisePropertyChanged(nameof(AccessibleName));
    }
}
