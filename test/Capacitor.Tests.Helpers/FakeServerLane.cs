using ReactiveUnit = System.Reactive.Unit;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Capacitor.Client;
using Capacitor.Remote.Models;
using Eventuous.SignalR;

namespace Capacitor.Tests.Helpers;

/// The call logs are appended from whatever thread the service under test dispatched its hub call
/// on and read from the test thread, so each is an immutable snapshot swapped atomically — a plain
/// List drops entries and throws mid-enumeration.
[SuppressMessage("Design", "CA1001", Justification = "A fake's subjects live for one test.")]
public sealed class FakeServerLane : IServerLane {
    public BehaviorSubject<ServerLaneStatus> StatusSubject { get; } = new(new(ServerLaneState.Dormant));
    public Subject<ReactiveUnit> AgentsChangedSubject { get; } = new();
    public Subject<ReactiveUnit> AgentActivitySubject { get; } = new();
    public Subject<ReactiveUnit> DaemonsChangedSubject { get; } = new();
    public Subject<ReactiveUnit> DaemonAccountsChangedSubject { get; } = new();
    public Subject<LaunchFailure> LaunchFailuresSubject { get; } = new();
    public Subject<string> PermissionPendingSubject { get; } = new();
    public Subject<PermissionRespondedPing> PermissionRespondedSubject { get; } = new();
    public Subject<ServerPermissionRequest> PermissionRequestsSubject { get; } = new();
    public Subject<ServerElicitationRequest> ElicitationsSubject { get; } = new();
    public Subject<string> SessionAccessChangedSubject { get; } = new();
    public Subject<SessionPush> SessionPushesSubject { get; } = new();
    public Subject<PendingInputUpdate> PendingInputSubject { get; } = new();
    public Subject<string> HeldMessagesSubject { get; } = new();
    public Subject<ReactiveUnit> NotificationsSubject { get; } = new();
    public Subject<TerminalOutputFrame> TerminalOutputSubject { get; } = new();
    public Subject<TerminalSize> TerminalDimensionsSubject { get; } = new();
    public Func<Task<IReadOnlyList<DaemonInfo>?>> DaemonsHandler { get; set; } = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([]);
    public Func<Task<IReadOnlyList<DaemonAccountsDto>?>> DaemonAccountsHandler { get; set; } = () => Task.FromResult<IReadOnlyList<DaemonAccountsDto>?>([]);
    public Func<string, Task<HubCallOutcome>> StopHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<Guid, Task<HubCallOutcome>> DiscardHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<string, Task<HubCallOutcome>> SubscribeChatHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<string, Task<HubCallOutcome>> UnsubscribeChatHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<string, Task<HubCallOutcome>> AccessWatchHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    /// Returns the exception a tail throws at its first MoveNextAsync, or null to tail normally.
    public Func<string, ulong?, Exception?> TailHandler { get; set; } = (_, _) => null;
    public Func<string, Task<HubCallOutcome>> TerminalSubscribeHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<string, Task<HubCallOutcome>> TerminalUnsubscribeHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<string, Task<HubCallOutcome>> UserInputHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<string, Task<HubCallOutcome>> SpecialKeyHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    public Func<byte[], Task<HubCallOutcome>> TerminalInputHandler { get; set; } = _ => Task.FromResult(HubCallOutcome.Ok);
    ImmutableList<string> _stops = [], _chatSubscribes = [], _chatUnsubscribes = [], _accessWatches = [], _calls = [];
    ImmutableList<(string Stream, ulong? From)> _tails = [];
    ImmutableList<string> _terminalSubscribes = [], _terminalUnsubscribes = [], _resizeReleases = [];
    ImmutableList<(string AgentId, int Cols, int Rows)> _resizes = [];
    ImmutableList<(string AgentId, string Text)> _userInputs = [];
    ImmutableList<(string AgentId, string[] Ids)> _userInputAttachments = [];
    ImmutableList<(string AgentId, string Key)> _specialKeys = [];
    ImmutableList<(string AgentId, byte[] Data)> _terminalInputs = [];
    readonly Dictionary<string, Channel<StreamEventEnvelope>> _tailChannels = new(StringComparer.Ordinal);
    readonly Lock _tailLock = new();

    public ImmutableList<string> Stops => Volatile.Read(ref _stops);
    public ImmutableList<string> ChatSubscribes => Volatile.Read(ref _chatSubscribes);
    public ImmutableList<string> ChatUnsubscribes => Volatile.Read(ref _chatUnsubscribes);
    public ImmutableList<string> AccessWatches => Volatile.Read(ref _accessWatches);
    public ImmutableList<string> Calls => Volatile.Read(ref _calls);
    public ImmutableList<(string Stream, ulong? From)> Tails => Volatile.Read(ref _tails);
    public ImmutableList<string> TerminalSubscribes => Volatile.Read(ref _terminalSubscribes);
    public ImmutableList<string> TerminalUnsubscribes => Volatile.Read(ref _terminalUnsubscribes);
    public ImmutableList<(string AgentId, int Cols, int Rows)> Resizes => Volatile.Read(ref _resizes);
    public ImmutableList<string> ResizeReleases => Volatile.Read(ref _resizeReleases);
    public ImmutableList<(string AgentId, string Text)> UserInputs => Volatile.Read(ref _userInputs);
    public ImmutableList<(string AgentId, string[] Ids)> UserInputAttachments => Volatile.Read(ref _userInputAttachments);
    public ImmutableList<(string AgentId, string Key)> SpecialKeys => Volatile.Read(ref _specialKeys);
    public ImmutableList<(string AgentId, byte[] Data)> TerminalInputs => Volatile.Read(ref _terminalInputs);

