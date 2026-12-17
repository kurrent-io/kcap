using System.Collections.Frozen;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.Cli.Ide;

/// <summary>
/// Serves the session services to one client: each subscription gets a snapshot of the rows under its git roots,
/// then batched changes to those rows only. A session is one row, under its kcap id, whichever lanes list it; an agent is
/// one row under its agent id, on a stream of its own, since a session can have more than one. Every
/// notification leaves through one queue, in the order it was decided under the lock, so a subscription's snapshot
/// always goes out before its changes.
/// </summary>
internal sealed class IdeHost : IDisposable {
    const int ProtocolVersion = 1;
    static readonly string[] Capabilities = ["sessions/1", "context/1", "agents/1", "interrupts/1", "start/1", "resume/1", "next_work/1", "next_work/2", "handoff/1", "control/1", "input/1", "queue/1", "message/1"];
    static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(100);

    readonly IDaemonClientService _daemon;
    readonly IServerLane _lane;
    readonly IServerSessionsService _sessions;
    readonly IAgentDirectory _directory;
    readonly IObservable<IReadOnlyDictionary<string, SessionWakeUps>> _wakeUpFeed;
    readonly IPermissionService _permissions;
    readonly RepoIdentityResolver _repoIdentity;
    readonly Func<string, string> _resolveMainRoot;
    readonly string? _localMachineId;
    readonly string? _serverUrl;
    readonly Func<Task> _reconnect;
    readonly string _cliVersion;
    readonly ITimer _batch;
    readonly Lock _lock = new();
    readonly Dictionary<string, AgentRow> _rows = new(StringComparer.Ordinal);
    readonly Dictionary<string, IdeSubscription<SessionRow>> _subscriptions = new(StringComparer.Ordinal);
    readonly Dictionary<string, IdeSubscription<JsonNode>> _agentSubscriptions = new(StringComparer.Ordinal);
    readonly IdeOutbox _outbox;
    readonly CompositeDisposable _feeds = new();
    readonly Dictionary<string, PendingPermissionRequest> _pending = new(StringComparer.Ordinal);
    readonly Dictionary<string, FailedLaunch> _failedLaunches = new(StringComparer.Ordinal);
    readonly BehaviorSubject<IReadOnlyDictionary<string, AgentAccess>> _watched = new(FrozenDictionary<string, AgentAccess>.Empty);
    readonly Lock _publishLock = new();
    long _watchedVersion, _publishedVersion;
    IdeRpcLoop? _loop;
    ConnectionChanged? _connection;
    ServerConnection? _toldServer;
    long _serverChanges, _toldChange = -1;
    IReadOnlySet<string> _viewerIds = FrozenSet<string>.Empty;
    IReadOnlyDictionary<string, SessionWakeUps> _wakeUps = FrozenDictionary<string, SessionWakeUps>.Empty;
    AgentMessagesSnapshot _messages = AgentMessagesSnapshot.Empty;
    AttachStatus? _daemonStatus;
    IReadOnlyList<DaemonInfo> _remoteDaemons = [];
    bool _initialized, _announcing, _batchArmed, _changed, _disposed;

