namespace Capacitor.Cli.Sqlite.History;

/// <summary>The versions a commit has to find on a session's event stream, the source's private stream and the session's
/// control stream, read together. -1 for a stream that does not exist yet.</summary>
readonly record struct StreamVersions(int Events, int Source, int Control);
