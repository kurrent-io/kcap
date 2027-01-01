using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// One merged row. Key is SOURCE-scoped ("local:{id}" / "remote:{id}" / "pending:{id}" /
/// "server:{sessionId}") so the lanes can never clobber each other; Id is the logical agent id
/// workspaces bind to, which for a server row is the session id itself.
public sealed record AgentRow(
        string Key, AgentOrigin Origin, string Id, string? SessionId, string Kind, string Vendor, string Status,
        DateTime CreatedAt, string? RepoPath, string? Title, string? Model, string? RequesterDisplay,
        string? WorktreePath, string? WorkLocation, string? BorrowedFrom,
        string? MachineBadge, // remote rows: the daemon name; local rows: null
        string RepoGroupKey, string RepoGroupLabel, string CheckoutKey, string CheckoutLabel,
        // Null means unknown, never "working": the server reports a turn only for an agent the viewer holds in full.
        bool? AwaitingInput = null,
        // The runtime's latest handshake stage on a pending row; null on every published row.
        string? LaunchStage = null,
        // The daemon's count of running subagents; null on a remote or pending row.
        int? LiveSubagents = null,
        // A usage-limit question or notice from the local daemon. Null on a remote or pending row.
        UsageLimitNoticeDto? UsageLimit = null,
        // The select dialog on the agent's terminal. Null on a pending or server row, and from an older server.
        TerminalDialogDto? TerminalDialog = null,
        // Why the local daemon could not resume the agent after a restart; null unless Interrupted.
        string? Interruption = null,
        // The server's owner id for the session; null until the server has listed it.
        string? OwnerUserId = null,
        // The owner's display name or username from the listing, for the initials on another user's row.
        string? OwnerName = null,
        // The owner's picture from the listing, drawn over the initials once it loads.
        string? OwnerAvatarUrl = null,
        // Whether the owner is the signed-in account; null while the server has not said.
        bool? OwnerIsViewer = null,
        DateTime? LastActivityAt = null,
        DateTime? EndedAt = null,
        // The server's stale flag on a live session: no activity for over an hour.
        bool IsStale = false,
        // A live server row no daemon hosts, past the hand-over grace: started in a terminal.
        bool IsTerminalSession = false,
        // The PR links the listing carried for the session; null while no listing row carried the field.
        RepoSessionPullRequests? ListedPullRequests = null,
        // The account the session runs under. Null from an older daemon and on a pending row.
        string? AccountDirectory = null,
        string? AccountId = null,
        // The branch the listing reported; null on a daemon row.
        string? Branch = null,
        // The app's own stand-in on the remote lane, until the registry publishes the launch.
        bool IsPlaceholder = false,
        // Where the listing says the session was recorded; null below ownership, from an older server, and on a daemon row.
        RepoSessionRecordingDto? Recording = null,
        string? AccountLabel = null,
        // Whether the hosted agent's terminal takes typed input from this viewer's hub.
        bool TerminalInput = false,
        // What the viewer may do to a hosted agent on another machine; null from a server with agent privileges off.
        AgentViewerRightsDto? ViewerRights = null,
        // Whether a remote row's CreatedAt is its session's start, from the registry or the listing, rather than its registration time.
        bool CreatedAtIsSessionStart = false,
        // The daemon's launch kind. Null from an older server, which still attaches files.
        string? LaunchKind = null,
        // The listing's repository hash; null on a daemon row, whose repository is known by owner and name.
        string? RepoHash = null,
        // The daemon hosting or steering a remote row, or the one a listed session was recorded by; null on a local or pending row.
        string? DaemonName = null,
        // The session's kcap id, the same on every lane; null until a daemon or the listing names it.
        string? KcapSessionId = null,
        // The kcap id of the session this one continues, from the listing.
        string? ContinuesKcapSessionId = null,
        // The session id as the listing spells it, which for an ACP session may be the server's token of SessionId.
        string? ListedSessionId = null,
        // An attached agent whose mod stops its running turn when its owner interrupts it.
        bool ModInterrupts = false,
        // Whether the local daemon runs the agent in a terminal; null on a remote or pending row, and from an older daemon.
        bool? HasTerminal = null) {

    /// A terminal session a daemon steers rather than hosts, from either lane.
    public bool IsAttached => Kind == AgentKinds.Attached;

    /// A registry row of the local daemon while that daemon neither serves nor starts: the registry still
    /// lists it live until the server notices the disconnect, and nothing can stop or message it meanwhile.
    public const string DaemonDownStatus = "DaemonDown";

    /// A listed session whose flow participant is parked between rounds: no daemon hosts it until the flow resumes it.
    public const string ParkedStatus = "Parked";

    /// A session the server lists as ended; a daemon row's Completed is not this.
    public bool IsEndedSession => Origin == AgentOrigin.Server && Status == "Completed";

    /// Process is gone — Completed/Failed stay in the snapshot until teardown removes the agent.
    public static bool IsTerminalStatus(string? status) => status is "Completed" or "Failed";

    /// Whether the listing recorded the session on the machine whose id is <paramref name="machineId"/>.
    /// A missing id on either side is another machine.
    public bool RecordedOn(string? machineId) =>
        machineId is { Length: > 0 } && Recording?.MachineId is { } recorded && recorded == machineId;

    public static AgentRow FromLocal(AgentStatusDto dto, RepoIdentity repo) => new(
        Key: $"local:{dto.Id}", Origin: AgentOrigin.Local, Id: dto.Id, SessionId: dto.SessionId, Kind: dto.Kind,
        Vendor: dto.Vendor, Status: dto.Status, CreatedAt: dto.CreatedAt, RepoPath: dto.RepoPath,
        Title: dto.Title, Model: dto.Model, RequesterDisplay: dto.RequesterDisplay,
        WorktreePath: dto.WorktreePath, WorkLocation: dto.WorkLocation, BorrowedFrom: dto.BorrowedFrom,
        MachineBadge: null, RepoGroupKey: repo.Key, RepoGroupLabel: repo.Label,
        CheckoutKey: WorktreeKeyFor(dto), CheckoutLabel: "",
        AwaitingInput: dto.AwaitingInput, LiveSubagents: dto.LiveSubagents, UsageLimit: dto.UsageLimit,
        TerminalDialog: dto.TerminalDialog, Interruption: dto.Interruption,
        AccountDirectory: dto.AccountDirectory, AccountId: dto.AccountId, AccountLabel: dto.AccountLabel,
        KcapSessionId: dto.KcapSessionId, HasTerminal: dto.HasTerminal);

    // Qualified: inside this record, CheckoutLabel names the string property.
    public static string WorktreeKeyFor(AgentStatusDto dto) =>
        PlatformPaths.Normalize(Capacitor.Client.CheckoutLabel.CheckoutPathFor(dto) ?? dto.RepoPath ?? "");

    /// An attached agent's daemon steers it from the same machine and hosts nothing, so its row carries neither the
    /// daemon's badge nor its checkout group.
    public static AgentRow FromRemote(AgentInstanceDto dto) {
        var daemonKey = $"{dto.OwnerUserId}/{dto.DaemonName}";
        var attached = dto.Attached;
        var repo = attached && (string.IsNullOrEmpty(dto.RepoOwner) || string.IsNullOrEmpty(dto.RepoName))
            ? RepoIdentity.NoRepository
            : RepoIdentityResolver.ForRemote(dto.RepoOwner, dto.RepoName, dto.RepoPath, daemonKey);
        return new AgentRow(
            Key: $"remote:{dto.AgentId}", Origin: AgentOrigin.Remote, Id: dto.AgentId, SessionId: dto.SessionId,
            Kind: attached ? AgentKinds.Attached : "agent", Vendor: dto.Vendor ?? "", Status: CanonicalRemoteStatus(dto.Status),
            CreatedAt: dto.SessionStartedAt?.UtcDateTime ?? dto.RegisteredAt,
            RepoPath: dto.RepoPath, Title: dto.Title is { Length: > 0 } ? dto.Title : TitleFromPrompt(dto.Prompt),
            Model: dto.Model, RequesterDisplay: null,
            WorktreePath: null, WorkLocation: null, BorrowedFrom: null,
            MachineBadge: attached ? null : dto.DaemonName, RepoGroupKey: repo.Key, RepoGroupLabel: repo.Label,
            CheckoutKey: attached ? "" : $"@{daemonKey}", CheckoutLabel: attached ? "" : $"on {dto.DaemonName}",
            AwaitingInput: dto.AwaitingInput,
            TerminalDialog: dto.TerminalDialog is { } dialog
                ? new TerminalDialogDto(dialog.Heading, dialog.Body, dialog.Options, dialog.Selected, dialog.Screen)
                : null,
            OwnerUserId: dto.OwnerUserId,
            AccountDirectory: dto.AccountDirectory, AccountId: dto.AccountId, AccountLabel: dto.AccountLabel,
            TerminalInput: dto.TerminalInput, ViewerRights: dto.ViewerRights,
            CreatedAtIsSessionStart: dto.SessionStartedAt is not null, LaunchKind: dto.LaunchKind, DaemonName: dto.DaemonName,
            KcapSessionId: dto.KcapSessionId,
            ModInterrupts: attached && dto.ModInterrupts);
    }

    /// A row from the server's listing. The status is the daemon vocabulary the rail already reads:
    /// Running for a live session, Completed for an ended one, with IsEndedSession telling the two
    /// kinds of Completed apart. `hostedPresentation` keeps a live row looking hosted while a daemon
    /// row for the same session has just gone, so a hand-over never flashes as a terminal session.
    /// A parked flow participant has no daemon row by design and can wait hours for its next round,
    /// so it is neither a terminal session nor stale.
    public static AgentRow FromServer(RepoSessionDto dto, bool hostedPresentation) {
        var active = dto.Status == "active";
        var parked = active && dto.Parked;
        var (repoPath, worktreePath, repo) = ListedCheckout(dto);
        return new(
            Key: $"server:{dto.SessionId}", Origin: AgentOrigin.Server, Id: dto.SessionId, SessionId: dto.SessionId,
            Kind: "session", Vendor: dto.Vendor ?? "", Status: parked ? ParkedStatus : !active ? "Completed" : dto.AwaitingInput == true ? "Idle" : "Running",
            CreatedAt: dto.StartedAt.UtcDateTime, RepoPath: repoPath, Title: dto.Title, Model: null, RequesterDisplay: null,
            WorktreePath: worktreePath, WorkLocation: null, BorrowedFrom: null,
            MachineBadge: null, RepoGroupKey: repo.Key, RepoGroupLabel: repo.Label,
            CheckoutKey: "@server", CheckoutLabel: "",
            OwnerUserId: dto.Owner?.UserId, OwnerName: dto.Owner?.DisplayName ?? dto.Owner?.Username,
            OwnerAvatarUrl: dto.Owner?.AvatarUrl,
            LastActivityAt: dto.LastActivityAt.UtcDateTime, EndedAt: dto.EndedAt?.UtcDateTime,
            IsStale: dto.Stale && !parked, IsTerminalSession: active && !parked && !hostedPresentation,
            AwaitingInput: active && !parked ? dto.AwaitingInput : null,
            ListedPullRequests: dto.PullRequests, Branch: dto.Branch, Recording: dto.Recording, DaemonName: dto.Recording?.DaemonName,
            RepoHash: dto.Repo?.Hash ?? dto.PrimaryRepoHash,
            KcapSessionId: ListedKcapSessionId(dto), ContinuesKcapSessionId: dto.ContinuesKcapSessionId, ListedSessionId: dto.SessionId);
    }

    /// The listing's kcap id for its session; an older server lists none, and the id is then derived as the server would.
    public static string? ListedKcapSessionId(RepoSessionDto dto) => dto.KcapSessionId ?? KcapSessionIds.Derive(dto.SessionId);

    /// The checkout a listing names for its session. The listing names only the cwd. A hosted agent's is its worktree,
    /// whose path names the checkout that owns it; any other cwd could be a linked worktree just the same, so it is not
    /// presented as one.
    internal static (string? RepoPath, string? WorktreePath, RepoIdentity Repo) ListedCheckout(RepoSessionDto dto) {
        var agentWorktree = dto.Cwd is { } cwd ? GitRepository.AgentWorktreeOf(cwd) : null;
        var repoPath = agentWorktree?.Owner ?? dto.Cwd;
        return (repoPath, agentWorktree?.Worktree, RepoIdentityResolver.ForRemote(dto.Repo?.Owner, dto.Repo?.Name, repoPath, "server"));
    }

    static string CanonicalRemoteStatus(string status) => status.ToLowerInvariant() switch {
        "starting" => "Starting",
        "running" => "Running",
        "idle" => "Idle",
        "completed" => "Completed",
        "failed" => "Failed",
        _ => status,
    };

    /// A launch the local daemon is still starting: no session, no worktree yet, and it opens as
    /// a local workspace because the daemon will publish it as one.
    public static AgentRow FromPending(PendingLaunchDto dto, RepoIdentity repo) => new(
        Key: $"pending:{dto.Id}", Origin: AgentOrigin.Pending, Id: dto.Id, SessionId: null, Kind: dto.Kind ?? "agent",
        Vendor: dto.Vendor, Status: "Starting", CreatedAt: dto.CreatedAt, RepoPath: dto.RepoPath,
        Title: dto.Title, Model: null, RequesterDisplay: null,
        WorktreePath: null, WorkLocation: null, BorrowedFrom: null,
        MachineBadge: null, RepoGroupKey: repo.Key, RepoGroupLabel: repo.Label,
        CheckoutKey: PlatformPaths.Normalize(dto.RepoPath ?? ""), CheckoutLabel: "",
        LaunchStage: dto.Stage, KcapSessionId: dto.KcapSessionId);

    /// The app's own stand-in for a launch the server accepted before the daemon reports it.
    public static AgentRow Placeholder(
            string agentId, string vendor, string repoPath, string? title, string? model, DateTime createdAt, RepoIdentity repo) =>
        FromPending(new PendingLaunchDto(agentId, vendor, repoPath, title, createdAt, null), repo)
            with { Model = string.IsNullOrEmpty(model) ? null : model };

    /// The app's stand-in for a launch the server accepted at another machine, keyed as the
    /// registry will key the agent so a workspace opened on it follows the real row in place.
    public static AgentRow RemotePlaceholder(
            string agentId, string machine, string vendor, string repoPath, string? title, string? model,
            DateTime createdAt, RepoIdentity repo, string daemonKey) => new(
        Key: $"remote:{agentId}", Origin: AgentOrigin.Remote, Id: agentId, SessionId: null, Kind: "agent",
        Vendor: vendor, Status: "Starting", CreatedAt: createdAt, RepoPath: repoPath,
        Title: title, Model: string.IsNullOrEmpty(model) ? null : model, RequesterDisplay: null,
        WorktreePath: null, WorkLocation: null, BorrowedFrom: null,
        MachineBadge: machine, RepoGroupKey: repo.Key, RepoGroupLabel: repo.Label,
        CheckoutKey: $"@{daemonKey}", CheckoutLabel: $"on {machine}", IsPlaceholder: true, DaemonName: machine);

    public static string? TitleFromPrompt(string? prompt) {
        if (string.IsNullOrWhiteSpace(prompt)) return null;
        var line = prompt.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line is null ? null : line.Length <= 80 ? line : line[..80];
    }
}
