namespace Capacitor.Cli.Tests.Unit.History;

static class HistoryTranscripts {
    public static string[] Lines(string vendor) =>
        [.. File.ReadLines(Path.Combine(AppContext.BaseDirectory, "History", "transcripts", $"{vendor}.jsonl")).Where(line => line != "#batch")];

    public static string Text(IEnumerable<string> lines) => string.Concat(lines.Select(line => line + "\n"));
}
