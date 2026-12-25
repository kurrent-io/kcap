using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Files;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Daemon.Services;

/// The commands an agent has and the files a message to it can mention, asked on this computer or passed on by the server.
internal partial class AgentOrchestrator {
    HarnessCommandProbes? _commandProbes;
    FileSearch? _fileSearch;

    HarnessCommandProbes CommandProbes => _commandProbes ??= new(_config.Home, _time, _shutdownCts.Token);

    FileSearch Files => _fileSearch ??= new(new ProcessRunner(_time), _config.Home);

    internal HarnessCommandProbes CommandProbesForTests { set => _commandProbes = value; }

    /// <param name="local">Asked on this computer, by its owner, rather than passed on by the server.</param>
    internal async Task<CommandsQueryReplyDto> QueryCommandsAsync(CommandsQueryDto query, bool local, CancellationToken ct) {
        if (query.AgentId is { } agentId) {
            if (Hosted(agentId, local) is not { } agent) return new([], AgentLookupIpc.UnknownAgent);
            var listed = agent.Commands ?? [];
            if (listed.Count > 0 && (query.Expected is null || query.Expected.All(name => listed.Any(c => c.Name == name))))
                return new([.. listed]);

            var probed = await CommandProbes.ListAsync(agent.Checkout.Worktree, HarnessId.From(agent.Vendor), agent.Account, query.Expected).WaitAsync(ct);
            if (probed is null) return new([.. listed], AgentLookupIpc.ProbeFailed);

            HostedAgentCommand[] all = [.. listed, .. probed.Where(p => listed.All(c => c.Name != p.Name))];
            return all.Length > 0 ? new(all) : new([], AgentLookupIpc.NotReported);
        }

        if (query is not { Vendor: { Length: > 0 } vendor, Directory: { Length: > 0 } asked } || StartsIn(asked, local) is not { } directory)
            return new([], AgentLookupIpc.FolderRefused);

        var account = query.AccountDirectory is { Length: > 0 } store ? RecordedAccount(vendor, query.AccountId, store) : ResolveAccount(vendor, query.AccountId);
        // The refusal's detail names this computer's accounts, which the asker is told only by code.
        if (account.Refusal is not null) return new([], AccountResolution.Unavailable);

        var commands = await CommandProbes.ListAsync(directory, HarnessId.From(vendor), account.Account, query.Expected).WaitAsync(ct);
        return commands switch {
            null           => new([], AgentLookupIpc.ProbeFailed),
            { Count: > 0 } => new([.. commands]),
            _              => new([], AgentLookupIpc.NotReported),
        };
    }

    /// <param name="local">Asked on this computer, by its owner, who can search any folder.</param>
    internal Task<FileSearchResult> QueryFilesAsync(FilesQueryDto query, bool local, CancellationToken ct) {
        string directory;
        if (query.AgentId is { } agentId) {
            if (Hosted(agentId, local) is not { } agent) return Task.FromResult(new FileSearchResult([], AgentLookupIpc.UnknownAgent));
            directory = agent.Checkout.Worktree;
        } else if (query.Directory is { Length: > 0 } asked && StartsIn(asked, local) is { } resolved) {
            directory = resolved;
        } else {
            return Task.FromResult(new FileSearchResult([], AgentLookupIpc.FolderRefused));
        }

        return Files.SearchAsync(directory, query.Query, local || query.Outside, ct);
    }

    /// A private agent is invisible to the server, so a question it passes on about one is answered as for no agent.
    AgentInstance? Hosted(string agentId, bool local) =>
        _agents.TryGetValue(agentId, out var agent) && (local || !agent.IsPrivate) ? agent : null;

    AccountResolutionOutcome RecordedAccount(string vendor, string? accountId, string store) =>
        HarnessId.From(vendor) is { } harness && _config.DefaultDirectories.TryGetValue(harness, out var defaultDirectory)
            ? AccountResolution.ResolveForResume(_config.Accounts?.TryLoad(), harness, accountId, store, defaultDirectory)
            : new AccountResolutionOutcome(null, null);

    /// The folder resolved, or null for one an agent could not be started in; one passed on by the server must be allowed
    /// as a launch's is.
    string? StartsIn(string directory, bool local) =>
        Path.IsPathFullyQualified(directory) && CanonicalPath.TryResolve(directory, out var resolved) && Directory.Exists(resolved)
     && (local || _config.IsRepoAllowed(resolved))
            ? resolved
            : null;

    public async Task HandleLocalCommandsQueryAsync(string payload, Stream stream, CancellationToken ct) {
        CommandsQueryReplyDto reply;
        try {
            reply = JsonSerializer.Deserialize(payload, AgentLookupIpcJsonContext.Default.CommandsQueryDto) is { } query
                ? await QueryCommandsAsync(query, local: true, ct)
                : new([], AgentLookupIpc.FolderRefused);
        } catch (JsonException) {
            reply = new([], AgentLookupIpc.FolderRefused);
        }

        var json = JsonSerializer.Serialize(reply, AgentLookupIpcJsonContext.Default.CommandsQueryReplyDto);
        await FrameCodec.WriteAsync(stream, LocalFrame.CommandsQueryReply(json), ct);
    }

    public async Task HandleLocalFilesQueryAsync(string payload, Stream stream, CancellationToken ct) {
        FileSearchResult reply;
        try {
            reply = JsonSerializer.Deserialize(payload, AgentLookupIpcJsonContext.Default.FilesQueryDto) is { } query
                ? await QueryFilesAsync(query, local: true, ct)
                : new([], AgentLookupIpc.FolderRefused);
        } catch (JsonException) {
            reply = new([], AgentLookupIpc.FolderRefused);
        }

        var json = JsonSerializer.Serialize(reply, AgentLookupIpcJsonContext.Default.FileSearchResult);
        await FrameCodec.WriteAsync(stream, LocalFrame.FilesQueryReply(json), ct);
    }
}
