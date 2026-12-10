using System.Collections.Frozen;
using System.Reactive.Disposables;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Cli.Ide;

/// <summary>
/// Starts agents for the client. <c>agents/prepare_start</c> says where an agent can start and with what;
/// <c>agents/start</c> launches through the server and answers with the agent's id as soon as the server accepts it. The
/// launch then stands on the agents stream under that id until a lane lists its agent, or shows there as failed.
/// </summary>
internal sealed class LaunchHost : IDisposable {
    /// <summary>The launch feature a server lists once it forwards a base ref to the daemon.</summary>
    internal const string BaseRefFeature = "base-ref/1";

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
    readonly TimeProvider _time;
    readonly Lock _lock = new();
    readonly Dictionary<string, AgentRow> _launched = new(StringComparer.Ordinal);
    readonly Dictionary<string, (DateTimeOffset At, string Reason)> _early = new(StringComparer.Ordinal);
    readonly CompositeDisposable _feeds = new();
    IReadOnlySet<string> _viewerIds = FrozenSet<string>.Empty;
    DaemonStatusDto? _local;
    bool _localAttached, _disposed;

    /// <param name="knownRepositories">This machine's remembered repositories, most recent first.</param>
    public LaunchHost(
            IdeHost host, IDaemonClientService daemon, IServerLane lane, ILaunchClient launch, IAttachmentUploader uploader,
            IAgentDirectory directory, IServerSessionsService sessions, Func<Task<string[]>> knownRepositories,
            Func<string, string> resolveMainRoot, RepoIdentityResolver repoIdentity, string? localMachineId, TimeProvider time) {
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
        _time = time;
    }

    /// <summary>Registers the handlers and starts the feeds; call once, before the loop runs.</summary>
    public void Attach(IdeRpcLoop loop) {
        loop.Handle("agents/prepare_start", PrepareAsync);
        loop.Handle("agents/start", StartAsync);

        _feeds.Add(_lane.LaunchFailures.Subscribe(OnFailure));
        _feeds.Add(_sessions.ViewerIds.Subscribe(ids => { lock (_lock) _viewerIds = ids; }));
        _feeds.Add(_daemon.Snapshots.Subscribe(snapshot => { lock (_lock) _local = snapshot; }));
        _feeds.Add(_daemon.Status.Subscribe(status => { lock (_lock) _localAttached = status.State == AttachState.Connected; }));
    }

    public void Dispose() {
        lock (_lock) _disposed = true;
        _feeds.Dispose();
    }

    async Task<JsonNode?> PrepareAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();

        var daemons = await _lane.GetConnectedDaemonsAsync(ct) ?? [];
        var accounts = await _lane.GetDaemonAccountsAsync(ct);
        var features = await _launch.GetLaunchFeaturesAsync(ct);
        var repositories = await LaunchTargets.ExistingRepositoriesAsync(
            await _knownRepositories(), _daemon.Agents.Items.Select(agent => agent.RepoPath).OfType<string>().Where(path => path.Length > 0),
            _resolveMainRoot);

        DaemonStatusDto? local;
        IReadOnlySet<string> viewers;
        bool attached;
        lock (_lock) (local, viewers, attached) = (_local, _viewerIds, _localAttached);

        var twin = daemons.FirstOrDefault(daemon => LaunchTargets.IsLocalTwin(daemon, _localMachineId, _daemon.DaemonName));
        List<StartRunner> runners = [
            new(_daemon.DaemonName, Local: true, attached, Platform: null, [.. repositories],
                Vendors(local?.Daemon.SupportedVendors, VendorModelMaps.FromStatus(local?.Daemon.VendorModels)),
                Accounts(accounts, _daemon.DaemonName, twin?.SupportsAccountLaunches == true), Attachments: true),
        ];
        foreach (var daemon in LaunchTargets.OwnRemote(daemons, owner => owner is not null && viewers.Contains(owner), _localMachineId, _daemon.DaemonName))
            runners.Add(new(daemon.Name, Local: false, daemon.Connected, daemon.Platform, daemon.RepoPaths ?? [],
                Vendors(daemon.SupportedVendors, VendorModelMaps.FromRegistry(daemon.VendorModels)),
                Accounts(accounts, daemon.Name, daemon.SupportsAccountLaunches), LaunchAttachments.IsCapable(daemon.Version)));

