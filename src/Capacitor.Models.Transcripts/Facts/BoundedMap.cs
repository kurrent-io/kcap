namespace Capacitor.Models.Transcripts.Facts;

/// What is known by id while a later line may still ask for it. Past the bound the oldest entry goes, so a source that
/// never closes what it opens cannot grow the saved state.
public sealed class BoundedMap<T>(int capacity) {
    readonly OrderedDictionary<string, T> _entries = new(StringComparer.Ordinal);

    public T? this[string id] => _entries.GetValueOrDefault(id);

    public bool Contains(string id) => _entries.ContainsKey(id);

    /// The entry that setting <paramref name="id"/> would push out; null while there is room.
    public string? PushedOutBy(string id) => _entries.Count >= capacity && !_entries.ContainsKey(id) ? _entries.GetAt(0).Key : null;

    public void Set(string id, T value) {
        if (_entries.Count >= capacity && !_entries.ContainsKey(id)) _entries.RemoveAt(0);
        _entries[id] = value;
    }

    public bool Remove(string id, out T? value) => _entries.Remove(id, out value);

    public void Remove(string id) => _entries.Remove(id);

    /// Null when empty, so that a saved state leaves it out.
    public Dictionary<string, T>? Save() => _entries.Count > 0 ? new(_entries) : null;

    public void Load(Dictionary<string, T>? saved) {
        foreach (var (id, value) in saved ?? []) Set(id, value);
    }

    public IEnumerable<KeyValuePair<string, T>> Entries => _entries;
}
