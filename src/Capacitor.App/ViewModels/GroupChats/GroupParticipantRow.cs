using System.Reactive;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// One agent in the work-context pane's participant list. A re-read updates it in place, so a Make main or Remove in
/// flight keeps its disabled button and its outcome.
public sealed class GroupParticipantRow : ReactiveObject {
    public const string CurrentSession = "Current session";
    public const string OpenSession = "Open session";

    public GroupParticipantRow(string participantId, Func<GroupParticipantRow, Task> makeMain, Func<GroupParticipantRow, Task> leave,
            Action<string, string> openSession) {
        ParticipantId = participantId;
        MakeMainCommand = ReactiveCommand.CreateFromTask(() => makeMain(this), this.WhenAnyValue(r => r.CanMakeMain));
        LeaveCommand = ReactiveCommand.CreateFromTask(() => leave(this), this.WhenAnyValue(r => r.CanLeave));
        OpenSessionCommand = ReactiveCommand.Create<string>(sessionId => {
            if (Sessions.FirstOrDefault(s => s.SessionId == sessionId) is { } session)
                openSession(sessionId, session.Label == CurrentSession ? Label : $"{AgentLabel} · {session.Label}");
        });
    }

    /// hostMayLeave: another agent is main with a running session, so the host's leave leaves the conversation one.
    internal void Update(GroupChatParticipantDto participant, string agentLabel, bool joining, bool groupOpen, bool hostMayLeave = false) {
        Vendor = participant.Vendor;
        AgentLabel = agentLabel;
        Label = participant.Model is { Length: > 0 } model ? $"{agentLabel} · {model}" : agentLabel;
        IsMain = participant.IsMain;
        StateText = participant.State switch {
            GroupChatStates.Failed => GroupChatCopy.JoinFailed(agentLabel),
            _ when joining => "Joining",
            GroupChatStates.Invited => "Invited",
            GroupChatStates.Launching => "Starting",
            GroupChatStates.Stopped => "Stopped",
            GroupChatStates.Left => "Left",
            _ => "",
        };
        CanMakeMain = !IsMain && participant.State != GroupChatStates.Left && groupOpen;
        MakeMainName = $"Make {agentLabel} the main agent";
        CanLeave = (!participant.IsHost || hostMayLeave) && !IsMain && participant.State != GroupChatStates.Left && groupOpen;
        LeaveName = $"Remove {agentLabel} from this conversation";
        List<GroupParticipantSession> sessions = [];
        if (participant.SessionId is { } current)
            sessions.Add(new(current, CurrentSession, OpenSession, $"Open {agentLabel}'s session"));
        for (var i = 0; i < participant.EarlierSessionIds.Length; i++) {
            var label = $"Earlier session {i + 1}";
            sessions.Add(new(participant.EarlierSessionIds[i], label, label, $"Open {agentLabel}'s earlier session {i + 1}"));
        }
        if (!sessions.SequenceEqual(Sessions)) Sessions = sessions;
        if (participant.State == GroupChatStates.Left) Refusal = null;
    }

    public string ParticipantId { get; }
    public string Vendor { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    /// The name the participant goes by in the group, else its harness's display name.
    public string AgentLabel { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    /// <see cref="AgentLabel"/>, then its model when it has one.
    public string Label { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public bool IsMain { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public string StateText {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasStateText));
        }
    } = "";

    public bool HasStateText => StateText.Length > 0;
    public bool CanMakeMain { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string MakeMainName { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public ReactiveCommand<Unit, Unit> MakeMainCommand { get; }
    /// A participant that is not main can be taken out of the conversation; the host only once another agent runs as main.
    public bool CanLeave { get; private set => this.RaiseAndSetIfChanged(ref field, value); }
    public string LeaveName { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";
    public ReactiveCommand<Unit, Unit> LeaveCommand { get; }

    /// The current session first, then the earlier ones in the order the agent left them.
    public IReadOnlyList<GroupParticipantSession> Sessions {
        get;
        private set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasSessions));
        }
    } = [];

    public bool HasSessions => Sessions.Count > 0;
    public ReactiveCommand<string, Unit> OpenSessionCommand { get; }

    /// Why the last Make main or Remove did not go through.
    public string? Refusal {
        get;
        internal set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasRefusal));
        }
    }

    public bool HasRefusal => Refusal is not null;
}
