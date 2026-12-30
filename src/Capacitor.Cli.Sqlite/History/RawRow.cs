namespace Capacitor.Cli.Sqlite.History;

/// <summary>A stored row as it is written: its JSON is already in the form it is persisted in.</summary>
sealed record RawRow(string Type, string Json);
