using Capacitor.App.Services;
using Capacitor.Cli.Core.WakeUps;

namespace Capacitor.App.Tests.Unit.Services;

/// Answers every read with <see cref="Respond"/> and records which session each read named.
public sealed class FakeWakeUpSource : IWakeUpSource {
    readonly Lock _lock = new();
    readonly List<string> _reads = [];

    public IReadOnlyList<string> Reads {
        get { lock (_lock) return _reads.ToList(); }
    }

    public Func<string, CancellationToken, Task<SessionWakeUpsRead>> Respond { get; set; } = (_, _) => Task.FromResult(Listing());

    public Task<SessionWakeUpsRead> ReadAsync(string sessionId, CancellationToken ct) {
        lock (_lock) _reads.Add(sessionId);
        return Respond(sessionId, ct);
    }

    /// Answers every read with <paramref name="read"/> from now on.
    public void Answer(SessionWakeUpsRead read) => Respond = (_, _) => Task.FromResult(read);

    /// A listing whose rows get ids 1, 2, … in order, so the same position keeps its id across reads.
    public static SessionWakeUpsRead Listing(params (string State, DateTimeOffset FireAt, string Prompt)[] rows) =>
        new(SessionWakeUpsReadKind.Ready, rows.Select((row, i) => new ListedWakeUpDto {
            WakeUpId = IdAt(i), State = row.State, FireAt = row.FireAt, ScheduledAt = row.FireAt - TimeSpan.FromMinutes(30), Prompt = row.Prompt,
        }).ToList());

    public static Guid IdAt(int index) => new(index + 1, 0, 0, new byte[8]);
}
