using System.Reactive.Disposables;

namespace Capacitor.App.ViewModels;

/// Unsent composer text per session, held for the app's lifetime: a workspace is torn down on
/// every navigation away, so the draft has to outlive its chat tab.
public sealed class ComposerDrafts {
    readonly Dictionary<string, (string Text, long Revision)> _drafts = new(StringComparer.Ordinal);
    // A draft a recall replaced while the stored draft is another text the user typed; the next
    // composer for the session takes it back.
    readonly Dictionary<string, string> _stashes = new(StringComparer.Ordinal);
    // The files of sends another lane never confirmed, until a composer on this lane takes them back.
    readonly Dictionary<string, IReadOnlyList<StagedAttachment>> _returned = new(StringComparer.Ordinal);
    readonly List<(string Key, Action<string> OnChanged)> _watchers = [];
    long _revision;

    // The origin is part of the key: a local and a remote agent can share an id and are different agents.
    static string Key(AgentOrigin origin, string agentId) => $"{origin}:{AgentIds.Normalize(agentId) ?? agentId}";

    public string Get(AgentOrigin origin, string agentId) => TextAt(Key(origin, agentId));

    /// Identifies one draft wherever it moves, until anyone types: a send that settles after its
    /// tab is gone clears its draft by this, never over a later edit. Zero for no draft.
    public long Revision(AgentOrigin origin, string agentId) =>
        _drafts.TryGetValue(Key(origin, agentId), out var draft) ? draft.Revision : 0;

    /// The composer's own write, so its watcher is not told of it.
    public void Set(AgentOrigin origin, string agentId, string text) {
        if (text.Length == 0) _drafts.Remove(Key(origin, agentId));
        else _drafts[Key(origin, agentId)] = (text, ++_revision);
    }

    public void SetStash(AgentOrigin origin, string agentId, string text) {
        if (text.Length > 0) _stashes[Key(origin, agentId)] = text;
    }

    public string TakeStash(AgentOrigin origin, string agentId) =>
        _stashes.Remove(Key(origin, agentId), out var text) ? text : "";

    /// Hands one session's draft to its other lane, keeping its revision.
    public void Move(AgentOrigin from, AgentOrigin to, string agentId) {
        var source = Key(from, agentId);
        var target = Key(to, agentId);
        if (_drafts.Remove(source, out var draft)) _drafts[target] = draft;
        else _drafts.Remove(target);
        if (_stashes.Remove(source, out var stash)) _stashes[target] = stash;
        else _stashes.Remove(target);
        if (_returned.Remove(source, out var files))
            _returned[target] = _returned.TryGetValue(target, out var held) ? [.. held, .. files] : files;
        Notify(source);
        Notify(target);
    }

    /// Puts sends the session's other lane never confirmed into its draft here, after any text already there. A
    /// resend stays the user's call: the send may still have landed. <paramref name="inDraft"/> is the send whose
    /// text the draft still is, unedited; matching text alone never stands in for it, or a send whose words the draft
    /// happens to contain would vanish.
    public void Return(AgentOrigin origin, string agentId, IReadOnlyList<QueuedChatMessage> sends, QueuedChatMessage? inDraft = null) {
        if (sends.Count == 0) return;
        var key = Key(origin, agentId);
        var draft = TextAt(key);
        var shown = inDraft is not null && string.Equals(draft, inDraft.Text, StringComparison.Ordinal) ? inDraft : null;
        var text = sends.Aggregate(draft, (current, send) =>
            ReferenceEquals(send, shown) || string.IsNullOrWhiteSpace(send.Text) ? current
            : string.IsNullOrWhiteSpace(current) ? send.Text
            : current.TrimEnd() + "\n\n" + send.Text);
        if (text.Length > 0) _drafts[key] = (text, ++_revision);
        IReadOnlyList<StagedAttachment> earlier = _returned.TryGetValue(key, out var held) ? held : [];
        _returned[key] = [.. earlier, .. sends.SelectMany(s => s.Files)];
        Notify(key);
    }

    /// The files of sends returned to this lane, once; null when none came back.
    public IReadOnlyList<StagedAttachment>? TakeReturned(AgentOrigin origin, string agentId) =>
        _returned.Remove(Key(origin, agentId), out var files) ? files : null;

    public void ClearDelivered(long revision) {
        if (revision == 0) return;
        foreach (var (key, draft) in _drafts) {
            if (draft.Revision != revision) continue;
            _drafts.Remove(key);
            Notify(key);
            return;
        }
    }

    /// Tells a live composer when its draft changes under it.
    public IDisposable Watch(AgentOrigin origin, string agentId, Action<string> onChanged) {
        var watcher = (Key(origin, agentId), onChanged);
        _watchers.Add(watcher);
        return Disposable.Create(() => _watchers.Remove(watcher));
    }

    string TextAt(string key) => _drafts.TryGetValue(key, out var draft) ? draft.Text : "";

    void Notify(string key) {
        foreach (var (watched, onChanged) in _watchers.ToList())
            if (watched == key) onChanged(TextAt(key));
    }
}
