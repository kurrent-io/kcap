using System.Reactive.Linq;
using Capacitor.Cli.Core.Files;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

/// <summary>Asks the daemon that runs an agent, or would start it, which commands it has and which files a message can
/// mention: this computer's over its socket, another's through the server.</summary>
internal sealed class AgentLookup(ILocalControlOps ops, IObservable<AttachStatus> daemon, IServerLane lane) {
    public async Task<CommandsQueryReplyDto> CommandsAsync(CommandsQueryDto query, bool local, CancellationToken ct) {
        if (!local) return await lane.QueryCommandsAsync(query, ct).ConfigureAwait(false) ?? new([], AgentLookupIpc.DaemonUnreachable);

        return await LocalRefusalAsync().ConfigureAwait(false) is { } refusal
            ? new([], refusal)
            : await ops.QueryCommandsAsync(query with { Daemon = null }, ct).ConfigureAwait(false);
    }

    public async Task<FileSearchResult> FilesAsync(FilesQueryDto query, bool local, CancellationToken ct) {
        if (!local) return await lane.QueryFilesAsync(query, ct).ConfigureAwait(false) ?? new([], AgentLookupIpc.DaemonUnreachable);

        return await LocalRefusalAsync().ConfigureAwait(false) is { } refusal
            ? new([], refusal)
            : await ops.QueryFilesAsync(query with { Daemon = null }, ct).ConfigureAwait(false);
    }

    /// <summary>Why a message cannot be written from <paramref name="reply"/>: a tool that lists nothing has no commands, but
    /// a list that could not be read would leave each command's symbol a guess.</summary>
    public static string? Unwritable(CommandsQueryReplyDto reply) => reply.Reason is null or AgentLookupIpc.NotReported ? null : reply.Reason;

    async Task<string?> LocalRefusalAsync() {
        var status = await daemon.FirstAsync();
        if (status.State != AttachState.Connected) return AgentLookupIpc.DaemonUnreachable;

        return status.Capabilities?.Contains(AgentLookupIpc.Capability) == true ? null : AgentLookupIpc.DaemonOutdated;
    }
}
