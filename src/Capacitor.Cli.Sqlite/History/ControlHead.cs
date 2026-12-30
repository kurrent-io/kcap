namespace Capacitor.Cli.Sqlite.History;

/// <summary>A session's last control row, which alone says what its recording is.</summary>
readonly record struct ControlHead(ControlRow Row, bool Disabled);
