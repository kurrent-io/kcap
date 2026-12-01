using System.Reactive;
using System.Reactive.Linq;
using Capacitor.Remote.Models;
using Eventuous.SignalR;

namespace Capacitor.Client;

/// Paired with <see cref="NoRemoteAgents"/>: a lane that never connects.
public sealed class NoServerLane : IServerLane {
    public IObservable<ServerLaneStatus> Status { get; } = Observable.Return(new ServerLaneStatus(ServerLaneState.Dormant));
    public IObservable<Unit> AgentInstancesChanged => Observable.Never<Unit>();
    public IObservable<Unit> AgentActivityChanged => Observable.Never<Unit>();
    public IObservable<Unit> DaemonsChanged => Observable.Never<Unit>();
    public IObservable<Unit> DaemonAccountsChanged => Observable.Never<Unit>();
    public IObservable<LaunchFailure> LaunchFailures => Observable.Never<LaunchFailure>();
    public IObservable<string> PermissionPending => Observable.Never<string>();
    public IObservable<PermissionRespondedPing> PermissionResponded => Observable.Never<PermissionRespondedPing>();
    public IObservable<ServerPermissionRequest> PermissionRequests => Observable.Never<ServerPermissionRequest>();
    public IObservable<ServerElicitationRequest> ElicitationRequests => Observable.Never<ServerElicitationRequest>();
    public IObservable<string> SessionAccessChanged => Observable.Never<string>();
    public IObservable<SessionPush> SessionPushes => Observable.Never<SessionPush>();
    public IObservable<PendingInputUpdate> PendingInputChanged => Observable.Never<PendingInputUpdate>();
    public IObservable<string> HeldMessagesChanged => Observable.Never<string>();
    public IObservable<Unit> NotificationsChanged => Observable.Never<Unit>();
    public IObservable<string> GroupChatChanged => Observable.Never<string>();
    public Task<IReadOnlyList<DaemonInfo>?> GetConnectedDaemonsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DaemonInfo>?>(null);
    public Task<IReadOnlyList<DaemonAccountsDto>?> GetDaemonAccountsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DaemonAccountsDto>?>(null);
    public Task<string?> GetLaunchFailureDetailsAsync(string agentId, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<HubCallOutcome> RequestStopAgentAsync(string agentId, CancellationToken ct) =>
        Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> SubscribeToChatAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> UnsubscribeFromChatAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> RegisterSessionAccessWatchAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult(HubCallOutcome.NotConnected);
    public Task<(HubCallOutcome Outcome, GroupChatDetailDto? Detail)> SubscribeToGroupChatAsync(string groupId, CancellationToken ct) =>
        Task.FromResult<(HubCallOutcome, GroupChatDetailDto?)>((HubCallOutcome.NotConnected, null));
    public Task<HubCallOutcome> UnsubscribeFromGroupChatAsync(string groupId, CancellationToken ct) =>
        Task.FromResult(HubCallOutcome.NotConnected);
    public IObservable<TerminalOutputFrame> TerminalOutput => Observable.Never<TerminalOutputFrame>();
    public IObservable<TerminalSize> TerminalDimensions => Observable.Never<TerminalSize>();
    public IAsyncEnumerable<StreamEventEnvelope> TailStreamAsync(string stream, ulong? fromPosition, CancellationToken ct) =>
        AsyncEnumerable.Empty<StreamEventEnvelope>();
    public Task<HubCallOutcome> SubscribeToTerminalAsync(string agentId, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> UnsubscribeFromTerminalAsync(string agentId, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> RequestResizeTerminalAsync(string agentId, int cols, int rows, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> ReleaseResizeTerminalAsync(string agentId, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> SendUserInputAsync(string agentId, string text, IReadOnlyList<string> attachmentIds, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> DiscardQueuedInputAsync(string agentId, Guid dispatchId, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> SendSpecialKeyAsync(string agentId, string key, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
    public Task<HubCallOutcome> SendTerminalInputAsync(string agentId, byte[] data, CancellationToken ct) => Task.FromResult(HubCallOutcome.NotConnected);
}
