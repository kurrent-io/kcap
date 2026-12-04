using Capacitor.Cli.Core.FirstRun;
using Capacitor.Cli.Core.Harness;

namespace Capacitor.Cli.Commands;

/// <summary>
/// The browser's Import step when <c>import_past_sessions</c> already answers it: an empty report lets the screen
/// move on without offering a choice, and the terminal import step then applies the policy.
/// </summary>
sealed class PolicyImportLane : IFirstRunImportLane {
    public static PolicyImportLane Instance { get; } = new();

    public Task<ReportFirstRunImportRequest?> DiscoverAsync(
            IReadOnlyList<HarnessId>? vendors, DateTimeOffset asOf, CancellationToken ct) =>
        Task.FromResult<ReportFirstRunImportRequest?>(new ReportFirstRunImportRequest { Repos = [], Unmatched = [], RepoTotal = 0 });

    public Task<FirstRunImportResult> ImportAsync(
            FirstRunImportAnswer answer, DateOnly today, CancellationToken ct, FirstRunAgentsAnswer? agents = null) =>
        Task.FromResult(new FirstRunImportResult(new FirstRunImportTotals(0, 0, 0)));
}
