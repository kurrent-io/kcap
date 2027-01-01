using System.Collections.Frozen;
using System.Reactive.Linq;
using Capacitor.App.Services;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit;

public sealed class FakeWorkItemPageApi : IWorkItemPageApi {
    public List<string> Calls { get; } = [];
    public bool Accepts { get; set; } = true;
    public IObservable<System.Reactive.Unit> Changed => Observable.Never<System.Reactive.Unit>();
    public IObservable<IReadOnlySet<string>> SuggestedSessions => Observable.Return<IReadOnlySet<string>>(FrozenSet<string>.Empty);
    public List<WorkItemLinkDto> Links { get; init; } = [];
    public List<WorkItemPartDetailDto> Parts { get; init; } = [Part("p1", "in_progress")];
    public string Status { get; init; } = "";
    public List<WorkItemLooseEndDto> LooseEnds { get; init; } = [];
    public List<WorkItemSessionDto> Sessions { get; init; } = [.. In("p1", "s1")];

    public static WorkItemPartDetailDto Part(string id, string status) => new() { WorkItemId = id, Title = id == "p1" ? "Card form" : id, Status = status };

    /// Sessions in a part, or on the work item itself when <paramref name="partId"/> is null.
    public static IEnumerable<WorkItemSessionDto> In(string? partId, params string[] sessionIds) => sessionIds.Select(id => Session(id, partId));

    public static WorkItemSessionDto Session(string id, string? partId = null) =>
        new() { SessionId = id, PartId = partId, Title = "Spike the card form", Vendor = "codex" };

    string _title = "Checkout";
    string? _goal = "Pay in two steps";

    public Task<WorkItemPartsDto?> ReadAsync(string workItemId, CancellationToken ct) => Task.FromResult<WorkItemPartsDto?>(
        new() { WorkItem = new() { WorkItemId = workItemId, Title = _title }, Goal = _goal, Status = Status, LooseEnds = LooseEnds, Parts = Parts, Links = Links, Sessions = Sessions });
    public Task<bool> RenameAsync(string workItemId, string title, CancellationToken ct) => Record($"title {title}", () => _title = title);
    public Task<bool> SetGoalAsync(string workItemId, string? goal, CancellationToken ct) => Record($"goal {goal ?? "<none>"}", () => _goal = goal);
    public Task<bool> SetStatusAsync(string workItemId, string? status, CancellationToken ct) => Record($"status {workItemId} {status ?? "<links>"}");
    public Task<bool> OrderPartsAsync(string workItemId, IReadOnlyList<string> partIds, CancellationToken ct) => Record($"order {string.Join(",", partIds)}");
    public Task<bool> MoveSessionAsync(string workItemId, string sessionId, CancellationToken ct) => Record($"move {sessionId} to {workItemId}");
    public Task<bool> SetWaitAsync(string partId, string waitsOnId, bool waits, CancellationToken ct) =>
        Record($"{(waits ? "wait" : "stop waiting")} {partId} on {waitsOnId}");

    public async Task<string?> AddPartAsync(string workItemId, string title, CancellationToken ct) =>
        await Record($"add {title}") ? "p9" : null;

    Task<bool> Record(string call, Action? apply = null) {
        Calls.Add(call);
        if (Accepts) apply?.Invoke();
        return Task.FromResult(Accepts);
    }

    public Task<bool> MakePartAsync(string workItemId, string looseEndId, CancellationToken ct) => throw new NotSupportedException();
    public Task<string?> CreateAsync(string projectId, string title, CancellationToken ct) => throw new NotSupportedException();
    public Task<string?> CreateForSessionAsync(string sessionId, string title, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> RemoveSessionAsync(string workItemId, string sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> RemovePartAsync(string workItemId, string partId, CancellationToken ct) => throw new NotSupportedException();
    public Task<WorkItemSuggestionDto?> ReadSuggestionAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> AcceptSuggestionAsync(string workItemId, string sessionId, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> DismissSuggestionAsync(string workItemId, string sessionId, CancellationToken ct) => throw new NotSupportedException();
}
