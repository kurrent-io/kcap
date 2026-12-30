using Capacitor.App.ViewModels.Composer;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.App.Services.Composer;

public sealed class CommandCatalog {
    readonly ILocalControlOps _ops;
    readonly HarnessCommandProbes _probes;
    readonly CancellationToken _shutdown;
    volatile bool _daemonLists;

    public CommandCatalog(ILocalControlOps ops, IObservable<AttachStatus> daemon, HarnessCommandProbes probes, CancellationToken shutdown) {
        _ops = ops;
        _probes = probes;
        _shutdown = shutdown;
        daemon.Subscribe(s => _daemonLists = s.State == AttachState.Connected && s.Capabilities?.Contains(AgentCommandsIpc.Capability) == true);
    }

    public char SigilOf(HarnessId? harness) => CommandSpelling.SigilOf(harness);

    /// <summary>Null when the coding tool could not be asked.</summary>
    public async Task<IReadOnlyList<HostedAgentCommand>?> ListAsync(ComposerContext context) {
        if (context.AgentId is { } agentId && _daemonLists && await _ops.ListCommandsAsync(agentId, _shutdown) is { Count: > 0 } listed)
            return listed;

        return await _probes.ListAsync(context.Directory, context.Harness, context.Account);
    }
}
