using System.Reactive;
using System.Reactive.Linq;
using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Plans;
using Capacitor.Cli.Core.WakeUps;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Client.Mutation;

namespace Capacitor.Cli.Commands;

/// <summary>
/// Serves the session services, and a session's work item and plan, to one client over stdin and stdout until the client
/// closes stdin. It reads the local daemon and the server and changes neither: a daemon that is not running is reported,
/// never started.
/// </summary>
public sealed class IdeCommand(
        DaemonStore daemons, ProfileContext profiles, ICredentialSource credentials, ICapacitorHttpClient http,
        TimeProvider time, ConfigRoot config, LocalRoot localRoot) {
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
        var lane = new ServerConnectionService(profiles, credentials, time, localRoot);
        var sessions = new ServerSessionsService(
            lane, ServerSessionsService.HttpFetch(http, profiles), ServerSessionsService.HttpOwners(http, profiles), time,
            onUnauthorized: lane.ParkSignedOut);
        var remoteAgents = new RemoteAgentsService(
            lane, RemoteAgentsService.HttpFetch(http, profiles), time: time, onUnauthorized: lane.ParkSignedOut);
        var repoIdentity = new RepoIdentityResolver();
        var machineId = new MachineId(config).ReadPersisted();
        var directory = new AgentDirectory(
            daemon, remoteAgents, lane, repoIdentity, GitRepository.ResolveMainRepoRoot,
            () => machineId, profiles.Resolution.ServerUrl, time, sessions);
        var wakeUpSource = new ServerWakeUpSource(config, profiles, ClientsFrom<SessionWakeUpsClient>(http));
        var wakeUps = new PendingWakeUps(directory, wakeUpSource, time, SignIns(lane.Status, wakeUpSource));
        var reconnect = new HostReconnect(daemon.Status, daemon.RestartLoopAsync, lane.Status, () => lane.RestartAsync(), Console.Error);
        var host = new IdeHost(
            daemon, lane, sessions, directory, wakeUps.Changes, repoIdentity, GitRepository.ResolveMainRepoRoot, machineId,
            profiles.Resolution.ServerUrl, reconnect.ReconnectAsync, time, CapacitorVersion.Current());
        var workContext = new ServerWorkContextSource(config, profiles, ClientsFrom<WorkContextClient>(http), time);
        var plans = new ServerPlanSource(config, profiles, ClientsFrom<SessionPlansClient>(http));
        var context = new ContextHost(workContext, plans, lane.Status, profiles.Resolution.ServerUrl, time, host.Outbox, () => host.IsInitialized);

        try {
            host.Attach(loop);
            context.Attach(loop);
            daemon.Start();
            lane.Start();

            await loop.RunAsync(CancellationToken.None);
        } finally {
            await CloseSteps.RunAsync([
                ("work context", () => Close(context)),
                ("host", () => Close(host)),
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

    /// <summary>A connect after a sign-out: the store reads again, under the new credential, the wake-ups it stopped
    /// reading while signed out or while the server had them switched off.</summary>
    static IObservable<Unit> SignIns(IObservable<ServerLaneStatus> lane, ServerWakeUpSource source) =>
        lane.Select(status => status.State)
            .DistinctUntilChanged()
            .Buffer(2, 1)
            .Where(states => states is [ServerLaneState.SignedOut, ServerLaneState.Connected])
            .Select(_ => {
                source.InvalidateAuthentication();

                return Unit.Default;
            });

    static ValueTask Close(IDisposable disposable) {
        disposable.Dispose();

        return ValueTask.CompletedTask;
    }
}
