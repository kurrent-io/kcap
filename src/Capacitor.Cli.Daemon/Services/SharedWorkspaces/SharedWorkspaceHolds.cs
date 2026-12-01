using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.SharedWorkspaces;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>Which shared worktrees are held and by whom, in one owner-only file written through on every
/// change. A file that exists but cannot be read makes the holds <em>unknown</em>, and stays unknown
/// through later writes: a sweep deletes what is not held, so an empty reading would delete what the
/// lost file held. A teardown therefore also asks which agents name a tree before removing it. Paths are
/// stored resolved, and only the path recorded here is ever launched into.</summary>
internal sealed partial class SharedWorkspaceHolds(string stateDirectory, TimeProvider time) {
    public const string FileName = "shared-workspaces.json";

    public const int TombstoneCapacity = 200;

    readonly string _path = System.IO.Path.Combine(stateDirectory, FileName);
    readonly Lock   _lock = new();

    List<SharedWorkspaceHold>? _entries;
    bool                       _complete;

    /// <summary>Reads the file. False when it exists and cannot be read: callers then skip the sweep.</summary>
    public bool Load() {
        lock (_lock) return Read();
    }

    public SharedWorkspaceHold? Find(string workspaceId) {
        lock (_lock) return Entries().Find(e => e.WorkspaceId == workspaceId);
    }

    /// <summary>The live hold on a path; tombstones are not returned.</summary>
    public SharedWorkspaceHold? FindByPath(string path) {
        var resolved = CanonicalPath.Resolve(path);

        lock (_lock) return Entries().Find(e => e.FinalOutcome is null && PathComparison.Equal(e.Path, resolved));
    }

    public bool IsHeld(string path) => FindByPath(path)?.IsHeld == true;

    /// <summary>False while the file could not be read: then no path's absence from the holds proves it unheld.</summary>
    public bool IsComplete {
        get {
            lock (_lock) {
                Entries();
                return _complete;
            }
        }
    }

    public IReadOnlyList<string> HeldPaths() {
        lock (_lock) return [.. Entries().Where(e => e.IsHeld).Select(e => e.Path)];
    }

    /// <summary>Idempotent per id: adopting a held id answers its hold unchanged. Adopting a released one re-arms
    /// it, keeping its path while agents still hold it; a finished one starts over at <paramref name="path"/>.</summary>
    public SharedWorkspaceHold Adopt(string workspaceId, string path, string hostAgentId) {
        lock (_lock) {
            var entries = Draft();
            var index   = entries.FindIndex(e => e.WorkspaceId == workspaceId);
            if (index >= 0 && entries[index] is { FinalOutcome: null, WorkspaceHeld: true } held) return held;

            var hold = index >= 0 && entries[index] is { FinalOutcome: null } released
                ? released with {
                    Agents = released.Agents.Contains(hostAgentId) ? released.Agents : [.. released.Agents, hostAgentId],
                    WorkspaceHeld = true, UpdatedAt = time.GetUtcNow(),
                }
                : new SharedWorkspaceHold(workspaceId, CanonicalPath.Resolve(path), [hostAgentId], true, null, time.GetUtcNow());

            if (index >= 0) entries[index] = hold;
            else entries.Add(hold);
            Commit(entries);

            return hold;
        }
    }

    /// <summary>Finishes a released hold as <see cref="SharedWorkspaceOutcomes.Released"/> and holds its path under
    /// <paramref name="workspaceId"/> for <paramref name="hostAgentId"/>, in one write. Null when
    /// <paramref name="releasedId"/> is no longer a live, released hold.</summary>
    public SharedWorkspaceHold? TakeOver(string releasedId, string workspaceId, string hostAgentId) {
        lock (_lock) {
            var entries = Draft();
            var old     = entries.FindIndex(e => e.WorkspaceId == releasedId);
            if (old < 0 || entries[old] is not { FinalOutcome: null, WorkspaceHeld: false } released) return null;

            var now  = time.GetUtcNow();
            var hold = new SharedWorkspaceHold(workspaceId, released.Path, [hostAgentId], true, null, now);
            entries[old] = released with { Agents = [], FinalOutcome = SharedWorkspaceOutcomes.Released, UpdatedAt = now };

            var index = entries.FindIndex(e => e.WorkspaceId == workspaceId);
            if (index >= 0) entries[index] = hold;
            else entries.Add(hold);
            DropOldTombstones(entries);
            Commit(entries);

            return hold;
        }
    }

