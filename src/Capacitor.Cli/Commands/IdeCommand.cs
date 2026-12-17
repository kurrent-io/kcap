using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Plans;
using Capacitor.Cli.Core.WakeUps;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Client.Mutation;

namespace Capacitor.Cli.Commands;

/// <summary>
/// Serves the session services, and a session's work item and plan, to one client over stdin and stdout until the client
/// closes stdin. It reads the local daemon and the server, and changes them only to start, stop, dismiss, rename or message an
/// agent, to cancel its turn, or to answer its permission request or question: a daemon that is not running is reported,
/// never started.
/// </summary>
public sealed class IdeCommand(
        DaemonStore daemons, ProfileContext profiles, ICredentialSource credentials, ICapacitorHttpClient http,
        TimeProvider time, ConfigRoot config, LocalRoot localRoot, UserHome home, AccountStore accounts) {
    /// <summary>How long shutdown waits for the server connection and the daemon client to close before exiting anyway.</summary>
    static readonly TimeSpan CloseBudget = TimeSpan.FromSeconds(3);

    /// <summary>How long shutdown waits for a write already in flight before leaving the writer to the process exit.</summary>
    static readonly TimeSpan WriteDrain = TimeSpan.FromSeconds(1);

    static readonly Task<MutationOutcome> Refused =
        Task.FromResult<MutationOutcome>(new MutationOutcome.Refused("daemon_changes_refused", RecoverySurface.None));

    public async Task<int> HandleAsync() {
        var stdout = Console.OpenStandardOutput();
        // stdout carries protocol lines only, so anything else written to Console.Out lands on stderr.
        Console.SetOut(Console.Error);

        using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        var writer = new StreamWriter(stdout, new UTF8Encoding(false));
        using var loop = new IdeRpcLoop(reader, writer);

        var daemon = DaemonClientService.CreateResolved(daemons, profiles.Resolution, time, (_, _) => Refused);
        var lane = new ServerConnectionService(profiles, credentials, time, localRoot) {
            LaunchFailureDetailsFetch = ServerLaunchFailureHttp.Details(http, profiles),
        };
        var sessions = new ServerSessionsService(
            lane, ServerSessionsService.HttpFetch(http, profiles), ServerSessionsService.HttpOwners(http, profiles), time,
            onUnauthorized: lane.ParkSignedOut, fetchSummary: ServerSearchHttp.Summary(http, profiles),
            fetchHandoffContext: ServerSearchHttp.HandoffContext(http, profiles));
        var remoteAgents = new RemoteAgentsService(
            lane, RemoteAgentsService.HttpFetch(http, profiles), time: time, onUnauthorized: lane.ParkSignedOut,
            postRename: RemoteAgentsService.HttpRename(http, profiles));
        var repoIdentity = new RepoIdentityResolver();
        var machineId = new MachineId(config).ReadPersisted();
        var directory = new AgentDirectory(
            daemon, remoteAgents, lane, repoIdentity, GitRepository.ResolveMainRepoRoot,
            () => machineId, profiles.Resolution.ServerUrl, time, sessions);
        var wakeUpSource = new ServerWakeUpSource(config, profiles, ClientsFrom<SessionWakeUpsClient>(http));
        var wakeUps = new PendingWakeUps(directory, wakeUpSource, time, WakeUpLane.SignIns(lane.Status, wakeUpSource.InvalidateAuthentication));
        using var shutdown = new CancellationTokenSource();
        using var shown = new BehaviorSubject<bool>(false);
        var ops = new LocalControlOps(daemons, daemon.DaemonName, time);
        var permissions = new PermissionService(
            daemon, ops,
            ct => WhileShown.PermissionEventsAsync(shown, subscribed => PermissionSubscription.RunAsync(daemons, daemon.DaemonName, subscribed), ct),
            time, shutdown.Token, ServerSessionHttp.Responder(http, profiles), sessionAgents: directory.SessionAgents);
        var access = new SessionAccessService(lane, time);
        var interrupts = new SessionInterruptLog(
            ServerSessionHttp.SessionEventsReader(http, profiles), lane, readPending: ServerSessionHttp.PendingInterruptsReader(http, profiles));
        var permissionFeed = new ServerPermissionFeed(lane, access, permissions, interrupts, directory.VendorOfSession, time);
        var reconnect = new HostReconnect(daemon.Status, daemon.RestartLoopAsync, lane.Status, () => lane.RestartAsync(), Console.Error);
        var host = new IdeHost(
            daemon, lane, sessions, directory, WakeUpLane.WhileSignedIn(wakeUps.Changes, lane.Status), permissions, repoIdentity, GitRepository.ResolveMainRepoRoot, machineId,
            profiles.Resolution.ServerUrl, reconnect.ReconnectAsync, time, CapacitorVersion.Current());
        var workContext = new ServerWorkContextSource(config, profiles, ClientsFrom<WorkContextClient>(http), time);
        var plans = new ServerPlanSource(config, profiles, ClientsFrom<SessionPlansClient>(http));
        var heldApi = new HeldMessagesApi(http, profiles);
        // Subscribed before the joins, so an agent is counted as shown before the join whose queue it keeps begins.
        var messages = new AgentMessages(
            lane.PendingInputChanged, lane.HeldMessagesChanged, lane.Status, directory.SessionAgents, host.WatchedAccess, access.EstablishedSessions, heldApi);
        host.Messages = messages.Changes;
        host.RemoteDaemons = remoteAgents.Daemons;
        // A pending prompt reaches the server lane only for a session it has joined, so it joins those of the agents shown.
        var joins = new SessionAccessLeases(
            directory.SessionAgents.CombineLatest(host.WatchedAgents, Watched), access.Acquire, TaskPoolScheduler.Default);
        using var showing = host.WatchedAgents.Subscribe(agents => shown.OnNext(agents.Count > 0));
        var context = new ContextHost(workContext, plans, lane.Status, profiles.Resolution.ServerUrl, time, host.Outbox, () => host.IsInitialized);
        var probes = new HarnessCommandProbes(home, time, shutdown.Token);
        var launches = new LaunchHost(
            host, daemon, lane, lane, new ServerAttachmentUploader(http, profiles), directory, sessions,
            new RepoPathStore(config, time).GetSortedPathsAsync, GitRepository.ResolveMainRepoRoot, repoIdentity, machineId,
            profiles.Resolution.ServerUrl, ops.ProbeResumeAsync, ServerSessionsService.HttpSession(http, profiles), new NextWorkApi(http, profiles), time,
            ops.ProbeHandoffAsync, probes,
            id => accounts.TryLoad()?.Accounts?.FirstOrDefault(account => account.Id == id) is { } account ? new(account.Directory, account.Id, account.Label) : null);
        var control = new AgentControlHost(host, ops, lane, remoteAgents, daemon.Status,
            (agentId, key, ct) => LocalTerminalKeys.PressAsync(daemons.SocketPath(daemon.DaemonName), agentId, key, time, ct),
            heldApi, messages.Decided, probes);

        try {
            host.Attach(loop);
            context.Attach(loop);
            launches.Attach(loop);
            control.Attach(loop);
            daemon.Start();
            lane.Start();

            await loop.RunAsync(CancellationToken.None);
        } finally {
            await shutdown.CancelAsync();
            await CloseSteps.RunAsync([
                ("launches", () => Close(launches)),
                ("work context", () => Close(context)),
                ("host", () => Close(host)),
                ("agent messages", () => Close(messages)),
                ("session joins", () => Close(joins)),
                ("interrupt feed", () => Close(permissionFeed)),
                ("session access", () => Close(access)),
                ("interrupts", () => Close(permissions)),
                ("work item reads", workContext.DisposeAsync),
                ("plan reads", plans.DisposeAsync),
                ("wake-ups", () => Close(wakeUps)),
                ("wake-up reads", wakeUpSource.DisposeAsync),
                ("agent directory", () => Close(directory)),
                ("server sessions", () => Close(sessions)),
                ("remote agents", () => Close(remoteAgents)),
                ("server connection", lane.DisposeAsync),
                ("daemon client", daemon.DisposeAsync),
            ], CloseBudget, time, Console.Error);
            // A step left closing past the budget can still notify. A write stuck on a peer that stopped reading keeps
            // the writer, which the process exit frees: disposing it under that write would throw out of the command.
            if (await loop.CloseAsync(WriteDrain)) await writer.DisposeAsync();
        }

        return 0;
    }

    /// <summary>Clients come from the command's own HTTP lane. A source keeps the one it took until a signed-out read or an
    /// invalidation retires it.</summary>
    static AuthenticatedServerReads<T>.ClientFactory ClientsFrom<T>(ICapacitorHttpClient http) where T : class =>
        async (_, _, _, ct) => {
            var (client, status, _, _) = await http.ForWaitAsync(ct);

            return (client, status);
        };

    static IReadOnlyDictionary<string, string> Watched(IReadOnlyDictionary<string, string> sessionAgents, IReadOnlySet<string> agents) =>
        sessionAgents.Where(pair => AgentIds.Normalize(pair.Value) is { } agent && agents.Contains(agent))
            .ToDictionary(StringComparer.Ordinal);

    static ValueTask Close(IDisposable disposable) {
        disposable.Dispose();

        return ValueTask.CompletedTask;
    }
}