    public IdeHost(
            IDaemonClientService daemon, IServerLane lane, IServerSessionsService sessions, IAgentDirectory directory,
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>> wakeUps, IPermissionService permissions, RepoIdentityResolver repoIdentity,
            Func<string, string> resolveMainRoot, string? localMachineId, string? serverUrl, Func<Task> reconnect, TimeProvider time,
            string cliVersion) {
        _daemon = daemon;
        _lane = lane;
        _sessions = sessions;
        _directory = directory;
        _wakeUpFeed = wakeUps;
        _permissions = permissions;
        _repoIdentity = repoIdentity;
        _resolveMainRoot = resolveMainRoot;
        _localMachineId = localMachineId;
        _serverUrl = serverUrl;
        _reconnect = reconnect;
        _cliVersion = cliVersion;
        _batch = time.CreateTimer(_ => Flush(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _outbox = new IdeOutbox((method, parameters) => _loop!.NotifyAsync(method, parameters));
    }

    /// <summary>The one queue every notification of the process leaves through; disposed with this host.</summary>
    public IdeOutbox Outbox => _outbox;

    /// <summary>The ids of the live agents some agents subscription shows: the agents whose interrupts are worth fetching.
    /// Published outside the lock, distinct, and completed when the host is disposed.</summary>
    public IObservable<IReadOnlySet<string>> WatchedAgents =>
        _watched.Select(IReadOnlySet<string> (watched) => watched.Keys.ToFrozenSet(StringComparer.Ordinal)).DistinctUntilChanged(SetEquality.Instance);

    /// <summary>The same live agents, each with what the server says of the viewer's access to it, published with every
    /// change to either.</summary>
    public IObservable<IReadOnlyDictionary<string, AgentAccess>> WatchedAccess => _watched.AsObservable();

    public void ForgetFailedLaunches() {
        lock (_lock) {
            if (_disposed || _failedLaunches.Count == 0) return;

            _failedLaunches.Clear();
            _changed |= _agentSubscriptions.Count > 0;
            Arm();
        }
    }

    /// <summary>Shows a launch as failed under its id, in place of its stand-in, until the process ends. Call before the
    /// stand-in is dropped, so the failed entry keeps what it showed.</summary>
    /// <param name="fallback">What the entry shows when no stand-in has reached the host.</param>
    /// <param name="onlyHeld">Updates an entry still held and adds none, so details read after a dismissal do not bring the
    /// entry back.</param>
    public void FailLaunch(string agentId, AgentLaunchFailure failure, AgentRow fallback, bool onlyHeld = false) {
        if (AgentIds.Normalize(agentId) is not { } id) return;

        lock (_lock) {
            if (_disposed || (onlyHeld && !_failedLaunches.ContainsKey(id))) return;

            var row = _failedLaunches.TryGetValue(id, out var held)
                ? held.Row
                : (_rows.Values.FirstOrDefault(candidate => IsStandIn(candidate) && SessionRowMapping.AgentId(candidate) == id) ?? fallback)
                    with { Status = "Failed", LaunchStage = null };
            _failedLaunches[id] = new FailedLaunch(row, failure);
            _changed |= _agentSubscriptions.Count > 0;
            Arm();
        }
    }

    /// <summary>The row an agents subscription shows for the agent, and whether it is a failed launch this host holds;
    /// null when no lane lists it.</summary>
    public (AgentRow Row, bool FailedLaunch)? Shown(string agentId) {
        if (AgentIds.Normalize(agentId) is not { } id) return null;

        lock (_lock) {
            var row = Ranked(AgentRows().Where(candidate => AgentEntryMapping.IsAgent(candidate) && SessionRowMapping.AgentId(candidate) == id))
                .FirstOrDefault();
            return row is null ? null : (row, _failedLaunches.TryGetValue(id, out var launch) && ReferenceEquals(row, launch.Row));
        }
    }

    /// <summary>Drops a failed launch's entry. False when the host holds none for the agent.</summary>
    public bool DismissFailedLaunch(string agentId) {
        if (AgentIds.Normalize(agentId) is not { } id) return false;

        lock (_lock) {
            if (_disposed || !_failedLaunches.Remove(id)) return false;

            _changed |= _agentSubscriptions.Count > 0;
            Arm();
        }

        _directory.RemovePlaceholder(id);
        return true;
    }

    /// <summary>The server connection the client was last told about, once that notification is on the wire, and which
    /// change of the server connection it was. A connection can come back to a value it had, so the change is what
    /// tells two of them apart.</summary>
    public (ServerConnection? Server, long Change) Told {
        get {
            lock (_lock) return (_toldServer, _toldChange);
        }
    }

    /// <summary>Whether the client has been told of <paramref name="change"/>, and the server connection has not changed since.</summary>
    public bool StillTold(long change) {
        lock (_lock) return _toldChange == change && _serverChanges == change;
    }

    /// <summary>What waits to reach each agent, read with <see cref="WatchedAccess"/>, so it is set after the host is built
    /// and before <see cref="Attach"/>.</summary>
    public IObservable<AgentMessagesSnapshot> Messages { get; set; } = Observable.Never<AgentMessagesSnapshot>();

    /// <summary>The viewer's own daemons on other machines; set before <see cref="Attach"/>.</summary>
    public IObservable<IReadOnlyList<DaemonInfo>> RemoteDaemons { get; set; } = Observable.Never<IReadOnlyList<DaemonInfo>>();

    /// <summary>Whether the viewer owns the agent an agents subscription would show: always for one on this machine, and
    /// for a remote one the server's rights say, or failing those its listing.</summary>
    public bool ViewerOwns(string agentId) {
        if (AgentIds.Normalize(agentId) is not { } id) return false;

        lock (_lock) {
            var row = Ranked(AgentRows().Where(candidate => AgentEntryMapping.IsAgent(candidate) && SessionRowMapping.AgentId(candidate) == id))
                .FirstOrDefault();
            return row is not null
                && (SessionRowMapping.IsLocal(row) || (row.ViewerRights?.IsOwner ?? SessionRowMapping.OwnerIsViewer(row, _viewerIds) == true));
        }
    }

    /// <summary>Whether the client has completed <c>initialize</c>. Read on the request loop, where it is set.</summary>
    public bool IsInitialized => _initialized;

    /// <summary>Registers the handlers and starts the feeds; call once, before the loop runs.</summary>
    public void Attach(IdeRpcLoop loop) {
        if (Interlocked.CompareExchange(ref _loop, loop, null) is not null) throw new InvalidOperationException("The host is already attached.");

        loop.HandleThen("initialize", Initialize);
        loop.HandleThen("sessions/subscribe", Subscribe);
        loop.Handle("sessions/unsubscribe", UnsubscribeAsync);
        loop.HandleThen("sessions/set_scope", SetScope);
        loop.HandleThen("connection/retry", Retry);
        loop.HandleThen("agents/subscribe", SubscribeAgents);
        loop.Handle("agents/unsubscribe", UnsubscribeAgentsAsync);
        loop.Handle("interrupts/answer", AnswerAsync);

        _feeds.Add(_directory.Rows.Connect().Subscribe(OnRows));
        _feeds.Add(_sessions.ViewerIds.Subscribe(OnViewerIds));
        _feeds.Add(_wakeUpFeed.Subscribe(OnWakeUps));
        _feeds.Add(_permissions.Pending.Subscribe(OnPending));
        _feeds.Add(Messages.Subscribe(OnMessages));
        _feeds.Add(_daemon.Status.Subscribe(status => OnTakesChanged(() => _daemonStatus = status)));
        _feeds.Add(RemoteDaemons.Subscribe(daemons => OnTakesChanged(() => _remoteDaemons = daemons)));
        _feeds.Add(_daemon.Status
            .CombineLatest(_lane.Status, (daemon, lane) => ConnectionMapping.From(daemon, _daemon.DaemonName, lane, _serverUrl))
            .Subscribe(OnConnection));
    }

    public void Dispose() {
        lock (_lock) {
            if (_disposed) return;

            _disposed = true;
            _subscriptions.Clear();
            _agentSubscriptions.Clear();
            _batch.Dispose();
            _outbox.Dispose();
        }

        _feeds.Dispose();
        _watched.OnCompleted();
    }

    Task<IdeReply> Initialize(JsonObject? parameters, CancellationToken ct) {
        if (parameters?["protocol_version"] is null) throw InvalidParams("protocol_version is required");

        var request = Read(parameters, IdeJsonContext.Default.InitializeParams);
        if (request.ProtocolVersion != ProtocolVersion)
            throw new IdeRpcException(IdeErrorCodes.UnsupportedProtocol, "unsupported_protocol",
                JsonSerializer.SerializeToNode(new UnsupportedProtocolData([ProtocolVersion], _cliVersion), IdeJsonContext.Default.UnsupportedProtocolData));

        _initialized = true;
        var result = JsonSerializer.SerializeToNode(
            new InitializeResult(ProtocolVersion, _cliVersion, Capabilities, ScopeName()),
            IdeJsonContext.Default.InitializeResult);

        return Task.FromResult(new IdeReply(result, AnnounceConnectionAsync));
    }

    Task AnnounceConnectionAsync() {
        lock (_lock) {
            _announcing = true;
            if (_connection is { } connection) Announce(connection);
        }

        return _outbox.DrainAsync();
    }

    Task<IdeReply> Subscribe(JsonObject? parameters, CancellationToken ct) {
        var subscription = ReadSubscription<SessionRow>(parameters);

        return Task.FromResult(new IdeReply(null, () => StartAsync(subscription)));
    }

    Task<IdeReply> SubscribeAgents(JsonObject? parameters, CancellationToken ct) {
        var subscription = ReadSubscription<JsonNode>(parameters);

        return Task.FromResult(new IdeReply(null, () => StartAgentsAsync(subscription)));
    }

    /// <summary>Resolving the roots reads git metadata, so it runs on the request loop, outside the lock the row feed takes.</summary>
    IdeSubscription<TRow> ReadSubscription<TRow>(JsonObject? parameters) {
        RequireInitialized();
        var request = Read(parameters, IdeJsonContext.Default.SubscribeParams);
        if (string.IsNullOrEmpty(request.SubscriptionId))
            throw InvalidParams("subscription_id is required");
        if (request.GitRoots is null)
            return new(request.SubscriptionId, null);
        if (request.GitRoots.Any(root => root is null))
            throw InvalidParams("git_roots must not hold null");
        // A relative root would resolve against this process's working directory, which is not the client's.
        // A blank one selects nothing, as ProjectScope already treats it.
        if (request.GitRoots.Any(root => !string.IsNullOrWhiteSpace(root) && !Path.IsPathFullyQualified(root)))
            throw InvalidParams("git_roots must be absolute paths");

        return new(request.SubscriptionId, ProjectScope.For(request.GitRoots, _repoIdentity, _resolveMainRoot, _localMachineId));
    }

    /// <summary>The snapshot and the registration are one step under the lock, so every row change lands either in
    /// the snapshot or in a later batch.</summary>
    Task StartAsync(IdeSubscription<SessionRow> subscription) {
        lock (_lock) {
            if (_disposed) return Task.CompletedTask;

            var rows = Shown(subscription);
            foreach (var row in rows) subscription.Sent[row.Id] = row;

            // Registered only once its snapshot is built: a throw above leaves no subscription without one.
            _subscriptions[subscription.Id] = subscription;
            Send("sessions/snapshot", new SessionsSnapshot(subscription.Id, [.. rows]), IdeJsonContext.Default.SessionsSnapshot, subscription);
        }

        return _outbox.DrainAsync();
    }

    /// <inheritdoc cref="StartAsync"/>
    Task StartAgentsAsync(IdeSubscription<JsonNode> subscription) {
        lock (_lock) {
            if (_disposed) return Task.CompletedTask;

            var agents = ShownAgents(subscription);
            foreach (var (agent, node) in agents) subscription.Sent[agent.Id] = node;

            _agentSubscriptions[subscription.Id] = subscription;
            Send("agents/snapshot", new AgentsSnapshot(subscription.Id, [.. agents.Select(shown => shown.Agent)]),
                IdeJsonContext.Default.AgentsSnapshot, () => Holds(_agentSubscriptions, subscription));
        }

        PublishWatched();

        return _outbox.DrainAsync();
    }

    Task<JsonNode?> UnsubscribeAsync(JsonObject? parameters, CancellationToken ct) => UnsubscribeAsync(parameters, _subscriptions);

    Task<JsonNode?> UnsubscribeAgentsAsync(JsonObject? parameters, CancellationToken ct) => UnsubscribeAsync(parameters, _agentSubscriptions);

    async Task<JsonNode?> UnsubscribeAsync<TRow>(JsonObject? parameters, Dictionary<string, IdeSubscription<TRow>> subscriptions) {
        RequireInitialized();
        var request = Read(parameters, IdeJsonContext.Default.UnsubscribeParams);
        if (string.IsNullOrEmpty(request.SubscriptionId)) throw InvalidParams("subscription_id is required");

        lock (_lock) subscriptions.Remove(request.SubscriptionId);
        PublishWatched();

        // Whatever of it is still queued is dropped or written before this reply.
        await _outbox.DrainAsync();

        return null;
    }

    Task<IdeReply> SetScope(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = Read(parameters, IdeJsonContext.Default.SetScopeParams);
        _sessions.Scope = request.Scope switch {
            "mine" => RailScope.Mine,
            "team" => RailScope.Team,
            _      => throw InvalidParams("scope must be mine or team"),
        };

        return Task.FromResult(new IdeReply(null, AnnounceScopeAsync));
    }

    Task AnnounceScopeAsync() {
        // Read outside the lock: the service may publish into the directory, whose feed takes it.
        var scope = ScopeName();
        lock (_lock) Send("sessions/scope_changed", new ScopeChanged(scope), IdeJsonContext.Default.ScopeChanged);

        return _outbox.DrainAsync();
    }

    string ScopeName() => _sessions.Scope == RailScope.Team ? "team" : "mine";

    /// <summary>Announces nothing itself: the status feeds send <c>connection/changed</c> for whatever state the reconnect
    /// moves to.</summary>
    Task<IdeReply> Retry(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();

        return Task.FromResult(new IdeReply(null, _reconnect));
    }

    void OnRows(IChangeSet<AgentRow, string> changes) {
        lock (_lock) {
            if (_disposed) return;

            foreach (var change in changes) {
                if (change.Reason == ChangeReason.Remove) _rows.Remove(change.Key);
                else _rows[change.Key] = change.Current;
            }

            _changed |= Subscribed;

            Arm();
        }
    }

    /// <summary>Who the viewer is decides <c>owner_is_viewer</c> on a row the server has not listed, so every row is
    /// sent again where that changed it.</summary>
    void OnViewerIds(IReadOnlySet<string> ids) {
        lock (_lock) {
            if (_disposed) return;

            _viewerIds = ids;
            _changed |= Subscribed;
            Arm();
        }
    }

    void OnWakeUps(IReadOnlyDictionary<string, SessionWakeUps> wakeUps) {
        lock (_lock) {
            if (_disposed) return;

            _wakeUps = wakeUps;
            _changed |= _agentSubscriptions.Count > 0;
            Arm();
        }
    }

    void OnMessages(AgentMessagesSnapshot messages) {
        lock (_lock) {
            if (_disposed) return;

            _messages = messages;
            _changed |= _agentSubscriptions.Count > 0;
            Arm();
        }
    }

    void OnTakesChanged(Action apply) {
        lock (_lock) {
            if (_disposed) return;

            apply();
            _changed |= _agentSubscriptions.Count > 0;
            Arm();
        }
    }

    void OnPending(IChangeSet<PendingPermissionRequest, string> changes) {
        lock (_lock) {
            if (_disposed) return;

            foreach (var change in changes) {
                if (change.Reason == ChangeReason.Remove) _pending.Remove(change.Key);
                else _pending[change.Key] = change.Current;
            }

            _changed |= _agentSubscriptions.Count > 0;
            Arm();
        }
    }

    bool Subscribed => _subscriptions.Count > 0 || _agentSubscriptions.Count > 0;

    void Arm() {
        if (!_changed || _batchArmed) return;

        _batchArmed = true;
        _batch.Change(BatchWindow, Timeout.InfiniteTimeSpan);
    }

    void Flush() {
        lock (_lock) {
            _batchArmed = false;
            if (_disposed) return;

            foreach (var subscription in _subscriptions.Values) {
                List<SessionRow> upserts = [];
                var shown = Shown(subscription).ToDictionary(row => row.Id, StringComparer.Ordinal);
                foreach (var row in shown.Values) {
                    if (subscription.Sent.TryGetValue(row.Id, out var sent) && sent == row) continue;

                    subscription.Sent[row.Id] = row;
                    upserts.Add(row);
                }

                List<string> removes = [.. subscription.Sent.Keys.Where(id => !shown.ContainsKey(id))];
                foreach (var id in removes) subscription.Sent.Remove(id);

                if (upserts.Count > 0 || removes.Count > 0)
                    Send("sessions/changed", new SessionsChanged(subscription.Id, [.. upserts], [.. removes]), IdeJsonContext.Default.SessionsChanged, subscription);
            }

            foreach (var subscription in _agentSubscriptions.Values) {
                List<AgentEntry> upserts = [];
                var shown = ShownAgents(subscription).ToDictionary(shown => shown.Agent.Id, StringComparer.Ordinal);
                foreach (var (agent, node) in shown.Values) {
                    if (subscription.Sent.TryGetValue(agent.Id, out var sent) && JsonNode.DeepEquals(sent, node)) continue;

                    subscription.Sent[agent.Id] = node;
                    upserts.Add(agent);
                }

                List<string> removes = [.. subscription.Sent.Keys.Where(id => !shown.ContainsKey(id))];
                foreach (var id in removes) subscription.Sent.Remove(id);

                if (upserts.Count > 0 || removes.Count > 0)
                    Send("agents/changed", new AgentsChanged(subscription.Id, [.. upserts], [.. removes]), IdeJsonContext.Default.AgentsChanged,
                        () => Holds(_agentSubscriptions, subscription));
            }

            _changed = false;
        }

        PublishWatched();
    }

    /// <summary>The rows the subscription shows, one per id. Two rows claim one session when a resumed agent's
    /// predecessor is still listed or a twin is unproven: a live agent wins over an ended one, then this machine's
    /// over another's, then the most recently active.</summary>
    List<SessionRow> Shown(IdeSubscription<SessionRow> subscription) =>
        [.. _rows.Values
            .Where(subscription.Selects)
            .Select(row => SessionRowMapping.From(row, _localMachineId, _daemon.DaemonName, _viewerIds))
            .GroupBy(row => row.Id, StringComparer.Ordinal)
            .Select(claims => claims
                .OrderBy(row => Liveness(row.Status))
                .ThenBy(row => Lane(row.Origin))
                .ThenByDescending(row => row.LastActivityAt ?? row.CreatedAt)
                .ThenBy(row => row.AgentId, StringComparer.Ordinal)
                .First())
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.Id, StringComparer.Ordinal)];

    /// <summary>The agents the subscription shows, one per id, each with the JSON it is sent as, so an unchanged agent is
    /// not sent again. An unproven twin lists one agent on two lanes: the claim is settled as a session's is.</summary>
    List<(AgentEntry Agent, JsonNode Node)> ShownAgents(IdeSubscription<JsonNode> subscription) {
        var interrupts = PendingByAgent();

        // Only a failed winner carries the failure: a lane can still list the agent running for a moment.
        return [.. AgentRows()
            .Where(row => AgentEntryMapping.IsAgent(row) && subscription.Selects(row))
            .GroupBy(SessionRowMapping.AgentId, StringComparer.Ordinal)
            .Select(claims => Ranked(claims).First())
            .Select(row => AgentEntryMapping.From(row, _localMachineId, _daemon.DaemonName, _viewerIds, _wakeUps, interrupts, _messages,
                AgentTakesMapping.From(row, _daemonStatus, _remoteDaemons)))
            .Select(agent => agent.Status == "failed" && _failedLaunches.TryGetValue(agent.Id, out var launch)
                ? agent with { LaunchFailure = launch.Failure }
                : agent)
            .OrderBy(agent => agent.CreatedAt)
            .ThenBy(agent => agent.Id, StringComparer.Ordinal)
            .Select(agent => (agent, JsonSerializer.SerializeToNode(agent, IdeJsonContext.Default.AgentEntry)!))];
    }

    /// <summary>A failed launch's entry takes its stand-ins' place, and competes with any row a lane lists for the agent.</summary>
    IEnumerable<AgentRow> AgentRows() =>
        _rows.Values
            .Where(row => !(IsStandIn(row) && _failedLaunches.ContainsKey(SessionRowMapping.AgentId(row))))
            .Concat(_failedLaunches.Values.Select(launch => launch.Row));

    /// <summary>The rows claiming one agent, the one shown first: a live row wins over an ended one, then this machine's over
    /// another's, then the most recently active.</summary>
    static IOrderedEnumerable<AgentRow> Ranked(IEnumerable<AgentRow> claims) =>
        claims
            .OrderBy(row => Liveness(SessionRowMapping.Status(row.Status)))
            .ThenBy(row => Lane(SessionRowMapping.Origin(row.Origin)))
            .ThenByDescending(row => SessionRowMapping.Utc(row.LastActivityAt ?? row.CreatedAt));

    /// <summary>A request whose session has no agent row yet names no agent, so it waits until one does.</summary>
    Dictionary<string, List<PendingPermissionRequest>> PendingByAgent() {
        var byAgent = new Dictionary<string, List<PendingPermissionRequest>>(StringComparer.Ordinal);
        foreach (var request in _pending.Values) {
            if (AgentIds.Normalize(request.AgentId) is not { } agent) continue;

            if (!byAgent.TryGetValue(agent, out var list)) byAgent[agent] = list = [];
            list.Add(request);
        }

        return byAgent;
    }

    /// <summary>Computed under the lock and published after it, so a subscriber that joins sessions never runs under it. Each
    /// set is numbered as it is computed, and one computed before a set already published is dropped: the timer and a request
    /// can publish at once, and the joins follow whichever set comes last.</summary>
    void PublishWatched() {
        IReadOnlyDictionary<string, AgentAccess> watched;
        long version;
        lock (_lock) {
            if (_disposed) return;

            watched = _agentSubscriptions.Values
                .SelectMany(ShownAgents)
                .Where(shown => Liveness(shown.Agent.Status) == 0)
                .Select(shown => shown.Agent)
                .DistinctBy(agent => agent.Id, StringComparer.Ordinal)
                .ToFrozenDictionary(agent => agent.Id, agent => new AgentAccess(agent.OwnerIsViewer, agent.ViewerRights), StringComparer.Ordinal);
            version = ++_watchedVersion;
        }

        lock (_publishLock) {
            if (version < _publishedVersion) return;

            _publishedVersion = version;
            _watched.OnNext(watched);
        }
    }

    async Task<JsonNode?> AnswerAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = Read(parameters, IdeJsonContext.Default.AnswerInterruptParams);
        if (string.IsNullOrEmpty(request.AgentId) || string.IsNullOrEmpty(request.InterruptId) || string.IsNullOrEmpty(request.Action))
            throw InvalidParams("agent_id, interrupt_id and action are required");

        PendingPermissionRequest? target;
        lock (_lock) {
            target = _pending.Values.FirstOrDefault(pending =>
                pending.RequestId == request.InterruptId && AgentIds.Normalize(pending.AgentId) == request.AgentId);
        }

        if (target is null) throw new IdeRpcException(IdeErrorCodes.InterruptNotFound, "interrupt_not_found");

        var outcome = await InterruptAnswers.SendAsync(_permissions, target, request, ct);

        return outcome.Kind switch {
            PermissionResolveKind.Applied        => Result("applied"),
            PermissionResolveKind.AlreadyDecided => Result("already_decided"),
            _ => throw new IdeRpcException(IdeErrorCodes.AnswerFailed, "answer_failed",
                JsonSerializer.SerializeToNode(new AnswerFailure(outcome.Error ?? "unknown"), IdeJsonContext.Default.AnswerFailure)),
        };

        static JsonNode Result(string outcome) =>
            JsonSerializer.SerializeToNode(new AnswerInterruptResult(outcome), IdeJsonContext.Default.AnswerInterruptResult)!;
    }