        return JsonSerializer.SerializeToNode(
            new PrepareStartResult([.. runners], features?.Contains(BaseRefFeature)), IdeJsonContext.Default.PrepareStartResult);
    }

    async Task<JsonNode?> StartAsync(JsonObject? parameters, CancellationToken ct) {
        RequireInitialized();
        var request = IdeHost.Read(parameters, IdeJsonContext.Default.StartAgentParams);
        if (string.IsNullOrEmpty(request.Runner) || string.IsNullOrEmpty(request.Repository) || string.IsNullOrEmpty(request.Vendor))
            throw IdeHost.InvalidParams("runner, repository and vendor are required");
        if (request.CodexSandbox is null != request.CodexApproval is null)
            throw IdeHost.InvalidParams("codex_sandbox and codex_approval go together");

        var remote = await RemoteRunnerAsync(request.Runner, ct);
        var files = request.Attachments ?? [];
        if (remote is { } target && files.Length > 0 && !LaunchAttachments.IsCapable(target.Version))
            throw Refused("attachments_unsupported");

        var attachmentIds = files.Length > 0 ? await UploadAsync(files, ct) : null;
        var launch = new LaunchRequest(
            request.Runner, request.Repository, request.Vendor, request.Prompt, request.Model ?? "", request.Effort,
            request.PermissionMode is { } mode ? HostedHarnessCatalog.PermissionModeFor(request.Vendor, mode) : null,
            attachmentIds,
            request.CodexSandbox is { } sandbox ? HostedHarnessCatalog.CodexPostureFor(request.Vendor, sandbox, request.CodexApproval!) : null,
            BaseRef: request.BaseRef, AccountId: request.AccountId, Visibility: request.Visibility);

        var outcome = await _launch.StartAsync(launch, ct);
        if (!outcome.Started)
            throw outcome.Unauthorized
                ? Refused("not_signed_in")
                : Refused(LaunchFailureReasons.Code(outcome.Error ?? ""), outcome.Error is { } error ? LaunchFailureReasons.WithoutHubLead(error) : null);
        if (AgentIds.Normalize(outcome.AgentId) is not { } agentId)
            throw new IdeRpcException(IdeErrorCodes.InternalError, "the server accepted the launch under no usable id");

        var title = AgentRow.TitleFromPrompt(request.Prompt);
        if (remote is { } daemon)
            _directory.AddRemotePlaceholder(outcome.AgentId!, daemon.Name, daemon.OwnerUserId, request.Vendor, request.Repository, title, request.Model);
        else
            _directory.AddPlaceholder(agentId, request.Vendor, request.Repository, title, request.Model);

        var standIn = AgentRow.FromPending(
            new PendingLaunchDto(agentId, request.Vendor, request.Repository, title, _time.GetUtcNow().UtcDateTime, Stage: null),
            remote is null ? _repoIdentity.ForLocalRoot(PlatformPaths.Normalize(_resolveMainRoot(request.Repository))) : RepoIdentity.NoRepository)
            with { Model = string.IsNullOrEmpty(request.Model) ? null : request.Model, DaemonName = request.Runner };
        string? early = null;
        lock (_lock) {
            if (_early.Remove(agentId, out var failure) && _time.GetUtcNow() - failure.At <= EarlyFailureWindow) early = failure.Reason;
            else {
                foreach (var stale in _launched.Where(launch => _time.GetUtcNow().UtcDateTime - launch.Value.CreatedAt > FailureWatch).Select(launch => launch.Key).ToList())
                    _launched.Remove(stale);
                _launched[agentId] = standIn;
            }
        }

        if (early is not null) Fail(agentId, early, standIn);

        return JsonSerializer.SerializeToNode(new StartAgentResult(agentId), IdeJsonContext.Default.StartAgentResult);
    }

    /// <summary>Null for this machine's daemon. Ownership is checked again here, against the server's listing now, since
    /// the one <c>agents/prepare_start</c> read may be stale.</summary>
    async Task<DaemonInfo?> RemoteRunnerAsync(string runner, CancellationToken ct) {
        if (string.Equals(runner, _daemon.DaemonName, StringComparison.Ordinal)) return null;

        IReadOnlySet<string> viewers;
        lock (_lock) viewers = _viewerIds;
        var daemons = await _lane.GetConnectedDaemonsAsync(ct) ?? [];
        return LaunchTargets.OwnRemote(daemons, owner => owner is not null && viewers.Contains(owner), _localMachineId, _daemon.DaemonName)
                .FirstOrDefault(daemon => daemon.Connected && string.Equals(daemon.Name, runner, StringComparison.Ordinal))
            ?? throw Refused("runner_not_found");
    }

    async Task<IReadOnlyList<string>> UploadAsync(string[] paths, CancellationToken ct) {
        if (paths.Length > InputWire.MaxAttachmentsPerPrompt) throw Refused("attachment_unreadable", $"only {InputWire.MaxAttachmentsPerPrompt} files per launch");

        List<StagedAttachment> files = [];
        foreach (var path in paths) {
            byte[]? bytes;
            try {
                await using var stream = File.OpenRead(path);
                bytes = await AttachmentFiles.ReadCappedAsync(stream, ct);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
                throw Refused("attachment_unreadable", path);
            }

            if (bytes is null) throw Refused("attachment_unreadable", $"{path} is over {InputWire.MaxAttachmentBytes / (1024 * 1024)} MB");
            files.Add(new StagedAttachment(Path.GetFileName(path), AttachmentFiles.ContentTypeFor(path), bytes));
        }

        var upload = await _uploader.UploadAsync(files, ct);
        return upload.Kind switch {
            UploadKind.Uploaded     => upload.Ids,
            UploadKind.Unauthorized => throw Refused("not_signed_in"),
            _                       => throw Refused("upload_failed", upload.Reason),
        };
    }

    void OnFailure(LaunchFailure failure) {
        if (AgentIds.Normalize(failure.AgentId) is not { } agentId) return;

        AgentRow? standIn;

        lock (_lock) {
            if (_disposed) return;
            if (!_launched.Remove(agentId, out standIn)) {
                foreach (var stale in _early.Where(early => _time.GetUtcNow() - early.Value.At > EarlyFailureWindow).Select(early => early.Key).ToList())
                    _early.Remove(stale);
                _early[agentId] = (_time.GetUtcNow(), failure.Reason);
                return;
            }
        }

        Fail(agentId, failure.Reason, standIn);
    }

    /// <summary>The failed entry takes the stand-in's place before the stand-in goes, so it keeps what the stand-in showed.
    /// Details follow when the server has them.</summary>
    void Fail(string agentId, string reason, AgentRow standIn) {
        reason = LaunchFailureReasons.WithoutHubLead(reason);
        var failure = new AgentLaunchFailure(LaunchFailureReasons.Code(reason), reason, Details: null);
        _host.FailLaunch(agentId, failure, standIn);
        _directory.RemovePlaceholder(agentId);
        _ = AddDetailsAsync(agentId, failure, standIn);
    }

    async Task AddDetailsAsync(string agentId, AgentLaunchFailure failure, AgentRow standIn) {
        if (await _lane.GetLaunchFailureDetailsAsync(agentId, CancellationToken.None) is { Length: > 0 } details)
            _host.FailLaunch(agentId, failure with { Details = details }, standIn);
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
