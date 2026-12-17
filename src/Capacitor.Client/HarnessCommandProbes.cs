using System.Collections.Frozen;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Pi;

namespace Capacitor.Client;

/// <summary>Asks a harness on this machine which commands it offers in a directory. Each probe starts the harness, so a
/// list is kept per directory and account; an empty or failed one is asked for again.</summary>
public sealed class HarnessCommandProbes {
    public delegate Task<IReadOnlyList<HostedAgentCommand>> Probe(string directory, ResolvedAccount? account, CancellationToken ct);

    static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    readonly IReadOnlyDictionary<HarnessId, Probe> _probes;
    readonly CancellationToken _shutdown;
    readonly Lock _lock = new();
    readonly Dictionary<(string Directory, HarnessId Harness, string? Account), Task<IReadOnlyList<HostedAgentCommand>>> _probed = [];

    public HarnessCommandProbes(UserHome home, TimeProvider time, CancellationToken shutdown)
        : this(Probes(HarnessRegistry.FromEnvironment(home), home, time), shutdown) { }

    public HarnessCommandProbes(IReadOnlyDictionary<HarnessId, Probe> probes, CancellationToken shutdown) {
        _probes = probes;
        _shutdown = shutdown;
    }

    static FrozenDictionary<HarnessId, Probe> Probes(HarnessRegistry harnesses, UserHome home, TimeProvider time) =>
        new Dictionary<HarnessId, Probe> {
            [HarnessId.Claude] = (directory, account, ct) => ClaudeCommandProbe.ProbeAsync(harnesses, directory, account, home, time, ProbeTimeout, Log, ct),
            [HarnessId.Codex] = (directory, account, ct) => CodexSkillProbe.ProbeAsync(harnesses, directory, account?.Directory, home, time, ProbeTimeout, Log, ct),
            [HarnessId.Pi] = (directory, _, ct) => PiCommandProbe.ProbeAsync(harnesses, directory, time, ProbeTimeout, Log, ct),
        }.ToFrozenDictionary();

    /// <summary>Empty for a harness that cannot be asked.</summary>
    public Task<IReadOnlyList<HostedAgentCommand>> ListAsync(string directory, HarnessId? harness, ResolvedAccount? account) {
        if (harness is not { } known || !_probes.TryGetValue(known, out var probe)) return Task.FromResult<IReadOnlyList<HostedAgentCommand>>([]);

        var key = (directory, known, account?.Directory);
        lock (_lock) {
            if (!_probed.TryGetValue(key, out var probed) || probed is { IsCompletedSuccessfully: true, Result.Count: 0 } or { IsFaulted: true } or { IsCanceled: true })
                _probed[key] = probed = Task.Run(() => probe(directory, account, _shutdown));

            return probed;
        }
    }

    static void Log(string message) => Console.Error.WriteLine($"kcap: {message}");
}
