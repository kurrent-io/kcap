using System.Collections.Frozen;
using System.Reactive.Disposables;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Client;
using Capacitor.Remote.Models;
using RepoSessionDto = Capacitor.Remote.Models.RepoSessionDto;

namespace Capacitor.Cli.Ide;

/// <summary>
/// Starts agents for the client. <c>agents/prepare_start</c> says where an agent can start and with what,
/// <c>agents/prepare_resume</c> whether an ended session can start again where it ran, and <c>agents/prepare_next_work</c>
/// where a next-work item can start and what it would be told. <c>agents/start</c> launches any of them through the server
/// and answers with the agent's id as soon as the server accepts it. The launch then stands on the agents stream under
/// that id until a lane lists its agent, or shows there as failed.
/// </summary>
internal sealed class LaunchHost : IDisposable {
    /// <summary>How long a failure for an id no launch has returned yet is kept: the server can report it before the launch's
    /// own answer arrives.</summary>
    static readonly TimeSpan EarlyFailureWindow = TimeSpan.FromMinutes(2);

    /// <summary>How long a launch is watched for a failure. A launch only ever leaves the watch by failing, so without a
    /// limit every one that started would stay.</summary>
    static readonly TimeSpan FailureWatch = TimeSpan.FromHours(1);

    readonly IdeHost _host;
    readonly IDaemonClientService _daemon;
    readonly IServerLane _lane;
    readonly ILaunchClient _launch;
    readonly IAttachmentUploader _uploader;
    readonly IAgentDirectory _directory;
    readonly IServerSessionsService _sessions;
    readonly Func<Task<string[]>> _knownRepositories;
    readonly Func<string, string> _resolveMainRoot;
    readonly RepoIdentityResolver _repoIdentity;
    readonly string? _localMachineId;
    readonly string? _appServerUrl;
    readonly Func<ResumeProbeRequestDto, CancellationToken, Task<ResumeProbeReplyDto?>> _probeResume;
    readonly Func<string, CancellationToken, Task<SessionRowFetch>> _readSession;
    readonly INextWorkApi _nextWork;
    readonly Func<string, string?>? _readOriginUrl;
    readonly Func<HandoffProbeRequestDto, CancellationToken, Task<HandoffProbeReplyDto?>> _probeHandoff;
    readonly LocalCheckoutFinder _finder;
    readonly AgentLookup _lookup;
    readonly TimeProvider _time;
    readonly Lock _lock = new();
    readonly Dictionary<string, AgentRow> _launched = new(StringComparer.Ordinal);
    readonly Dictionary<string, (DateTimeOffset At, string Reason)> _early = new(StringComparer.Ordinal);
    readonly CompositeDisposable _feeds = new();
    readonly CancellationTokenSource _shutdown = new();
    IReadOnlySet<string> _viewerIds = FrozenSet<string>.Empty;
    DaemonStatusDto? _local;
    AttachStatus? _localStatus;
    bool _localAttached, _disposed, _signedOut;
    /// <summary>The server lane's account, so work begun for one account never lands for the next.</summary>
    int? _account;

    /// <summary>The latest failure's details read, which nothing else awaits.</summary>
    internal Task DetailsRead { get; private set; } = Task.CompletedTask;

    /// <param name="knownRepositories">This machine's remembered repositories, most recent first.</param>
    /// <param name="appServerUrl">The server this host signs in to, which the daemon must be on to resume.</param>
    /// <param name="probeResume">The daemon's in-place resume probe.</param>
    /// <param name="readSession">Reads one session from the server by id, for one the sessions listed here do not
    /// hold.</param>
    /// <param name="lookup">Asks the daemon that would start an agent which commands and files it would have.</param>
    public LaunchHost(
            IdeHost host, IDaemonClientService daemon, IServerLane lane, ILaunchClient launch, IAttachmentUploader uploader,
            IAgentDirectory directory, IServerSessionsService sessions, Func<Task<string[]>> knownRepositories,
            Func<string, string> resolveMainRoot, RepoIdentityResolver repoIdentity, string? localMachineId, string? appServerUrl,
            Func<ResumeProbeRequestDto, CancellationToken, Task<ResumeProbeReplyDto?>> probeResume,
            Func<string, CancellationToken, Task<SessionRowFetch>> readSession, INextWorkApi nextWork, TimeProvider time,
            Func<HandoffProbeRequestDto, CancellationToken, Task<HandoffProbeReplyDto?>> probeHandoff,
            AgentLookup lookup,
            Func<string, string?>? readOriginUrl = null, LocalCheckoutFinder? finder = null) {
        _host = host;
        _daemon = daemon;
        _lane = lane;
        _launch = launch;
        _uploader = uploader;
        _directory = directory;
        _sessions = sessions;
        _knownRepositories = knownRepositories;
        _resolveMainRoot = resolveMainRoot;
        _repoIdentity = repoIdentity;
        _localMachineId = localMachineId;
        _appServerUrl = appServerUrl;
        _probeResume = probeResume;
        _readSession = readSession;
        _nextWork = nextWork;
        _readOriginUrl = readOriginUrl;
        _probeHandoff = probeHandoff;
        _lookup = lookup;
        _finder = finder ?? new(repoIdentity);
        _time = time;
    }

