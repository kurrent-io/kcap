using System.Collections.Frozen;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Pi;

namespace Capacitor.Cli.Core.Harness;

/// <summary>Asks a harness on this machine which commands it offers in a directory. Each probe starts the harness, so a
/// list is kept per directory and account; an empty one, or a probe that failed, is asked for again.</summary>
public sealed class HarnessCommandProbes {
    /// <summary>Null when the harness could not be asked: it is missing, failed to start, crashed or timed out.</summary>
    public delegate Task<IReadOnlyList<HostedAgentCommand>?> Probe(string directory, ResolvedAccount? account, CancellationToken ct);

    static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    readonly IReadOnlyDictionary<HarnessId, Probe> _probes;
    readonly CancellationToken _shutdown;
    readonly Lock _lock = new();
    readonly Dictionary<(string Directory, HarnessId Harness, string? Account), Task<IReadOnlyList<HostedAgentCommand>?>> _probed = [];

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

    /// <summary>Empty for a harness kcap has no probe for; null when the probe failed.</summary>
    /// <param name="expected">Names the list should hold. One read earlier without them is read once more, since a skill
    /// can be added at any time.</param>
    public async Task<IReadOnlyList<HostedAgentCommand>?> ListAsync(
            string directory, HarnessId? harness, ResolvedAccount? account, IEnumerable<string>? expected = null) {
        var (probed, earlier) = Probed(directory, harness, account, replacing: null);
        var listed = await probed;
        if (!earlier || expected is null || listed is null || expected.All(name => listed.Any(command => command.Name == name))) return listed;

        return await Probed(directory, harness, account, replacing: probed).Listing;
    }

    (Task<IReadOnlyList<HostedAgentCommand>?> Listing, bool Earlier) Probed(
            string directory, HarnessId? harness, ResolvedAccount? account, Task? replacing) {
        if (harness is not { } known || !_probes.TryGetValue(known, out var probe)) return (Task.FromResult<IReadOnlyList<HostedAgentCommand>?>([]), false);

        var key = (directory, known, account?.Directory);
        lock (_lock) {
            if (_probed.TryGetValue(key, out var probed) && probed != replacing && !(probed is { IsCompletedSuccessfully: true, Result: null or { Count: 0 } } or { IsFaulted: true } or { IsCanceled: true }))
                return (probed, true);

            return (_probed[key] = Task.Run(() => probe(directory, account, _shutdown)), false);
        }
    }

    static void Log(string message) => Console.Error.WriteLine($"kcap: {message}");
}
