using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;

namespace Capacitor.App.Services;

/// <summary>Compares the agents running before a daemon stop with what the stop left in the daemon's resume records.
/// The stop's exit code cannot tell: it is zero even when the stop overran and killed agents mid-run.</summary>
public sealed class AgentResumeCheck : IDisposable {
    sealed record Running(string Id, string Name, bool Interactive);

    readonly DaemonStore _store;
    readonly string _daemonName;
    readonly IDisposable _status;
    readonly IDisposable _snapshots;
    volatile AttachStatus? _attach;
    volatile DaemonStatusDto? _snapshot;
    IReadOnlyList<Running> _before = [];

    public AgentResumeCheck(DaemonStore store, string daemonName, IObservable<AttachStatus> status, IObservable<DaemonStatusDto> snapshots) {
        _store = store;
        _daemonName = daemonName;
        _status = status.Subscribe(next => _attach = next);
        _snapshots = snapshots.Subscribe(next => _snapshot = next);
    }

    /// <summary>Notes what runs now. With no daemon attached, a retry keeps what the attempt before it noted, and adds
    /// what the records still hold as running.</summary>
    public void BeforeStop() {
        if (_attach is { State: AttachState.Connected } && _snapshot is { } snapshot) {
            _before = [.. snapshot.Agents.Where(a => a.Status is not ("Interrupted" or "Completed" or "Failed"))
                .Select(a => new Running(a.Id, Name(a.Title, a.Vendor, a.RepoPath), a.Kind == "agent"))];
            return;
        }
        try {
            _before = [.. _before.Concat(Entries().Where(e => e.State == ResumeState.Running)
                .Select(e => new Running(e.AgentId, Name(e.Launch.Title, e.Vendor, e.Launch.RepoPath), e.Participant is null)))
                .DistinctBy(a => a.Id)];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: the daemon's resume records could not be read before its stop: {ex.Message}");
        }
    }

    public AgentsNotResuming AfterStop() {
        if (_before.Count == 0) return AgentsNotResuming.None;

        Dictionary<string, ResumeLedgerEntry> entries;
        try {
            entries = Entries().DistinctBy(e => e.AgentId).ToDictionary(e => e.AgentId, StringComparer.Ordinal);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: the daemon's resume records could not be read after its stop: {ex.Message}");
            return new AgentsNotResuming([.. _before.Select(a => a.Name)], Certain: false);
        }

        var certain = true;
        var names = new List<string>();
        foreach (var agent in _before) {
            var entry = entries.GetValueOrDefault(agent.Id);
            // The daemon's next start tries every entry that is not interrupted, one still marked running included.
            if (entry is { State: not ResumeState.Interrupted }) continue;
            names.Add(agent.Name);
            // A reviewer can be parked for its flow to resume, which leaves no entry; a newer daemon's entry reads as interrupted.
            if (entry is null ? !agent.Interactive : entry.LastError == ResumeLedgerStore.NewerSchemaReason) certain = false;
        }
        return new AgentsNotResuming(names, certain);
    }

    IEnumerable<ResumeLedgerEntry> Entries() =>
        [.. ResumeLedgerStore.For(_store, _daemonName).ReadAll(), .. ResumeLedgerStore.ParticipantsFor(_store, _daemonName).ReadAll()];

    static string Name(string? title, string vendor, string? repoPath) {
        if (!string.IsNullOrWhiteSpace(title)) return title;
        var repo = Path.GetFileName(repoPath?.TrimEnd('/', '\\'));
        return string.IsNullOrEmpty(repo) ? LaunchStages.VendorLabel(vendor) : $"{LaunchStages.VendorLabel(vendor)} in {repo}";
    }

    public void Dispose() {
        _status.Dispose();
        _snapshots.Dispose();
    }
}
