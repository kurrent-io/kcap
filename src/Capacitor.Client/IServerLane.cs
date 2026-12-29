using Capacitor.Cli.Core.Http;
using Eventuous.SignalR;

namespace Capacitor.Client;

public enum ServerLaneState { Dormant, Connecting, Connected, Retrying, SignedOut }

/// Subject is the signed-in account's
/// "sub" claim on a Connected status, for detecting a re-auth as a different account. Epoch
/// identifies the connection generation that published this status: it advances on every restart
/// and every park, so a caller that captures it off one Connected status can hand it back to
/// re-validate a delayed decision (a park request, say) against whatever the lane is running now.
/// Failure is set on a Retrying status only when the attempt got no answer at all: the server is down or
/// unreachable, which no sign-in repairs. An answer of any kind, a refusal included, leaves it null.
public sealed record ServerLaneStatus(
    ServerLaneState State, string? Detail = null, string? Subject = null,
    int Epoch = 0, ConnectionFailure? Failure = null);

public sealed record LaunchFailure(string AgentId, string Reason);

public interface IServerLane {
    /// Replay-1; initial value (Dormant) published synchronously at construction.
    IObservable<ServerLaneStatus> Status { get; }
    IObservable<System.Reactive.Unit> AgentInstancesChanged { get; }
    /// Some live agent the viewer holds in full moved its tool call, turn, plan or review; names no agent.
    IObservable<System.Reactive.Unit> AgentActivityChanged { get; }
    IObservable<System.Reactive.Unit> DaemonsChanged { get; }
    IObservable<System.Reactive.Unit> DaemonAccountsChanged { get; }
    IObservable<LaunchFailure> LaunchFailures { get; }
    IObservable<string> PermissionPending { get; }
    IObservable<PermissionRespondedPing> PermissionResponded { get; }
    IObservable<ServerPermissionRequest> PermissionRequests { get; }
    IObservable<ServerElicitationRequest> ElicitationRequests { get; }
    IObservable<string> SessionAccessChanged { get; }
    /// A session the server lists started, changed, ended, was renamed or was deleted.
    IObservable<SessionPush> SessionPushes { get; }
    IObservable<PendingInputUpdate> PendingInputChanged { get; }
    /// The agent whose held messages changed, for its owner and the sender.
    IObservable<string> HeldMessagesChanged { get; }
    /// The signed-in user's notification inbox changed.
    IObservable<System.Reactive.Unit> NotificationsChanged { get; }
    /// Null when the lane has no live connection right now.
    Task<IReadOnlyList<Capacitor.Remote.Models.DaemonInfo>?> GetConnectedDaemonsAsync(CancellationToken ct);
    /// Null when the lane has no live connection right now, or the call failed.
    Task<IReadOnlyList<Capacitor.Remote.Models.DaemonAccountsDto>?> GetDaemonAccountsAsync(CancellationToken ct);
    /// The log lines behind a launch failure, served only to the user who launched the agent. Null when
    /// there are none, the caller is not that user, or the call failed.
    Task<string?> GetLaunchFailureDetailsAsync(string agentId, CancellationToken ct);
    Task<HubCallOutcome> RequestStopAgentAsync(string agentId, CancellationToken ct);
    Task<HubCallOutcome> SubscribeToChatAsync(string sessionId, CancellationToken ct);
    Task<HubCallOutcome> UnsubscribeFromChatAsync(string sessionId, CancellationToken ct);
    Task<HubCallOutcome> RegisterSessionAccessWatchAsync(string sessionId, CancellationToken ct);
    IObservable<TerminalOutputFrame> TerminalOutput { get; }
    IObservable<TerminalSize> TerminalDimensions { get; }
    /// A live tail from the position after `fromPosition` (null: the start). Completes when the
    /// lane has no live hub, when the connection goes away, or when the stream is subscribed
    /// again; throws HubException on a refused subscribe at the first MoveNextAsync.
    IAsyncEnumerable<StreamEventEnvelope> TailStreamAsync(string stream, ulong? fromPosition, CancellationToken ct);
    Task<HubCallOutcome> SubscribeToTerminalAsync(string agentId, CancellationToken ct);
    Task<HubCallOutcome> UnsubscribeFromTerminalAsync(string agentId, CancellationToken ct);
    Task<HubCallOutcome> RequestResizeTerminalAsync(string agentId, int cols, int rows, CancellationToken ct);
    Task<HubCallOutcome> ReleaseResizeTerminalAsync(string agentId, CancellationToken ct);
    Task<HubCallOutcome> SendUserInputAsync(string agentId, string text, IReadOnlyList<string> attachmentIds, CancellationToken ct);

    /// Sends text and reads whether the server accepted it, held it for the owner's approval or dropped it. The receipt is
    /// null on a server without the receipted method, which sends the same way and does not say; one it answered but that
    /// cannot be read is a failed call.
    async Task<(HubCallOutcome Outcome, Capacitor.Remote.Models.SendUserInputReceiptDto? Receipt)> SendUserInputWithReceiptAsync(
            string agentId, string text, CancellationToken ct) =>
        (await SendUserInputAsync(agentId, text, [], ct).ConfigureAwait(false), null);
    /// Asks the daemon running an agent, or the one named to start it, which commands it has. Null when the lane has no
    /// live connection or the call failed.
    Task<Capacitor.Cli.Core.LocalIpc.CommandsQueryReplyDto?> QueryCommandsAsync(Capacitor.Cli.Core.LocalIpc.CommandsQueryDto query, CancellationToken ct) =>
        Task.FromResult<Capacitor.Cli.Core.LocalIpc.CommandsQueryReplyDto?>(null);

    /// Asks the daemon running an agent, or the one named to start it, for the files a message can mention. Null when the
    /// lane has no live connection or the call failed.
    Task<Capacitor.Cli.Core.Files.FileSearchResult?> QueryFilesAsync(Capacitor.Cli.Core.LocalIpc.FilesQueryDto query, CancellationToken ct) =>
        Task.FromResult<Capacitor.Cli.Core.Files.FileSearchResult?>(null);
    Task<HubCallOutcome> DiscardQueuedInputAsync(string agentId, Guid dispatchId, CancellationToken ct);
    Task<HubCallOutcome> SendSpecialKeyAsync(string agentId, string key, CancellationToken ct);
    Task<HubCallOutcome> SendTerminalInputAsync(string agentId, byte[] data, CancellationToken ct);
}
