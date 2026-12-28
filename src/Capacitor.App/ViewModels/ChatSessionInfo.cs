using Capacitor.App.Services;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.App.ViewModels;

/// What the chat pane knows about its session, whichever lane it came from. FeedKey names the
/// transcript to read — a file path locally, the session id remotely — and a change of key
/// rebuilds the rows. Ended is the lane's verdict that nothing more will arrive.
public sealed record ChatSessionInfo(
        string Status, string StatusLabel, string Vendor, string? Model, string? Root, bool? AwaitingInput, bool Ended,
        string ReadOnlyNotice, string? FeedKey,
        // The daemon's count of running subagents; null on the remote lane and from an older daemon.
        int? LiveSubagents = null,
        // The local daemon's usage-limit notice. Null on the remote lane and from an older daemon.
        UsageLimitNoticeDto? UsageLimit = null,
        // The select dialog on the agent's terminal. Null from an older daemon or server.
        TerminalDialogDto? TerminalDialog = null,
        // Why the local daemon could not resume the agent after a restart. Null on the remote lane.
        string? Interruption = null,
        // When the local daemon saw the current turn start. Null on the remote lane and from an older daemon.
        DateTime? WorkingSince = null,
        // The account the session runs under: its directory, its registry id (null for an
        // unregistered default) and its label. Null from an older daemon.
        string? AccountDirectory = null,
        string? AccountId = null,
        string? AccountLabel = null,
        // The local daemon's proof that a turn is running. Null on the remote lane and from an older daemon.
        bool? TurnAttested = null,
        // The local daemon saw no turn follow the launch prompt. Null on the remote lane and from an older daemon.
        bool? LaunchPromptUnconfirmed = null,
        // Claude's sign-in lapsed on the local daemon's screen and has not yet succeeded. Null from an older daemon or the remote lane.
        bool? SignInRequired = null) {
    /// True when this session is waiting on the user. Independent of the status word.
    public bool WaitsOnUser { get; init; }

    /// Both daemon lanes refuse attachments to anything but a plain agent.
    public bool TakesAttachments { get; init; } = true;

    public bool IsOwnedByCurrentUser { get; init; }

    /// A terminal session the daemon steers rather than hosts.
    public bool IsAttached { get; init; }

    /// An attached session whose mod stops its running turn when its owner interrupts it.
    public bool ModInterrupts { get; init; }

    /// Nothing writes the transcript any more. Only the local lane knows: the daemon drops an agent
    /// after completing its journal, while its status reads ended before the agent has exited.
    public bool WriterDone { get; init; }

    /// The machine whose model catalog labels <see cref="Model"/>.
    public ModelHost Host { get; init; } = ModelHost.Unknown;

    /// The daemon dropped the agent before this pane ever saw it.
    public static readonly ChatSessionInfo Gone = new("Completed", "Completed", "", null, null, null, true, "", null);

    public static ChatSessionInfo FromLocal(AgentStatusDto dto, bool ended) => new(
        dto.Status, SessionStatusDots.Label(dto), dto.Vendor, dto.Model,
        // Tool paths are relative to the checkout the agent runs in. An older daemon sends only
        // RepoPath: the repository for a primary, whose worktree beneath it ToolDetail strips, or
        // the borrowed checkout for a reviewer.
        dto.WorktreePath ?? dto.RepoPath, dto.AwaitingInput,
        ended || SessionStatusDots.IsTerminal(dto.Status), ChatTabViewModel.ParticipantNotice(dto), dto.TranscriptPath,
        dto.LiveSubagents, dto.UsageLimit, dto.TerminalDialog, dto.Interruption, dto.WorkingSince,
        dto.AccountDirectory, dto.AccountId, dto.AccountLabel, dto.TurnAttested, dto.LaunchPromptUnconfirmed, dto.SignInRequired) {
        WaitsOnUser = AgentAttention.WaitsOnUser(dto), TakesAttachments = dto.Kind == "agent",
        IsAttached = dto.Kind == AgentActionService.AttachedKind, Host = ModelHost.Local,
    };

    /// `readOnlyNotice` names why the chat cannot be messaged; "" when it can.
    public static ChatSessionInfo FromRemote(AgentRow row, bool ended, string readOnlyNotice = "") => new(
        row.Status, SessionStatusDots.Label(row), row.Vendor, row.Model,
        row.WorktreePath ?? row.RepoPath, row.AwaitingInput, ended || SessionStatusDots.IsTerminal(row.Status), readOnlyNotice, row.SessionId,
        TerminalDialog: row.TerminalDialog,
        AccountDirectory: row.AccountDirectory, AccountId: row.AccountId, AccountLabel: row.AccountLabel) {
        WaitsOnUser = AgentAttention.WaitsOnUser(row), TakesAttachments = row.Kind == "agent",
        IsAttached = row.IsAttached, ModInterrupts = row.ModInterrupts, Host = ModelHost.Of(row),
    };
}