    /// <summary>A row standing in for a launch until a lane lists its agent.</summary>
    static bool IsStandIn(AgentRow row) => row.Origin == AgentOrigin.Pending || row.IsPlaceholder;

    sealed record FailedLaunch(AgentRow Row, AgentLaunchFailure Failure);

    static int Liveness(string status) => status switch {
        "starting" or "running" or "idle" or "resuming" => 0,
        "completed"                                     => 2,
        _                                               => 1,
    };

    static int Lane(string origin) => origin switch {
        "local"   => 0,
        "remote"  => 1,
        "pending" => 2,
        _         => 3,
    };

    void OnConnection(ConnectionChanged connection) {
        lock (_lock) {
            if (_disposed || connection == _connection) return;

            if (connection.Server != _connection?.Server) _serverChanges++;
            _connection = connection;
            if (_announcing) Announce(connection);
        }
    }

    /// <summary>Call under the lock, so messages queue in the order they were decided. A message for a subscription
    /// is dropped if that subscription has ended or been replaced by the time it would be written.</summary>
    void Send<T>(string method, T message, JsonTypeInfo<T> type, IdeSubscription<SessionRow> owner) =>
        Send(method, message, type, () => Holds(_subscriptions, owner));

    /// <summary>Call under the lock.</summary>
    void Announce(ConnectionChanged connection) {
        var change = _serverChanges;
        _outbox.Send("connection/changed", JsonSerializer.SerializeToNode(connection, IdeJsonContext.Default.ConnectionChanged)!,
            written: () => {
                lock (_lock) (_toldServer, _toldChange) = (connection.Server, change);
            });
    }

