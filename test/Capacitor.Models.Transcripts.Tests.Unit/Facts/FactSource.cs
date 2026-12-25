using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;

namespace Capacitor.Models.Transcripts.Tests.Unit.Facts;

/// One source run through its fact projection as a recorder runs it. With <paramref name="restarts"/> the context is saved
/// and restored after every line, as if the recorder had stopped there.
sealed class FactSource(IFactProjection projection, string sessionId = "sess", string? agentId = null, bool restarts = true) {
    public static readonly DateTimeOffset Received = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    /// What a batch boundary looks like in the fixtures the goldens share; it is no line of the transcript.
    const string Boundary = "#batch";

    FactContext _context = projection.CreateContext(sessionId, agentId);
    int         _number;

    public ProjectionResult Project(string line) {
        if (line == Boundary) return ProjectionResult.Empty;

        var result = projection.Project(line, ++_number, Received, _context);
        if (restarts) _context = projection.Restore(sessionId, agentId, _context.Save()) ?? throw new InvalidOperationException("the saved state did not read back");
        return result;
    }

    public IReadOnlyList<CanonicalEvent> Finish() => projection.Finish(_context);

    public List<CanonicalEvent> All(IEnumerable<string> lines) => [.. lines.SelectMany(l => Project(l).Events), .. Finish()];

    /// The facts of one source, joined as a reader joins them.
    public static ToolHistory Read(string vendor, params IReadOnlyList<string> lines) => RecordedEvents.Read([.. new FactSource(FactProjection.For(vendor)!).All(lines)]);

    public static IReadOnlyList<string> Fixture(string pathFromRoot) => File.ReadAllLines(Path.Combine(RepoTree.Root(), pathFromRoot));

    public static string Document(string pathFromRoot) => File.ReadAllText(Path.Combine(RepoTree.Root(), pathFromRoot));
}
