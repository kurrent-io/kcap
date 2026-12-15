using System.Collections.Concurrent;
using Capacitor.Client;
using Capacitor.Remote.Models;

namespace Capacitor.Tests.Helpers;

public sealed class FakeHeldMessagesApi : IHeldMessagesApi {
    public ConcurrentQueue<string> Reads { get; } = new();
    public ConcurrentQueue<(Guid DispatchId, HeldMessageDecision Decision)> Decisions { get; } = new();
    public Func<string, Task<HeldMessagesRead>> ListHandler { get; set; } = _ => Task.FromResult(HeldMessagesRead.None);
    public Func<HeldMessageDecision, Task<HeldMessageDecisionOutcome>> DecideHandler { get; set; } =
        _ => Task.FromResult(new HeldMessageDecisionOutcome(HeldMessageDecisionKind.Decided, "dispatched"));

    public Task<HeldMessagesRead> ListAsync(string agentId, CancellationToken ct) {
        Reads.Enqueue(agentId);
        return ListHandler(agentId);
    }

    public Task<HeldMessageDecisionOutcome> DecideAsync(string agentId, Guid dispatchId, HeldMessageDecision decision, CancellationToken ct) {
        Decisions.Enqueue((dispatchId, decision));
        return DecideHandler(decision);
    }

    public static ListedHeldMessageDto Message(Guid id, string state = "held", string? outcome = null) => new() {
        DispatchId = id, SenderUserId = "u2", SenderName = "Bea", Text = "run the tests", State = state, Outcome = outcome,
        HeldAt = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero),
    };
}