    /// <summary>Registers the handlers and starts the feeds; call once, before the loop runs.</summary>
    public void Attach(IdeRpcLoop loop) {
        loop.Handle("agents/prepare_start", PrepareAsync);
        loop.Handle("agents/start", StartAsync);
        loop.HandleAside("agents/prepare_commands", PrepareCommandsAsync);
        loop.HandleAside("agents/prepare_files", PrepareFilesAsync);
        loop.Handle("agents/prepare_resume", PrepareResumeAsync);
        loop.Handle("agents/prepare_next_work", PrepareNextWorkAsync);
        loop.HandleThen("next_work/list", ListNextWorkAsync);
        loop.Handle("agents/prepare_handoff", PrepareHandoffAsync);

        _feeds.Add(_lane.LaunchFailures.Subscribe(OnFailure));
        _feeds.Add(_lane.Status.Subscribe(status => { lock (_lock) _signedOut = status.State == ServerLaneState.SignedOut; }));
        _feeds.Add(_sessions.ViewerIds.Subscribe(ids => { lock (_lock) _viewerIds = ids; }));
        _feeds.Add(_sessions.Identity.Subscribe(OnIdentity));
        _feeds.Add(_daemon.Snapshots.Subscribe(snapshot => { lock (_lock) _local = snapshot; }));
        _feeds.Add(_daemon.Status.Subscribe(status => {
            lock (_lock) (_localStatus, _localAttached) = (status, status.State == AttachState.Connected);
        }));
    }

    public void Dispose() {
        lock (_lock) {
            if (_disposed) return;

            _disposed = true;
        }

        _feeds.Dispose();
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    async Task<JsonNode?> PrepareAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        int? account;
        lock (_lock) account = _account;

        var daemons = await _lane.GetConnectedDaemonsAsync(ct) ?? [];
        var accounts = await _lane.GetDaemonAccountsAsync(ct);
        var features = await _launch.GetLaunchFeaturesAsync(ct);
        var repositories = await LocalRepositoriesAsync();

        DaemonStatusDto? local;
        IReadOnlySet<string> viewers;
        bool attached;
        bool switched;
        lock (_lock) (local, viewers, attached, switched) = (_local, _viewerIds, _localAttached, _account != account);
        // Reads that straddle an account switch would mix the two accounts' runners and vendor accounts.
        if (switched) return await PrepareAsync(parameters, ct);

        Func<string?, bool>? isViewer = viewers.Count == 0 ? null : owner => owner is not null && viewers.Contains(owner);
        var localEntry = LaunchTargets.LocalEntry(daemons, _localMachineId, _daemon.DaemonName, isViewer);
        List<StartRunner> runners = [
            new(_daemon.DaemonName, Local: true, attached, Platform: null, [.. repositories],
                Vendors(local?.Daemon.SupportedVendors, VendorModelMaps.FromStatus(local?.Daemon.VendorModels)),
                Accounts(accounts, _daemon.DaemonName, localEntry?.SupportsAccountLaunches == true), Attachments: true),
        ];
        foreach (var daemon in AddressableRemote(daemons, viewers)) {
            runners.Add(new(daemon.Name, Local: false, daemon.Connected, daemon.Platform, daemon.RepoPaths ?? [],
                Vendors(daemon.SupportedVendors, VendorModelMaps.FromRegistry(daemon.VendorModels)),
                Accounts(accounts, daemon.Name, daemon.SupportsAccountLaunches), LaunchAttachments.IsCapable(daemon.Version)));
        }

        return JsonSerializer.SerializeToNode(
            new PrepareStartResult([.. runners], features?.Contains(ILaunchClient.BaseRefFeature)), IdeJsonContext.Default.PrepareStartResult);
    }

