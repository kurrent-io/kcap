using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Ide;

internal static class AgentEntryMapping {
    static readonly AgentViewerRights Owner = new(true, true, true, true, true, true);

    /// <summary>A server row has no agent behind it, so only these origins list one.</summary>
    public static bool IsAgent(AgentRow row) => row.Origin is AgentOrigin.Local or AgentOrigin.Remote or AgentOrigin.Pending;

    /// <param name="wakeUps">Each session's pending wake-ups, by its vendor session id.</param>
    /// <param name="interrupts">Each agent's pending interrupts, by its normalized id.</param>
    public static AgentEntry From(
            AgentRow row, string? localMachineId, string? localDaemonName, IReadOnlySet<string> viewerIds,
            IReadOnlyDictionary<string, SessionWakeUps> wakeUps, IReadOnlyDictionary<string, List<PendingPermissionRequest>> interrupts,
            AgentMessagesSnapshot messages, AgentTakes takes) {
        var local = SessionRowMapping.IsLocal(row);
        var id = SessionRowMapping.AgentId(row);
        var waiting = interrupts.GetValueOrDefault(id);
        var queued = messages.Queue.GetValueOrDefault(id);
        var ownerIsViewer = local ? true : SessionRowMapping.OwnerIsViewer(row, viewerIds);
        var rights = local ? Owner : Rights(row.ViewerRights);
        var held = messages.Held.GetValueOrDefault(id) is { } list && list.ReadUnder == new AgentAccess(ownerIsViewer, rights) ? list.Messages : null;

        return new(
            Id: id,
            Session: SessionRowMapping.KcapId(row),
            Origin: SessionRowMapping.Origin(row.Origin),
            SessionId: SessionRowMapping.SessionId(row),
            Kind: SessionRowMapping.Kind(row.Kind),
            Vendor: row.Vendor,
            Status: SessionRowMapping.Status(row.Status),
            Attention: Attention(AgentAttention.KindOf(row, pending: waiting is not null, answerExpected: waiting?.Any(request => request.IsQuestion) == true)),
            LaunchStage: row.LaunchStage,
            Title: row.Title,
            Model: row.Model,
            Branch: row.Branch,
            RepoKey: row.RepoGroupKey,
            RepoLabel: row.RepoGroupLabel,
            WorktreePath: row.WorktreePath,
            CreatedAt: SessionRowMapping.Utc(row.CreatedAt),
            LastActivityAt: row.LastActivityAt is { } lastActivity ? SessionRowMapping.Utc(lastActivity) : null,
            AwaitingInput: row.AwaitingInput,
            LiveSubagents: row.LiveSubagents,
            Interruption: row.Interruption,
            UsageLimit: row.UsageLimit is { } limit
                ? new(limit.Kind, limit.Summary, limit.Prompt, [.. limit.Options.Select(option => new AgentUsageLimitOption(option.Index, option.Label))])
                : null,
            TerminalDialog: row.TerminalDialog is { } dialog
                ? new(dialog.Heading, dialog.Body, [.. dialog.Options], dialog.Selected, dialog.Screen)
                : null,
            // A local agent's terminal is this machine's, which its owner can type at wherever its kind takes typing.
            TerminalInput: local ? AgentAttention.AcceptsTypedInput(row.Kind) : row.TerminalInput,
            OwnerUserId: row.OwnerUserId,
            OwnerName: row.OwnerName,
            OwnerIsViewer: ownerIsViewer,
            DaemonName: local ? localDaemonName : row.DaemonName,
            MachineId: local ? localMachineId : row.Recording?.MachineId,
            AccountId: row.AccountId ?? row.Recording?.AccountId,
            AccountLabel: row.AccountLabel,
            ViewerRights: rights,
            WakeUps: row.SessionId is { } session && wakeUps.TryGetValue(session, out var pending)
                ? [.. pending.Items.Select(item => new AgentWakeUp(item.WakeUpId.ToString(), item.FireAt, item.Prompt, item.Claimed))]
                : null,
            Interrupts: waiting is null
                ? null
                : [.. waiting.OrderBy(request => request.RequestedAt).ThenBy(request => request.RequestId, StringComparer.Ordinal)
                    .Select(AgentInterruptMapping.From)],
            Queue: queued is null
                ? null
                : [.. queued.Select(item => new AgentQueuedMessage(
                    item.DispatchId == Guid.Empty ? null : item.DispatchId, item.SenderUserId, item.Text, item.DispatchedAt, item.DeliveryState, item.DeliveryReason))],
            Held: held is null
                ? null
                : [.. held.Select(message => new AgentHeldMessage(
                    message.DispatchId, message.SenderUserId, message.SenderName, message.Text, message.State, message.Outcome,
                    message.HeldAt, message.Attachments.Length))],
            Takes: takes);
    }

    static AgentViewerRights? Rights(AgentViewerRightsDto? rights) => rights is null
        ? null
        : new(rights.IsOwner, rights.Reaches, rights.AnswerQuestions, rights.ApproveToolUse, rights.SendWithoutApproval, rights.HoldMessages);

    // A kind added later goes out as other.
    static string Attention(AgentStatusKind kind) => kind switch {
        AgentStatusKind.Failed      => "failed",
        AgentStatusKind.DaemonDown  => "daemon_down",
        AgentStatusKind.Answer      => "answer",
        AgentStatusKind.NeedsYou    => "needs_you",
        AgentStatusKind.Interrupted => "interrupted",
        AgentStatusKind.Starting    => "starting",
        AgentStatusKind.Resuming    => "resuming",
        AgentStatusKind.Working     => "working",
        AgentStatusKind.Idle        => "idle",
        AgentStatusKind.Parked      => "parked",
        AgentStatusKind.Stale       => "stale",
        AgentStatusKind.Done        => "done",
        _                           => "other",
    };
}
