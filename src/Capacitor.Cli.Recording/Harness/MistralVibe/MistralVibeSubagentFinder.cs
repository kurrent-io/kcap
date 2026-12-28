using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Models.Transcripts.Harness.MistralVibe;

namespace Capacitor.Cli.Recording.Harness.MistralVibe;

/// <summary>
/// Finds one session's subagents by the parent each child store names for itself, in its
/// <c>listing-summary.json</c>. The parent's own <c>subagent.spawn</c> entries only add the type: a Vibe that
/// renames that entry would otherwise lose every subagent with nothing to show for it.
/// </summary>
public sealed class MistralVibeSubagentFinder(TimeProvider time, Action<string> log) {
    static readonly TimeSpan ScanGap = TimeSpan.FromSeconds(2);

    /// <summary>How long a child waits for its parent to name it, which is what gives it a type.</summary>
    static readonly TimeSpan NameWait = TimeSpan.FromSeconds(5);

    static readonly TimeSpan StoreWait = TimeSpan.FromSeconds(20);

    readonly Dictionary<string, (MistralVibeSubagent Subagent, DateTimeOffset Since)> _named = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> _unnamed   = new(StringComparer.Ordinal);
    readonly HashSet<string>                    _ruledOut  = new(StringComparer.Ordinal);
    readonly HashSet<string>                    _mentioned = new(StringComparer.Ordinal);

    DateTimeOffset _nextScan = DateTimeOffset.MinValue;

    /// <summary>Takes the subagents the parent's history names. Naming one again changes nothing.</summary>
    public void Name(IEnumerable<MistralVibeSubagent> subagents) {
        foreach (var subagent in subagents)
            if (subagent.AgentId is not null) _named.TryAdd(subagent.ChildSessionId, (subagent, time.GetUtcNow()));
    }

    /// <summary>Every subagent known so far whose store is on disk.</summary>
    public IReadOnlyList<MistralVibeSubagent> Ready(string sessionDir) {
        if (Path.GetDirectoryName(sessionDir) is not { } storeRoot) return [];

        var now = time.GetUtcNow();
        if (now >= _nextScan) {
            _nextScan = now + ScanGap;
            Scan(storeRoot, Path.GetFileName(sessionDir), now);
        }

        var ready = new List<MistralVibeSubagent>();

        foreach (var (child, (subagent, since)) in _named) {
            if (Directory.Exists(Path.Combine(storeRoot, child))) ready.Add(subagent);
            else if (now - since > StoreWait && _mentioned.Add(child)) log($"Mistral Vibe subagent {child} has no store at {storeRoot}, so nothing of it can be stored");
        }

        foreach (var (child, since) in _unnamed) {
            if (_named.ContainsKey(child) || now - since < NameWait) continue;
            if (_mentioned.Add(child)) log($"Mistral Vibe subagent {child} names this session as its parent, but the session's history does not name it");
            ready.Add(new(child, null));
        }

        return ready;
    }

    /// <summary>Every subagent in <paramref name="storeRoot"/>, by the session its own store names.</summary>
    public static ILookup<string, MistralVibeSubagent> BySession(string storeRoot) =>
        Children(storeRoot)
            .Select(child => (Session: SessionOf(Path.Combine(storeRoot, child)), Child: child))
            .Where(c => c.Session is { Length: > 0 })
            .ToLookup(c => c.Session!, c => new MistralVibeSubagent(c.Child, null), StringComparer.Ordinal);

    void Scan(string storeRoot, string sessionId, DateTimeOffset now) {
        foreach (var child in Children(storeRoot)) {
            if (_ruledOut.Contains(child) || _unnamed.ContainsKey(child) || _named.ContainsKey(child)) continue;

            if (SessionOf(Path.Combine(storeRoot, child)) is not { } session) continue;

            if (session == sessionId) _unnamed.Add(child, now);
            else _ruledOut.Add(child);
        }
    }

    static IEnumerable<string> Children(string storeRoot) {
        try {
            return [.. Directory.EnumerateDirectories(storeRoot, "child-*").Select(Path.GetFileName).OfType<string>().Where(c => MistralVibeExtension.AgentIdOf(c) is not null)];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return [];
        }
    }

    /// <summary>The session at the top of the chain a child store names; empty for a store that is no subagent's, and
    /// null while it does not say yet.</summary>
    static string? SessionOf(string childDir) {
        try {
            using var summary = JsonDocument.Parse(File.ReadAllTextShared(Path.Combine(childDir, "listing-summary.json")));
            if (summary.RootElement.Obj("entry")?.Obj("identity") is not { } identity) return null;

            return identity.Str("kind") == "subagent" ? identity.Str("root_session_id") ?? identity.Str("parent_session_id") ?? "" : "";
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            return null;
        }
    }
}