    async Task<JsonNode?> StartAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.StartAgentParams);
        int? account;
        lock (_lock) account = _account;

        if ((request.Resume is not null ? 1 : 0) + (request.NextWork is not null ? 1 : 0) + (request.Handoff is not null ? 1 : 0) > 1)
            throw IdeHost.InvalidParams("a start resumes a session, hands one off or starts next work, only one of them");
        if (request.Message is { } message) {
            if (request.Prompt is not null) throw IdeHost.InvalidParams("send one of prompt or message");
            MessageSpelling.Read(message);
        }

        var (launch, remote) = request switch {
            { Resume: { } resume }   => (await ResumeLaunchAsync(request, resume, ct), null),
            { Handoff: { } handoff } => (await HandoffLaunchAsync(request, handoff, account, ct), null),
            _                        => await PlainLaunchAsync(request, account, ct),
        };

        // The checks and the upload were the last account's; the next one must prepare again.
        lock (_lock)
            if (_account != account) throw Refused("account_changed");
        var outcome = await _launch.StartAsync(launch, ct);
        if (outcome is { Started: false, Unauthorized: false, Unconfirmed: false } && launch.NextWorkTargetKey is not null
         && NextWorkTargets.Refusal(outcome.Error ?? "") is { } claim)
            throw Refused(claim.Code, claim.Sentence);
        if (!outcome.Started)
            throw outcome.Unauthorized ? Refused("not_signed_in")
                : outcome.Unconfirmed ? Refused("unconfirmed", outcome.Error)
                : Refused(LaunchFailureReasons.Code(outcome.Error ?? ""), outcome.Error is { } error ? LaunchFailureReasons.WithoutHubLead(error) : null);
        if (AgentIds.Normalize(outcome.AgentId) is not { } agentId)
            throw new IdeRpcException(IdeErrorCodes.InternalError, "the server accepted the launch under no usable id");

        var title = AgentRow.TitleFromPrompt(launch.Prompt);
        var standIn = StandIn(agentId, launch, title, remote);
        string? early = null;
        // Shown under the lock a switch takes, so a switch either comes first and nothing shows, or after and takes it down.
        lock (_lock) {
            if (_account != account) return JsonSerializer.SerializeToNode(new StartAgentResult(agentId), IdeJsonContext.Default.StartAgentResult);
            if (remote is not null)
                _directory.AddRemotePlaceholder(outcome.AgentId!, remote.Name, remote.OwnerUserId, launch.Vendor, launch.RepoPath, title, ModelOf(launch));
            else
                _directory.AddPlaceholder(agentId, launch.Vendor, launch.RepoPath, title, ModelOf(launch));
            // The id is one the server just minted, so a failure already held for it is this launch's, however long the
            // answer took.
            if (_early.Remove(agentId, out var failure)) early = failure.Reason;
            else {
                foreach (var stale in _launched.Where(entry => _time.GetUtcNow().UtcDateTime - entry.Value.CreatedAt > FailureWatch).Select(entry => entry.Key).ToList())
                    _launched.Remove(stale);
                _launched[agentId] = standIn;
            }
        }

        if (early is not null) Fail(agentId, early, standIn, account);

        return JsonSerializer.SerializeToNode(new StartAgentResult(agentId), IdeJsonContext.Default.StartAgentResult);
    }

    /// <summary>A plain start's launch, on the runner it names.</summary>
    async Task<(LaunchRequest Launch, DaemonInfo? Remote)> PlainLaunchAsync(StartAgentParams request, int? account, CancellationToken ct) {
        if (string.IsNullOrEmpty(request.Runner) || request.Local is not { } local || string.IsNullOrEmpty(request.Repository)
         || string.IsNullOrEmpty(request.Vendor))
            throw IdeHost.InvalidParams("runner, local, repository and vendor are required");
        if (request.CodexSandbox is null != request.CodexApproval is null)
            throw IdeHost.InvalidParams("codex_sandbox and codex_approval go together");

        if (local && !string.Equals(request.Runner, _daemon.DaemonName, StringComparison.Ordinal)) throw Refused("runner_not_found");
        if (request.NextWork is { } nextWork) {
            if (string.IsNullOrEmpty(nextWork.TargetKey)) throw IdeHost.InvalidParams("next_work.target_key is required");
            if (!NextWorkTargets.IsLaunchTarget(nextWork.TargetKey)) throw Refused("target_not_launchable");
        }

        var files = request.Attachments ?? [];
        var remote = local ? null : await RemoteRunnerAsync(request.Runner, files.Length > 0, ct);
        // A server without the feature drops the field and starts from HEAD, which is not what was asked for.
        if (!string.IsNullOrEmpty(request.BaseRef) && (await _launch.GetLaunchFeaturesAsync(ct))?.Contains(ILaunchClient.BaseRefFeature) != true)
            throw Refused("base_ref_unsupported");

        var prompt = await PromptAsync(request, request.Vendor, local ? null : request.Runner, request.Repository, ct);
        var attachmentIds = files.Length > 0 ? await UploadAsync(files, account, ct) : null;
        // The upload takes long enough for the target to be revoked or downgraded under it.
        if (!local && files.Length > 0) remote = await RemoteRunnerAsync(request.Runner, needsAttachments: true, ct);
        return (new LaunchRequest(
            request.Runner, request.Repository, request.Vendor, prompt, request.Model ?? "", request.Effort,
            HostedHarnessCatalog.PermissionModeFor(
                request.Vendor, string.IsNullOrWhiteSpace(request.PermissionMode) ? HostedHarnessCatalog.DefaultPermissionMode : request.PermissionMode),
            attachmentIds,
            request.CodexSandbox is { } sandbox ? HostedHarnessCatalog.CodexPostureFor(request.Vendor, sandbox, request.CodexApproval!) : null,
            BaseRef: request.BaseRef, AccountId: request.AccountId, NextWorkTargetKey: request.NextWork?.TargetKey,
            Visibility: request.Visibility), remote);
    }

    /// <summary>A resume's launch: the session's own vendor in its own directory on this machine, with the launcher's
    /// defaults, checked as <c>agents/prepare_resume</c> checks it, since the server and the daemon may have moved since.
    /// The session decides where and with what, so a start naming any of it, or attaching files, is refused.</summary>
    async Task<LaunchRequest> ResumeLaunchAsync(StartAgentParams request, StartResume resume, CancellationToken ct) {
        if (string.IsNullOrEmpty(resume.SessionId)) throw IdeHost.InvalidParams("resume.session_id is required");
        if (request is not { Runner: null, Local: null, Repository: null, Vendor: null, BaseRef: null, Model: null, Effort: null,
                PermissionMode: null, CodexSandbox: null, CodexApproval: null, AccountId: null, Visibility: null })
            throw IdeHost.InvalidParams("a resume takes only its session and a prompt");
        if (request.Attachments is { Length: > 0 }) throw Refused("attachments_unsupported");

        if (SignedOut()) throw Refused(NotSignedIn);
        var (session, missing) = await SessionAsync(resume.SessionId, ct);
        if (session is null) throw Refused(missing!);
        if (await ResumeRefusalAsync(session, ct) is { } refusal) throw Refused(refusal);

        // It resumes under the account that recorded it, whichever is the default now.
        var recording = session.Recording is { ConfigDir: { Length: > 0 } } recorded ? recorded : null;
        var prompt = await PromptAsync(request, session.Vendor!, null, session.Cwd!, ct, recording?.AccountId, recording?.ConfigDir);
        return ResumeInPlace.Launch(_daemon.DaemonName, session, prompt);
    }

    /// <summary>The first message as the vendor reads it, with each command spelled as the daemon that starts the agent
    /// lists it.</summary>
    /// <param name="runner">The daemon on another computer; null for this one's.</param>
    /// <param name="accountDirectory">The account's store a resumed session recorded, which it resumes under.</param>
    async Task<string?> PromptAsync(
            StartAgentParams request, string vendor, string? runner, string directory, CancellationToken ct, string? accountId = null,
            string? accountDirectory = null) {
        if (request.Message is not { } message) return request.Prompt;
        if (!MessageSpelling.NeedsCommands(message, vendor)) return MessageSpelling.Write(message, vendor, []);

        var query = new CommandsQueryDto(
            Daemon: runner, Vendor: vendor, Directory: directory, AccountId: accountId ?? request.AccountId, AccountDirectory: accountDirectory,
            Expected: [.. MessageSpelling.CommandsIn(message)]);
        var reply = await _lookup.CommandsAsync(query, runner is null, ct);
        if (AgentLookup.Unwritable(reply) is { } reason) throw Refused(reason);

        return MessageSpelling.Write(message, vendor, reply.Commands);
    }

    async Task<JsonNode?> PrepareCommandsAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.PrepareCommandsParams);
        if (string.IsNullOrEmpty(request.Runner) || request.Local is not { } local || string.IsNullOrEmpty(request.Repository)
         || string.IsNullOrEmpty(request.Vendor))
            throw IdeHost.InvalidParams("runner, local, repository and vendor are required");
        if (local && !string.Equals(request.Runner, _daemon.DaemonName, StringComparison.Ordinal)) throw Refused("runner_not_found");

        var query = new CommandsQueryDto(Daemon: request.Runner, Vendor: request.Vendor, Directory: request.Repository, AccountId: request.AccountId);
        var (reply, switched) = await AcrossSwitchAsync(() => _lookup.CommandsAsync(query, local, ct));
        if (switched) return await PrepareCommandsAsync(parameters, ct);

        return JsonSerializer.SerializeToNode(AgentCommandsResult.From(reply), IdeJsonContext.Default.AgentCommandsResult);
    }

    async Task<JsonNode?> PrepareFilesAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.PrepareFilesParams);
        if (string.IsNullOrEmpty(request.Runner) || request.Local is not { } local || string.IsNullOrEmpty(request.Repository) || request.Query is null)
            throw IdeHost.InvalidParams("runner, local, repository and query are required");
        if (local && !string.Equals(request.Runner, _daemon.DaemonName, StringComparison.Ordinal)) throw Refused("runner_not_found");

        var query = new FilesQueryDto(request.Query, Daemon: request.Runner, Directory: request.Repository);
        var (found, switched) = await AcrossSwitchAsync(() => _lookup.FilesAsync(query, local, ct));
        if (switched) return await PrepareFilesAsync(parameters, ct);

        return JsonSerializer.SerializeToNode(new AgentFilesResult(found.Paths, found.Refusal), IdeJsonContext.Default.AgentFilesResult);
    }

    /// <summary>An answer, and whether the account switched while it was asked, which makes it the last account's.</summary>
    async Task<(T Answer, bool Switched)> AcrossSwitchAsync<T>(Func<Task<T>> ask) {
        int? account;
        lock (_lock) account = _account;
        var answer = await ask();
        lock (_lock) return (answer, _account != account);
    }

    async Task<JsonNode?> PrepareResumeAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.PrepareResumeParams);
        if (string.IsNullOrEmpty(request.SessionId)) throw IdeHost.InvalidParams("session_id is required");

        int? account;
        lock (_lock) account = _account;
        var (session, missing) = SignedOut() ? (null, NotSignedIn) : await SessionAsync(request.SessionId, ct);
        var refusal = session is null ? missing : await ResumeRefusalAsync(session, ct);
        bool switched;
        lock (_lock) switched = _account != account;
        // A verdict read across an account switch is the last account's.
        if (switched) return await PrepareResumeAsync(parameters, ct);

        return JsonSerializer.SerializeToNode(new PrepareResumeResult(refusal is null, refusal), IdeJsonContext.Default.PrepareResumeResult);
    }

    async Task<JsonNode?> PrepareNextWorkAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.PrepareNextWorkParams);
        if (string.IsNullOrEmpty(request.TargetKey)) throw IdeHost.InvalidParams("target_key is required");

        var result = NextWorkTargets.IsLaunchTarget(request.TargetKey)
            ? await PreparedAsync(request.TargetKey, ct)
            : new PrepareNextWorkResult("target_not_launchable", null, [], null);
        return JsonSerializer.SerializeToNode(result, IdeJsonContext.Default.PrepareNextWorkResult);
    }

    async Task<PrepareNextWorkResult> PreparedAsync(string targetKey, CancellationToken ct) {
        int? account;
        lock (_lock) account = _account;
        var read = await _nextWork.PrepareLaunchAsync(targetKey, ct);
        // Next work is the viewer's own, so a read straddling an account switch answers for the previous account.
        if (Switched(account)) return await PreparedAsync(targetKey, ct);
        if (read is not { Kind: NextWorkReadKind.Ready, Value: { } prepared }) return new(Unread(read.Kind), null, [], null);

        var local = new HashSet<string>(await LocalRepositoriesAsync(), PlatformPaths.Comparer);
        List<NextWorkCheckout> checkouts = [];
        foreach (var checkout in prepared.Checkouts ?? []) {
            var named = string.Equals(checkout.DaemonName, _daemon.DaemonName, StringComparison.Ordinal);
            // A launch names its daemon only by name, so a checkout on a remote daemon named like this one is unreachable.
            if (named && !local.Contains(PlatformPaths.Normalize(checkout.RepoPath))) continue;
            checkouts.Add(new(checkout.DaemonName, named, checkout.RepoPath, [.. checkout.Vendors ?? []]));
        }
        var localCheckout = prepared.Refusal == "no_matching_daemon" ? await LocalCheckoutAsync(prepared.Repo, ct) : null;
        if (Switched(account)) return await PreparedAsync(targetKey, ct);
        return new(prepared.Refusal, prepared.Repo, [.. checkouts], prepared.Prompt, localCheckout);
    }

    /// <summary>Next work is the viewer's own, so the list is answered again if the client is told of another connection
    /// before the list reaches it.</summary>
    async Task<IdeReply> ListNextWorkAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        // A connection change already decided is written first, so the list is read for the connection the client knows.
        await _host.Outbox.DrainAsync();
        var told = _host.Told;
        var list = await NextWorkAsync(signedOut: told.Server?.State == "signed_out", ct);
        return new(JsonSerializer.SerializeToNode(list, IdeJsonContext.Default.NextWorkListResult), Current: () => _host.StillTold(told.Change));
    }

    async Task<NextWorkListResult> NextWorkAsync(bool signedOut, CancellationToken ct) {
        int? account;
        lock (_lock) account = _account;
        var read = await _nextWork.SnapshotAsync(ct);
        // A read straddling an account switch answers for the previous account, and one finishing after a sign-out for an
        // account no longer here.
        if (Switched(account)) return await NextWorkAsync(signedOut, ct);
        if (signedOut || SignedOut()) read = NextWorkRead<NextWorkSnapshotDto>.SignedOut;
        if (read is not { Kind: NextWorkReadKind.Ready, Value: { } snapshot }) return new(Unread(read.Kind), null, false, false, []);

        var repositories = snapshot.Repos ?? [];
        return new(null, snapshot.AsOf, snapshot.Partial, snapshot.Incomplete, [
            .. (snapshot.Candidates ?? []).Where(candidate => NextWorkTargets.IsLaunchTarget(candidate.TargetKey)).Select(candidate => new NextWorkItem(
                candidate.TargetKey, candidate.TargetKind, candidate.TargetId, candidate.TargetLabel,
                candidate.TargetHref is { } href ? _nextWork.Resolve(href) : null,
                candidate.RepoHash is { } hash && repositories.TryGetValue(hash, out var name) ? name : null, candidate.RepoHash,
                candidate.Arm, candidate.Tier, candidate.Rank, candidate.Because,
                candidate.Facets is { } facets
                    ? new(facets.OthersWaiting, facets.TrackerPriority, facets.IsBug, facets.SightingCount, facets.StalenessDays)
                    : null,
                [.. (candidate.Evidence ?? []).Select(evidence => new NextWorkItemEvidence(
                    evidence.Kind, evidence.Source, evidence.Summary, evidence.Excerpt, evidence.LooseEndId, evidence.SessionId))],
                candidate.TrackerDependent, candidate.TrackerStateAsOf)),
        ]);
    }

    static string Unread(NextWorkReadKind kind) => kind switch {
        NextWorkReadKind.Unavailable => "unavailable",
        NextWorkReadKind.SignedOut   => NotSignedIn,
        _                            => ResumeInPlace.Unknown,
    };

    bool Switched(int? account) {
        lock (_lock) return _account != account;
    }

    async Task<string?> LocalCheckoutAsync(string? repository, CancellationToken ct) {
        var slash = repository?.LastIndexOf('/') ?? -1;
        if (slash <= 0 || slash == repository!.Length - 1) return null;
        // A finder per lookup: it keeps each checkout's origin, which can change under a long-lived host.
        var checkouts = new LocalRepoCheckouts(async () => [.. await LocalRepositoriesAsync()], _readOriginUrl);
        return await checkouts.FindAsync(RepoHashHelper.ComputeRepoHash(repository[..slash], repository[(slash + 1)..]), ct);
    }

    async Task<List<string>> LocalRepositoriesAsync() {
        var agentRepositories = _daemon.Agents.Items.Select(agent => agent.RepoPath).OfType<string>().Where(path => path.Length > 0).ToList();
        return await LaunchTargets.ExistingRepositoriesAsync((await _knownRepositories()).Concat(agentRepositories.Select(_resolveMainRoot)));
    }

    /// <summary>A hand-off's launch on this machine, into the checkout the start names. The checks
    /// <c>agents/prepare_handoff</c> made are made again, and where it starts is read from origin, which decides.</summary>
    async Task<LaunchRequest> HandoffLaunchAsync(StartAgentParams request, StartHandoff handoff, int? account, CancellationToken ct) {
        if (string.IsNullOrEmpty(handoff.SessionId)) throw IdeHost.InvalidParams("handoff.session_id is required");
        if (string.IsNullOrEmpty(request.Repository) || string.IsNullOrEmpty(request.Vendor))
            throw IdeHost.InvalidParams("a hand-off takes the repository and vendor it starts with");
        if (request is not { Runner: null, Local: null, BaseRef: null, Visibility: null })
            throw IdeHost.InvalidParams("a hand-off starts on this machine from where origin says");
        if (request.CodexSandbox is null != request.CodexApproval is null)
            throw IdeHost.InvalidParams("codex_sandbox and codex_approval go together");

        var gate = await HandoffGateAsync(handoff.SessionId, ct);
        if (gate.Refusal is { } refusal) throw Refused(refusal);
        var checkout = PlatformPaths.Normalize(request.Repository);
        if (!gate.Plan!.Checkouts.Contains(checkout, PlatformPaths.Comparer)) throw Refused("checkout_not_offered");

        var verdict = await HandoffProbe.ProbeAsync(gate.Plan with { Checkouts = [checkout] }, localOnly: false, _probeHandoff, ct);
        if (verdict is not { Start: { } start }) throw Refused(verdict.Refusal ?? HandoffProbe.ProbeFailed);

        var files = request.Attachments ?? [];
        if (files.Length > 0) RequireLocalAttachments();
        var prompt = await PromptAsync(request, request.Vendor, null, checkout, ct);
        var attachmentIds = files.Length > 0 ? await UploadAsync(files, account, ct) : null;
        // The upload takes long enough for the daemon to go or be replaced under it.
        if (files.Length > 0) RequireLocalAttachments();
        return new LaunchRequest(
            _daemon.DaemonName, checkout, request.Vendor, prompt, request.Model ?? "", request.Effort,
            HostedHarnessCatalog.PermissionModeFor(
                request.Vendor, string.IsNullOrWhiteSpace(request.PermissionMode) ? HostedHarnessCatalog.DefaultPermissionMode : request.PermissionMode),
            attachmentIds,
            request.CodexSandbox is { } sandbox ? HostedHarnessCatalog.CodexPostureFor(request.Vendor, sandbox, request.CodexApproval!) : null,
            Handoff: start with { SourceSessionId = handoff.SessionId }, AccountId: request.AccountId);
    }

    async Task<JsonNode?> PrepareHandoffAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.PrepareHandoffParams);
        if (string.IsNullOrEmpty(request.SessionId)) throw IdeHost.InvalidParams("session_id is required");
        return JsonSerializer.SerializeToNode(await PreparedHandoffAsync(request.SessionId, ct), IdeJsonContext.Default.PrepareHandoffResult);
    }

    async Task<PrepareHandoffResult> PreparedHandoffAsync(string sessionId, CancellationToken ct) {
        int? account;
        lock (_lock) account = _account;
        var gate = await HandoffGateAsync(sessionId, ct);
        PrepareHandoffResult result;
        if (gate.Plan is not { } plan) result = new(gate.Refusal, gate.Repository, [], null, null);
        else {
            HandoffStartPoint start;
            string? refusal = null;
            if (!gate.LocalProbe) start = new(plan.Checkouts[0], NeedsOrigin: true);
            else {
                var verdict = await HandoffProbe.ProbeAsync(plan, localOnly: true, _probeHandoff, ct);
                refusal = verdict.Refusal;
                start = verdict switch {
                    { Start: { } found } => StartPoint(verdict.Checkout!, found, plan.Target.Branch, verdict.Completeness, verdict.MissingCommits),
                    _                    => new(verdict.Checkout ?? plan.Checkouts[0], NeedsOrigin: true),
                };
            }
            result = refusal is not null
                ? new(refusal, gate.Repository, [.. plan.Checkouts], null, null)
                : new(null, gate.Repository, [.. plan.Checkouts], start, await HandoffDefaultsAsync(gate.Session!, ct));
        }
        // A read across an account switch answers for the previous account.
        if (Switched(account)) return await PreparedHandoffAsync(sessionId, ct);
        return result;
    }

    sealed record HandoffGate(
        string? Refusal, RepoSessionDto? Session = null, string? Repository = null, HandoffProbe.Plan? Plan = null, bool LocalProbe = false);

    /// <summary>What the desktop checks before it offers a hand-off, in its order.</summary>
    async Task<HandoffGate> HandoffGateAsync(string sessionId, CancellationToken ct) {
        if (SignedOut()) return new(NotSignedIn);
        var (session, missing) = await SessionAsync(sessionId, ct);
        if (session is null) return new(missing);
        if (session.Status != "ended") return new(ResumeInPlace.NotEnded, session);
        // Null is no answer at all, which says nothing about the server's version.
        if (await _launch.GetLaunchFeaturesAsync(ct) is not { } features) return new(ResumeInPlace.Unknown, session);
        if (!features.Contains(HandoffWire.Capability)) return new(ResumeInPlace.ServerUnsupported, session);

        AttachStatus? attach;
        DaemonStatusDto? local;
        lock (_lock) (attach, local) = (_localStatus, _local);
        if (attach is not { State: AttachState.Connected }) return new("daemon_not_running", session);
        if (attach.Capabilities?.Contains(HandoffWire.Capability) != true) return new(ResumeInPlace.DaemonUnsupported, session);
        if (!ServerIdentity.SameServer(local?.Daemon.ServerUrl, _appServerUrl)) return new(ResumeInPlace.DaemonOnAnotherServer, session);
        if (Vendors(local?.Daemon.SupportedVendors, null).Length == 0) return new("no_vendor", session);

        var read = await _sessions.ReadHandoffContextAsync(sessionId, ct);
        if (read is not { Outcome: ServerReadOutcome.Ok, Context: { } context })
            return new(read.Outcome == ServerReadOutcome.Unauthorized ? NotSignedIn : ResumeInPlace.Unknown, session);
        if (context is not { RepoOwner: { Length: > 0 } owner, RepoName: { Length: > 0 } name }) return new("no_repository", session);
        var repository = $"{owner}/{name}";
        // The daemon proves a checkout by its origin, which a repository with no remote does not have.
        if (LocalRepository.IsLocal(owner)) return new("no_remote", session, repository);

        var checkouts = await _finder.FindAllAsync(owner, name, session.Cwd, await LocalRepositoriesAsync(), ct);
        if (checkouts.Count == 0) return new(HandoffProbe.NoCheckout, session, repository);
        var plan = new HandoffProbe.Plan(checkouts, owner, name, HandoffProbe.TargetFor(context, context.Branch ?? session.Branch), context.SessionCommits);
        // A daemon without the offline probe would fetch, so it is asked nothing until the start.
        return new(null, session, repository, plan, attach.Capabilities.Contains(HandoffWire.LocalProbeCapability));
    }

    static HandoffStartPoint StartPoint(
            string checkout, HandoffLaunchStart start, string? requestedBranch, string? completeness, IReadOnlyList<string>? missing) =>
        new(checkout, false, start.Branch, start.StartSha, start.PullRequestNumber, start.HeadIsFork ? start.HeadOwner : null,
            Snake(start.Checkout), start.DetachReason == nameof(HandoffDetachReason.None) ? null : Snake(start.DetachReason),
            requestedBranch, Snake(completeness ?? nameof(HandoffCompleteness.Unconfirmed)),
            completeness == nameof(HandoffCompleteness.PartlyMissing) ? missing?.Count ?? 0 : null);

    const string NotSignedIn = "not_signed_in";

    /// <summary>Checked before the files leave, since an upload the launch then cannot use is not taken back.</summary>
    void RequireLocalAttachments() {
        DaemonStatusDto? local;
        AttachStatus? attach;
        lock (_lock) (local, attach) = (_local, _localStatus);
        if (attach is not { State: AttachState.Connected } || !LaunchAttachments.IsCapable(local?.Daemon.Version))
            throw Refused("attachments_unsupported");
    }

    /// <summary>Signed out of the server, which the desktop names before any other reason a session cannot move.</summary>
    bool SignedOut() {
        lock (_lock) return _signedOut;
    }

    static string Snake(string name) => JsonNamingPolicy.SnakeCaseLower.ConvertName(name);

    /// <summary>The session's own vendor, model, effort and permission mode, each where this machine still offers it,
    /// as the desktop seeds its choices.</summary>
    async Task<HandoffDefaults?> HandoffDefaultsAsync(RepoSessionDto session, CancellationToken ct) {
        DaemonStatusDto? local;
        lock (_lock) local = _local;
        var vendors = Vendors(local?.Daemon.SupportedVendors, VendorModelMaps.FromStatus(local?.Daemon.VendorModels));
        if (vendors.FirstOrDefault(vendor => string.Equals(vendor.Id, session.Vendor, StringComparison.OrdinalIgnoreCase)) is not { } offered)
            return null;
        var summary = (await _sessions.ReadSummaryAsync(session.SessionId, ct)).Session;
        var model = offered.Models.FirstOrDefault(listed => string.Equals(listed.Id, summary?.Model, StringComparison.OrdinalIgnoreCase));
        // A model can offer fewer efforts than the vendor's ladder.
        var effort = summary?.Effort is { } level && model?.Efforts.Contains(level, StringComparer.Ordinal) == true ? level : null;
        var mode = summary?.PermissionMode;
        var permissionMode = HostedHarnessCatalog.SupportsPermissionMode(offered.Id) && mode is not null && ClaudePermissionModes.IsOffered(mode) ? mode : null;
        return new(offered.Id, model?.Id, effort, permissionMode);
    }

    /// <summary>The session from the ones listed here, live or ended, else from the server, which holds the ended ones
    /// past the pages read. Where there is none, why not: <c>session_not_found</c>, or <c>unknown</c> where the server
    /// did not answer or cannot read one by id.</summary>
    async Task<(RepoSessionDto? Session, string? Missing)> SessionAsync(string sessionId, CancellationToken ct) {
        // Live first: a live-only read lists a session running again before a full read drops its ended row.
        foreach (var cache in new[] { _sessions.MineLive, _sessions.Live, _sessions.Ended })
            if (cache.Lookup(sessionId) is { HasValue: true } listed) return (listed.Value, null);

        var read = await _readSession(sessionId, ct);
        return read switch {
            { Outcome: ServerReadOutcome.Ok, Row: { } row } => (row, null),
            { Outcome: ServerReadOutcome.Ok }               => (null, "session_not_found"),
            _                                               => (null, ResumeInPlace.Unknown),
        };
    }

    async Task<string?> ResumeRefusalAsync(RepoSessionDto session, CancellationToken ct) {
        AttachStatus? attach;
        DaemonStatusDto? local;
        lock (_lock) (attach, local) = (_localStatus, _local);
        return await ResumeInPlace.RefusalAsync(
            session, _localMachineId, _launch.GetLaunchFeaturesAsync, attach, local?.Daemon.ServerUrl, _appServerUrl, _probeResume, ct);
    }

    static string? ModelOf(LaunchRequest launch) => string.IsNullOrEmpty(launch.Model) ? null : launch.Model;

    /// <summary>What the launch's entry shows when it fails after the directory has let its stand-in go, built as the
    /// directory builds one.</summary>
    AgentRow StandIn(string agentId, LaunchRequest request, string? title, DaemonInfo? remote) {
        var model = ModelOf(request);
        var createdAt = _time.GetUtcNow().UtcDateTime;
        if (remote is { } daemon) {
            var daemonKey = $"{daemon.OwnerUserId}/{daemon.Name}";
            // The repository as the directory names it: a row already listed for the same checkout knows its remote.
            var sibling = _directory.Rows.Items.FirstOrDefault(row => row is { Origin: AgentOrigin.Remote, IsPlaceholder: false }
             && row.DaemonName == daemon.Name && row.OwnerUserId == daemon.OwnerUserId && row.RepoPath == request.RepoPath);
            var repo = sibling is null
                ? RepoIdentityResolver.ForRemote(null, null, request.RepoPath, daemonKey)
                : new RepoIdentity(sibling.RepoGroupKey, sibling.RepoGroupLabel);
            return AgentRow.RemotePlaceholder(agentId, daemon.Name, request.Vendor, request.RepoPath, title, model, createdAt, repo, daemonKey);
        }

        return AgentRow.FromPending(
            new PendingLaunchDto(agentId, request.Vendor, request.RepoPath, title, createdAt, Stage: null),
            _repoIdentity.ForLocalRoot(PlatformPaths.Normalize(_resolveMainRoot(request.RepoPath)))) with { Model = model };
    }

    /// <summary>The viewer's own remote daemons, less any named like this machine's: a launch names its daemon only by
    /// name, so the server could start such a launch on either machine.</summary>
    IEnumerable<DaemonInfo> AddressableRemote(IEnumerable<DaemonInfo> daemons, IReadOnlySet<string> viewers) =>
        LaunchTargets.OwnRemote(daemons, owner => owner is not null && viewers.Contains(owner), _localMachineId, _daemon.DaemonName)
            .Where(daemon => !string.Equals(daemon.Name, _daemon.DaemonName, StringComparison.Ordinal));

    /// <summary>Ownership is checked here against the server's listing now, since the one <c>agents/prepare_start</c> read
    /// may be stale.</summary>
    async Task<DaemonInfo> RemoteRunnerAsync(string runner, bool needsAttachments, CancellationToken ct) {
        IReadOnlySet<string> viewers;
        lock (_lock) viewers = _viewerIds;
        var daemons = await _lane.GetConnectedDaemonsAsync(ct) ?? [];
        var daemon = AddressableRemote(daemons, viewers)
                .FirstOrDefault(daemon => daemon.Connected && string.Equals(daemon.Name, runner, StringComparison.Ordinal))
            ?? throw Refused("runner_not_found");

        return needsAttachments && !LaunchAttachments.IsCapable(daemon.Version) ? throw Refused("attachments_unsupported") : daemon;
    }

    async Task<IReadOnlyList<string>> UploadAsync(string[] paths, int? account, CancellationToken ct) {
        if (paths.Length > InputWire.MaxAttachmentsPerPrompt) throw Refused("attachment_unreadable", $"only {InputWire.MaxAttachmentsPerPrompt} files per launch");

        List<StagedAttachment> files = [];
        foreach (var path in paths) {
            byte[]? bytes;
            try {
                // Shared, since the file can be one an agent is writing.
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bytes = await AttachmentFiles.ReadCappedAsync(stream, ct);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
                throw Refused("attachment_unreadable", path);
            }

            if (bytes is null) throw Refused("attachment_unreadable", $"{path} is over {InputWire.MaxAttachmentBytes / (1024 * 1024)} MB");
            files.Add(new StagedAttachment(Path.GetFileName(path), AttachmentFiles.ContentTypeFor(path), bytes));
        }

        // Checked last, after the reads, since the uploader sends under whichever account is signed in.
        lock (_lock)
            if (_account != account) throw Refused("account_changed");
        var upload = await _uploader.UploadAsync(files, ct);
        return upload.Kind switch {
            UploadKind.Uploaded     => upload.Ids,
            UploadKind.Unauthorized => throw Refused("not_signed_in"),
            _                       => throw Refused("upload_failed", upload.Reason),
        };
    }

    /// <summary>Another account must not read the last one's launches, their failures or their engine details.</summary>
    void OnIdentity(SessionIdentity identity) {
        lock (_lock) {
            if (_account == identity.Account) return;

            var switched = _account is not null;
            _account = identity.Account;
            if (!switched) return;

            foreach (var agentId in _launched.Keys) _directory.RemovePlaceholder(agentId);
            _launched.Clear();
            _early.Clear();
            _host.ForgetFailedLaunches();
        }
    }

    void OnFailure(LaunchFailure failure) {
        if (AgentIds.Normalize(failure.AgentId) is not { } agentId) return;

        AgentRow? standIn;
        int? account;

        lock (_lock) {
            if (_disposed) return;
            account = _account;
            if (!_launched.Remove(agentId, out standIn)) {
                foreach (var stale in _early.Where(early => _time.GetUtcNow() - early.Value.At > EarlyFailureWindow).Select(early => early.Key).ToList())
                    _early.Remove(stale);
                _early[agentId] = (_time.GetUtcNow(), failure.Reason);
                return;
            }
        }

        Fail(agentId, failure.Reason, standIn, account);
    }

    /// <summary>The failed entry takes the stand-in's place before the stand-in goes, so it keeps what the stand-in showed.
    /// Details follow when the server has them.</summary>
    void Fail(string agentId, string reason, AgentRow standIn, int? account) {
        reason = LaunchFailureReasons.WithoutHubLead(reason);
        var failure = new AgentLaunchFailure(LaunchFailureReasons.Code(reason), reason, Details: null);
        // Taken down either way: the server mints each launch its own id, so no other account's stand-in has it.
        var stored = FailFor(account, agentId, failure, standIn);
        _directory.RemovePlaceholder(agentId);
        if (stored) DetailsRead = AddDetailsAsync(agentId, failure, standIn, account);
    }

    /// <summary>Stored under the lock an account switch takes, so a switch either comes first and refuses it or comes
    /// after and forgets it.</summary>
    bool FailFor(int? account, string agentId, AgentLaunchFailure failure, AgentRow standIn, bool onlyHeld = false) {
        lock (_lock) {
            if (_disposed || _account != account) return false;

            _host.FailLaunch(agentId, failure, standIn, onlyHeld);
            return true;
        }
    }

    async Task AddDetailsAsync(string agentId, AgentLaunchFailure failure, AgentRow standIn, int? account) {
        CancellationToken ct;
        lock (_lock) {
            if (_disposed) return;
            ct = _shutdown.Token;
        }

        try {
            if (await _lane.GetLaunchFailureDetailsAsync(agentId, ct) is { Length: > 0 } details)
                FailFor(account, agentId, failure with { Details = details }, standIn, onlyHeld: true);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Shutting down; the failure already shows without its details.
        }
    }

    void RequireInitialized() {
        if (!_host.IsInitialized) throw new IdeRpcException(IdeErrorCodes.NotInitialized, "not_initialized");
    }

    static IdeRpcException Refused(string code, string? reason = null) =>
        new(IdeErrorCodes.StartRefused, "start_refused",
            JsonSerializer.SerializeToNode(new StartRefusal(code, reason), IdeJsonContext.Default.StartRefusal));

    /// <summary>The vendors a runner hosts, each with the runner's own model list where it advertises one.</summary>
    static StartVendor[] Vendors(string[]? supported, IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>? catalog) =>
        [.. HostedHarnessCatalog.Build(supported).Where(option => option.Available).Select(option => {
            var models = catalog?.GetValueOrDefault(option.Vendor) ?? HostedHarnessCatalog.ModelChoicesFor(option.Vendor);
            return new StartVendor(
                option.Vendor, option.Label, option.TransportFamily,
                [.. models.Select(model => new StartModel(model.Slug, model.Label, [.. HostedHarnessCatalog.EffortsFor(models, model.Slug)]))],
                [.. HostedHarnessCatalog.EffortLadder],
                HostedHarnessCatalog.SupportsPermissionMode(option.Vendor) ? Choices(HostedHarnessCatalog.PermissionModes) : null,
                HostedHarnessCatalog.SupportsCodexPosture(option.Vendor) ? Choices(HostedHarnessCatalog.CodexSandboxes) : null,
                HostedHarnessCatalog.SupportsCodexPosture(option.Vendor) ? Choices(HostedHarnessCatalog.CodexApprovals) : null);
        })];

    static StartChoice[] Choices(IReadOnlyList<PermissionModeChoice> choices) =>
        [.. choices.Select(choice => new StartChoice(choice.Token, choice.Label))];

    static StartAccount[]? Accounts(IReadOnlyList<DaemonAccountsDto>? listed, string daemonName, bool supported) =>
        !supported || listed?.FirstOrDefault(row => string.Equals(row.DaemonName, daemonName, StringComparison.Ordinal)) is not { } row
            ? null
            : [.. (row.Accounts ?? []).Select(account => new StartAccount(account.Id, account.Vendor, account.Label, account.Email))];
}
