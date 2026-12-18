namespace Capacitor.Cli.Recording.History;

/// <param name="Start">Where the line's first byte is in the file.</param>
readonly record struct SourceLine(int Number, long Start, string Text);
