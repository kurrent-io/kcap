namespace Capacitor.Models.Transcripts.Harness.Pi;

/// A Pi session file is named <c>&lt;timestamp&gt;_&lt;uuid&gt;.jsonl</c>, the uuid being the session's id.
public static class PiSessionFile {
    /// The id a session file's name ends in, without dashes, or null when it ends in no uuid. Either separator ends
    /// a directory, since a header can name a file on another OS than the one reading it.
    public static string? SessionIdOf(string path) {
        var name      = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        var stem      = name.LastIndexOf('.') is var dot and > 0 ? name[..dot] : name;
        var candidate = stem[(stem.LastIndexOf('_') + 1)..];

        return Guid.TryParse(candidate, out _) ? candidate.Replace("-", "") : null;
    }
}
