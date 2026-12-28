namespace Capacitor.Cli.Ide;

/// <param name="Id">The message's dispatch id, which <c>agents/discard_queued</c> names; absent where the server sent
/// none, so the message cannot be discarded.</param>
/// <param name="State"><c>held</c>, <c>with_mod</c>, <c>delivered</c>, <c>rejected</c> or <c>unconfirmed</c>; absent while
/// the server is still sending it, and from an older server.</param>
/// <param name="Reason">Why a rejected message was rejected.</param>
internal sealed record AgentQueuedMessage(Guid? Id, string? SenderUserId, string Text, DateTimeOffset SentAt, string? State, string? Reason);

/// <param name="Id">The message's dispatch id, which <c>agents/decide_held</c> names.</param>
/// <param name="SenderName">Absent for a sender with no account.</param>
/// <param name="State"><c>held</c>, <c>approved</c>, <c>dispatched</c>, <c>rejected</c>, <c>withdrawn</c> or <c>discarded</c>.</param>
/// <param name="Outcome"><c>sent</c>, <c>not_delivered</c> or <c>delivery_unknown</c>, once a dispatched message's delivery is
/// known.</param>
/// <param name="Attachments">How many files the message carries.</param>
internal sealed record AgentHeldMessage(
    Guid Id, string SenderUserId, string? SenderName, string Text, string State, string? Outcome, DateTimeOffset HeldAt, int Attachments);