    /// <summary>No effect on an unknown or finished workspace.</summary>
    public void AddHolder(string workspaceId, string agentId) {
        lock (_lock) {
            var entries = Draft();
            var index   = entries.FindIndex(e => e.WorkspaceId == workspaceId && e.FinalOutcome is null);
            if (index < 0 || entries[index].Agents.Contains(agentId)) return;

            entries[index] = entries[index] with { Agents = [.. entries[index].Agents, agentId], UpdatedAt = time.GetUtcNow() };
            Commit(entries);
        }
    }

    /// <summary>The hold the agent left, when that left it holding nothing; otherwise null.</summary>
    public SharedWorkspaceHold? RemoveHolder(string agentId) {
        lock (_lock) {
            var entries = Draft();
            var index   = entries.FindIndex(e => e.FinalOutcome is null && e.Agents.Contains(agentId));
            if (index < 0) return null;

            var hold = entries[index] with { Agents = [.. entries[index].Agents.Where(a => a != agentId)], UpdatedAt = time.GetUtcNow() };
            entries[index] = hold;
            Commit(entries);

            return hold.IsHeld ? null : hold;
        }
    }

    /// <summary>A finished workspace comes back as its tombstone, unchanged.</summary>
    public SharedWorkspaceHold? ReleaseWorkspace(string workspaceId) {
        lock (_lock) {
            var entries = Draft();
            var index   = entries.FindIndex(e => e.WorkspaceId == workspaceId);
            if (index < 0) return null;
            if (entries[index].FinalOutcome is not null || !entries[index].WorkspaceHeld) return entries[index];

            entries[index] = entries[index] with { WorkspaceHeld = false, UpdatedAt = time.GetUtcNow() };
            Commit(entries);

            return entries[index];
        }
    }

    /// <summary>Turns the hold into a tombstone carrying <paramref name="outcome"/>; a tombstone keeps its first
    /// outcome, and only <see cref="Adopt"/> brings it back. The oldest tombstones
    /// beyond <see cref="TombstoneCapacity"/> are dropped.</summary>
    public void Finish(string workspaceId, string outcome) {
        lock (_lock) {
            var entries = Draft();
            var index   = entries.FindIndex(e => e.WorkspaceId == workspaceId);
            if (index < 0 || entries[index].FinalOutcome is not null) return;

            entries[index] = entries[index] with { Agents = [], WorkspaceHeld = false, FinalOutcome = outcome, UpdatedAt = time.GetUtcNow() };
            DropOldTombstones(entries);
            Commit(entries);
        }
    }

    static void DropOldTombstones(List<SharedWorkspaceHold> entries) {
        var tombstones = entries.Where(e => e.FinalOutcome is not null).ToList();
        foreach (var old in tombstones.OrderBy(e => e.UpdatedAt).Take(tombstones.Count - TombstoneCapacity))
            entries.Remove(old);
    }

    /// <summary>A copy to change: memory takes it only once the file has (<see cref="Commit"/>).</summary>
    List<SharedWorkspaceHold> Draft() => [.. Entries()];

    void Commit(List<SharedWorkspaceHold> entries) {
        Save(entries);
        _entries = entries;
    }

    List<SharedWorkspaceHold> Entries() {
        if (_entries is null) Read();

        return _entries!;
    }

    bool Read() {
        Document? document;
        try {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            document = JsonSerializer.Deserialize(stream, SharedWorkspaceHoldsJsonContext.Default.Document);
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            document = new Document(true, []);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            document = null;
        }

        _complete = document is { Complete: true };
        _entries  = [
            .. (document?.Holds ?? [])
                .Where(e => e is { WorkspaceId: not null, Path: not null })
                .Select(e => e.Agents is null ? e with { Agents = [] } : e)
        ];

        return _complete;
    }

    void Save(List<SharedWorkspaceHold> entries) {
        if (!Directory.Exists(stateDirectory)) OwnerOnlyDirectory.Ensure(stateDirectory);

        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try {
            using (var stream = OwnerOnlyFile.CreateNew(temp)) {
                JsonSerializer.Serialize(stream, new Document(_complete, entries), SharedWorkspaceHoldsJsonContext.Default.Document);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _path, overwrite: true);
        } catch {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }

            throw;
        }
    }

    internal sealed record Document(bool Complete, List<SharedWorkspaceHold> Holds);
}
