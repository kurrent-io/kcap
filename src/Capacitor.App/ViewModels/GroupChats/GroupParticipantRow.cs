using System.Reactive;
using System.Reactive.Linq;
using Capacitor.Remote.Models;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// One agent in the work-context pane's participant list.
public sealed class GroupParticipantRow : ReactiveObject {
    public const string CurrentSession = "Current session";
    public const string OpenSession = "Open session";

    public GroupParticipantRow(GroupChatParticipantDto participant, string agentLabel, bool joining, bool groupOpen,
            Func<GroupParticipantRow, Task> makeMain, Action<string, string> openSession) {
        ParticipantId = participant.ParticipantId;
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
        List<GroupParticipantSession> sessions = [];
        if (participant.SessionId is { } current)
            sessions.Add(new(current, CurrentSession, OpenSession, $"Open {agentLabel}'s session"));
        for (var i = 0; i < participant.EarlierSessionIds.Length; i++) {
            var label = $"Earlier session {i + 1}";
            sessions.Add(new(participant.EarlierSessionIds[i], label, label, $"Open {agentLabel}'s earlier session {i + 1}"));
        }
        Sessions = sessions;
        MakeMainCommand = ReactiveCommand.CreateFromTask(() => makeMain(this), Observable.Return(CanMakeMain));
        OpenSessionCommand = ReactiveCommand.Create<string>(sessionId => {
            if (Sessions.FirstOrDefault(s => s.SessionId == sessionId) is { } session)
                openSession(sessionId, session.Label == CurrentSession ? Label : $"{AgentLabel} · {session.Label}");
        });
    }

    public string ParticipantId { get; }
    public string Vendor { get; }
    /// The harness's display name alone.
    public string AgentLabel { get; }
    /// The harness's display name, then its model when it has one.
    public string Label { get; }
    public bool IsMain { get; }
    public string StateText { get; }
    public bool HasStateText => StateText.Length > 0;
    public bool CanMakeMain { get; }
    public string MakeMainName { get; }
    public ReactiveCommand<Unit, Unit> MakeMainCommand { get; }
    /// The current session first, then the earlier ones in the order the agent left them.
    public IReadOnlyList<GroupParticipantSession> Sessions { get; }
    public bool HasSessions => Sessions.Count > 0;
    public ReactiveCommand<string, Unit> OpenSessionCommand { get; }

    /// Why the last Make main did not go through.
    public string? Refusal {
        get;
        internal set {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasRefusal));
        }
    }

    public bool HasRefusal => Refusal is not null;
}
