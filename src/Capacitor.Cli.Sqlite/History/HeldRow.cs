namespace Capacitor.Cli.Sqlite.History;

/// <summary>A row the store already holds, found by its id.</summary>
readonly record struct HeldRow(int Position, string Type, string Json, string? Envelope);
