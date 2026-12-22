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
    readonly TimeProvider _time;
    IReadOnlyList<Running> _before = [];
    // When a stop first began without knowing everything that was running.
    DateTimeOffset? _unknownSince;

    public AgentResumeCheck(
            DaemonStore store, string daemonName, IObservable<AttachStatus> status, TimeProvider time,
            IObservable<DaemonStatusDto> snapshots) {
        _time = time;
        _store = store;
        _daemonName = daemonName;
        _status = status.Subscribe(next => _attach = next);
        _snapshots = snapshots.Subscribe(next => _snapshot = next);
    }

    /// <summary>Notes what runs now, and keeps what an attempt before this one noted and interrupted.</summary>
    public void BeforeStop() {
        var attached = _attach is { State: AttachState.Connected } ? _snapshot : null;
        IReadOnlyList<Running> live = attached is null ? []
            : [.. attached.Agents.Where(a => a.Status is not ("Interrupted" or "Completed" or "Failed"))
                .Select(a => new Running(a.Id, Describe(a.Title, a.Vendor, a.RepoPath), a.Kind == "agent"))];
        // Nothing to add from the records: the daemon lists all it runs, and there was no attempt before.
        if (attached is not null && _before.Count == 0) {
            _before = live;
            return;
        }

        try {
            var entries = ReadEntries();
            // An agent that ended on its own since the last attempt has no entry left, so it is not named as lost.
            _before = attached is not null
                ? [.. live.Concat(_before.Where(a => entries.GetValueOrDefault(a.Id)?.State == ResumeState.Interrupted)).DistinctBy(a => a.Id)]
                : [.. _before.Concat(entries.Values.Where(e => e.State == ResumeState.Running).Select(Recorded)).DistinctBy(a => a.Id)];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: the daemon's resume records could not be read before its stop: {ex.Message}");
            _before = [.. live.Concat(_before).DistinctBy(a => a.Id)];
            _unknownSince ??= _time.GetUtcNow();
        }
    }

    public AgentsNotResuming AfterStop() {
        if (_before.Count == 0 && _unknownSince is null) return AgentsNotResuming.None;

        Dictionary<string, ResumeLedgerEntry> entries;
        try {
            entries = ReadEntries();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: the daemon's resume records could not be read after its stop: {ex.Message}");
            return new AgentsNotResuming([.. _before.Select(a => a.Name)], Certain: false);
        }

        var certain = _unknownSince is null;
        // Without a full list from before, whatever was interrupted since is what the stop ended.
        var ended = _unknownSince is { } since
            ? _before.Concat(entries.Values.Where(e => e.State == ResumeState.Interrupted && e.UpdatedAt >= since).Select(Recorded)).DistinctBy(a => a.Id)
            : _before;
        var names = new List<string>();
        foreach (var agent in ended) {
            var entry = entries.GetValueOrDefault(agent.Id);
            // The daemon's next start tries every entry that is not interrupted, one still marked running included.
            if (entry is { State: not ResumeState.Interrupted }) continue;
            names.Add(agent.Name);
            // A reviewer can be parked for its flow to resume, which leaves no entry; a newer daemon's entry reads as interrupted.
            if (entry is null ? !agent.Interactive : entry.LastError == ResumeLedgerStore.NewerSchemaReason) certain = false;
        }
        return new AgentsNotResuming(names, certain);
    }

    Dictionary<string, ResumeLedgerEntry> ReadEntries() =>
        ResumeLedgerStore.For(_store, _daemonName).ReadAll()
            .Concat(ResumeLedgerStore.ParticipantsFor(_store, _daemonName).ReadAll())
            .DistinctBy(e => e.AgentId)
            .ToDictionary(e => e.AgentId, StringComparer.Ordinal);

    static Running Recorded(ResumeLedgerEntry entry) =>
        new(entry.AgentId, Describe(entry.Launch.Title, entry.Vendor, entry.Launch.RepoPath), entry.Participant is null);

    static string Describe(string? title, string vendor, string? repoPath) {
        if (!string.IsNullOrWhiteSpace(title)) return title;
        var repo = Path.GetFileName(repoPath?.TrimEnd('/', '\\'));
        return string.IsNullOrEmpty(repo) ? LaunchStages.VendorLabel(vendor) : $"{LaunchStages.VendorLabel(vendor)} in {repo}";
    }

    public void Dispose() {
        _status.Dispose();
        _snapshots.Dispose();
    }
}
