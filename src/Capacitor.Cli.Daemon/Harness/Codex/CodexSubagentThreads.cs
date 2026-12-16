using System.Globalization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Codex;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>The hosted session's subagents, by the thread each runs on. Only an item on an already known thread says that
/// another thread is a subagent's. Codex runs threads that are not, such as its approval reviewer, so a thread nothing has
/// named stays unknown. Not thread-safe: driven from the single notification-handling path.</summary>
internal sealed class CodexSubagentThreads(TimeProvider time) {
    sealed class Subagent(string agentId, string agentType) {
        public string  AgentId   => agentId;
        public string  AgentType => agentType;
        public string? Model     { get; set; }
        public bool    Running   { get; set; }
    }

    readonly Dictionary<string, Subagent> _byThread = new(StringComparer.Ordinal);

    /// <summary>Records that a thread is a subagent's. Naming it does not start it: a message to an idle subagent names it
    /// too, and a resumed session learns of its earlier subagents that way.</summary>
    public void Name(string thread, string? agentPath, string? model) {
        if (!_byThread.TryGetValue(thread, out var subagent)) {
            if (CodexSubagentDiscovery.AgentIdOf(thread) is not { } agentId) return;
            _byThread[thread] = subagent = new(agentId, CodexSubagentDiscovery.AgentTypeFrom(agentPath, agentNickname: null));
        }

        if (model is { Length: > 0 }) subagent.Model = model;
    }

    public string? AgentIdOf(string thread) => _byThread.GetValueOrDefault(thread)?.AgentId;

    public string? ModelOf(string thread) => _byThread.GetValueOrDefault(thread)?.Model;

    /// <summary>The start of a run, or nothing while one is running: a spawn and the thread's first turn both report it.</summary>
    public IReadOnlyList<AcpEventEnvelope> Start(string thread) {
        if (_byThread.GetValueOrDefault(thread) is not { Running: false } subagent) return [];
        subagent.Running = true;
        return [new(Kind: AcpEventKind.SubagentStarted, TimestampIso: Now(), AgentId: subagent.AgentId, AgentType: subagent.AgentType)];
    }

    /// <summary>The end of a run, or nothing when none is running. The status is that of the turn that ended it, when a turn
    /// did.</summary>
    public IReadOnlyList<AcpEventEnvelope> Finish(string thread, string? turnStatus = null) {
        if (_byThread.GetValueOrDefault(thread) is not { Running: true } subagent) return [];
        subagent.Running = false;
        var endReason = turnStatus is SubagentEndReason.Interrupted or SubagentEndReason.Failed ? turnStatus : null;
        return [new(Kind: AcpEventKind.SubagentCompleted, TimestampIso: Now(), AgentId: subagent.AgentId, EndReason: endReason)];
    }

    string Now() => time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
}