    void Send<T>(string method, T message, JsonTypeInfo<T> type, Func<bool>? live = null) =>
        _outbox.Send(method, JsonSerializer.SerializeToNode(message, type)!, live);

    bool Holds<TRow>(Dictionary<string, IdeSubscription<TRow>> subscriptions, IdeSubscription<TRow> subscription) {
        lock (_lock) return subscriptions.TryGetValue(subscription.Id, out var current) && current == subscription;
    }

    void RequireInitialized() {
        if (!_initialized) throw new IdeRpcException(IdeErrorCodes.NotInitialized, "not_initialized");
    }

    internal static T Read<T>(JsonObject? parameters, JsonTypeInfo<T> type) where T : class {
        if (parameters is null) throw InvalidParams("params are required");

        try {
            return parameters.Deserialize(type) ?? throw InvalidParams("params are required");
        } catch (JsonException) {
            throw InvalidParams("params do not match the method");
        }
    }

    internal static IdeRpcException InvalidParams(string message) => new(IdeErrorCodes.InvalidParams, message);

    sealed class SetEquality : IEqualityComparer<IReadOnlySet<string>> {
        public static readonly SetEquality Instance = new();

        public bool Equals(IReadOnlySet<string>? x, IReadOnlySet<string>? y) => x is not null && y is not null && x.SetEquals(y);

        public int GetHashCode(IReadOnlySet<string> set) => set.Count;
    }
}