    static void Append<T>(ref ImmutableList<T> list, T item) => ImmutableInterlocked.Update(ref list, static (l, i) => l.Add(i), item);

    public IObservable<ServerLaneStatus> Status => StatusSubject;
    public IObservable<ReactiveUnit> AgentInstancesChanged => AgentsChangedSubject;
    public IObservable<ReactiveUnit> AgentActivityChanged => AgentActivitySubject;
    public IObservable<ReactiveUnit> DaemonsChanged => DaemonsChangedSubject;
    public IObservable<ReactiveUnit> DaemonAccountsChanged => DaemonAccountsChangedSubject;
    public IObservable<LaunchFailure> LaunchFailures => LaunchFailuresSubject;
    public IObservable<string> PermissionPending => PermissionPendingSubject;
    public IObservable<PermissionRespondedPing> PermissionResponded => PermissionRespondedSubject;
    public IObservable<ServerPermissionRequest> PermissionRequests => PermissionRequestsSubject;
    public IObservable<ServerElicitationRequest> ElicitationRequests => ElicitationsSubject;
    public IObservable<string> SessionAccessChanged => SessionAccessChangedSubject;
    public IObservable<SessionPush> SessionPushes => SessionPushesSubject;
    public IObservable<PendingInputUpdate> PendingInputChanged => PendingInputSubject;
    public IObservable<string> HeldMessagesChanged => HeldMessagesSubject;
    public IObservable<ReactiveUnit> NotificationsChanged => NotificationsSubject;
    public IObservable<TerminalOutputFrame> TerminalOutput => TerminalOutputSubject;
    public IObservable<TerminalSize> TerminalDimensions => TerminalDimensionsSubject;
    public Task<IReadOnlyList<DaemonInfo>?> GetConnectedDaemonsAsync(CancellationToken ct) => DaemonsHandler();
    public Task<IReadOnlyList<DaemonAccountsDto>?> GetDaemonAccountsAsync(CancellationToken ct) => DaemonAccountsHandler();

    public Func<string, Task<string?>> LaunchFailureDetailsHandler { get; set; } = _ => Task.FromResult<string?>(null);
    public Task<string?> GetLaunchFailureDetailsAsync(string agentId, CancellationToken ct) => LaunchFailureDetailsHandler(agentId);

    public Task<HubCallOutcome> RequestStopAgentAsync(string agentId, CancellationToken ct) {
        Append(ref _calls, $"stop:{agentId}");
        Append(ref _stops, agentId);
        return StopHandler(agentId);
    }

    public Task<HubCallOutcome> SubscribeToChatAsync(string sessionId, CancellationToken ct) {
        Append(ref _calls, $"chat:{sessionId}");
        Append(ref _chatSubscribes, sessionId);
        return SubscribeChatHandler(sessionId);
    }

    public Task<HubCallOutcome> UnsubscribeFromChatAsync(string sessionId, CancellationToken ct) {
        Append(ref _calls, $"unchat:{sessionId}");
        Append(ref _chatUnsubscribes, sessionId);
        return UnsubscribeChatHandler(sessionId);
    }

    public Task<HubCallOutcome> RegisterSessionAccessWatchAsync(string sessionId, CancellationToken ct) {
        Append(ref _calls, $"watch:{sessionId}");
        Append(ref _accessWatches, sessionId);
        return AccessWatchHandler(sessionId);
    }

    /// The channel is in place before the tail shows in Tails, which is the moment tests start
    /// pushing to it.
    public async IAsyncEnumerable<StreamEventEnvelope> TailStreamAsync(string stream, ulong? fromPosition, [EnumeratorCancellation] CancellationToken ct) {
        // A push resumes the feed on this thread. A pool-queued continuation is what a later poll misses.
        var channel = Channel.CreateUnbounded<StreamEventEnvelope>(new UnboundedChannelOptions {
            AllowSynchronousContinuations = true,
        });
        lock (_tailLock) _tailChannels[stream] = channel;
        Append(ref _tails, (stream, fromPosition));
        Append(ref _calls, $"tail:{stream}@{fromPosition?.ToString(CultureInfo.InvariantCulture) ?? "start"}");
        if (TailHandler(stream, fromPosition) is { } error) {
            lock (_tailLock) {
                if (_tailChannels.TryGetValue(stream, out var current) && current == channel) _tailChannels.Remove(stream);
            }
            throw error;
        }
        await foreach (var envelope in channel.Reader.ReadAllAsync(ct)) yield return envelope;
    }

    /// Delivers an event to the live tail of its stream; a stream nobody tails buffers nothing.
    public void PushStreamEvent(StreamEventEnvelope envelope) {
        Channel<StreamEventEnvelope>? channel;
        lock (_tailLock) _tailChannels.TryGetValue(envelope.Stream, out channel);
        channel?.Writer.TryWrite(envelope);
    }

    /// Ends the live tail the way a dropped connection does: the enumeration completes.
    public void CloseTail(string stream) {
        Channel<StreamEventEnvelope>? channel;
        lock (_tailLock) _tailChannels.Remove(stream, out channel);
        channel?.Writer.TryComplete();
    }

    public Task<HubCallOutcome> SubscribeToTerminalAsync(string agentId, CancellationToken ct) {
        Append(ref _calls, $"terminal:{agentId}");
        Append(ref _terminalSubscribes, agentId);
        return TerminalSubscribeHandler(agentId);
    }

    public Task<HubCallOutcome> UnsubscribeFromTerminalAsync(string agentId, CancellationToken ct) {
        Append(ref _calls, $"unterminal:{agentId}");
        Append(ref _terminalUnsubscribes, agentId);
        return TerminalUnsubscribeHandler(agentId);
    }

    public Task<HubCallOutcome> RequestResizeTerminalAsync(string agentId, int cols, int rows, CancellationToken ct) {
        Append(ref _calls, $"resize:{agentId}:{cols}x{rows}");
        Append(ref _resizes, (agentId, cols, rows));
        return Task.FromResult(HubCallOutcome.Ok);
    }

    public Task<HubCallOutcome> ReleaseResizeTerminalAsync(string agentId, CancellationToken ct) {
        Append(ref _calls, $"release:{agentId}");
        Append(ref _resizeReleases, agentId);
        return Task.FromResult(HubCallOutcome.Ok);
    }

    public Task<HubCallOutcome> SendUserInputAsync(string agentId, string text, IReadOnlyList<string> attachmentIds, CancellationToken ct) {
        Append(ref _calls, $"input:{agentId}");
        Append(ref _userInputs, (agentId, text));
        Append(ref _userInputAttachments, (agentId, attachmentIds.ToArray()));
        return UserInputHandler(agentId);
    }

    /// <summary>What the server passes back from a daemon about an agent's commands; null as with no live connection.</summary>
    public Func<Capacitor.Cli.Core.LocalIpc.CommandsQueryDto, Capacitor.Cli.Core.LocalIpc.CommandsQueryReplyDto?> QueryCommands { get; set; } = _ => null;

    public Task<Capacitor.Cli.Core.LocalIpc.CommandsQueryReplyDto?> QueryCommandsAsync(Capacitor.Cli.Core.LocalIpc.CommandsQueryDto query, CancellationToken ct) =>
        Task.FromResult(QueryCommands(query));

    /// <summary>What the server passes back from a daemon's file search; null as with no live connection.</summary>
    public Func<Capacitor.Cli.Core.LocalIpc.FilesQueryDto, Capacitor.Cli.Core.Files.FileSearchResult?> QueryFiles { get; set; } = _ => null;

    public Task<Capacitor.Cli.Core.Files.FileSearchResult?> QueryFilesAsync(Capacitor.Cli.Core.LocalIpc.FilesQueryDto query, CancellationToken ct) =>
        Task.FromResult(QueryFiles(query));

    public Task<HubCallOutcome> DiscardQueuedInputAsync(string agentId, Guid dispatchId, CancellationToken ct) => DiscardHandler(dispatchId);

    /// <summary>What a receipted send answers once the hub took it; null as from a server without the receipted method.</summary>
    public Func<string, SendUserInputReceiptDto?> Receipt { get; set; } = _ => null;

    public async Task<(HubCallOutcome Outcome, SendUserInputReceiptDto? Receipt)> SendUserInputWithReceiptAsync(
            string agentId, string text, CancellationToken ct) {
        var outcome = await SendUserInputAsync(agentId, text, [], ct);
        return (outcome, outcome.Result == HubCallResult.Ok ? Receipt(agentId) : null);
    }

    public Task<HubCallOutcome> SendSpecialKeyAsync(string agentId, string key, CancellationToken ct) {
        Append(ref _calls, $"key:{agentId}:{key}");
        Append(ref _specialKeys, (agentId, key));
        return SpecialKeyHandler(agentId);
    }

    public Task<HubCallOutcome> SendTerminalInputAsync(string agentId, byte[] data, CancellationToken ct) {
        Append(ref _calls, $"input:{agentId}:{Convert.ToBase64String(data)}");
        Append(ref _terminalInputs, (agentId, data));
        return TerminalInputHandler(data);
    }
}
