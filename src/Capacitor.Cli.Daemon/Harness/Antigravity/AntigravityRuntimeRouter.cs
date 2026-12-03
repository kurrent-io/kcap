using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>
/// The one <c>antigravity</c> factory the daemon registers: <c>agy</c> when it resolves, else the desktop app's engine.
/// Asked per call, so installing or removing <c>agy</c> moves the next launch without a restart.
/// </summary>
/// <remarks>Every member, defaulted ones included, is forwarded: a member left to the interface default would
/// answer for neither route.</remarks>
internal sealed class AntigravityRuntimeRouter(AntigravityHostedAgentRuntimeFactory agy, AntigravityEngineRuntimeFactory engine)
    : IHostedAgentRuntimeFactory {
    readonly IHostedAgentRuntimeFactory _agy    = agy;
    readonly IHostedAgentRuntimeFactory _engine = engine;

    IHostedAgentRuntimeFactory Route => _agy.IsAvailable() ? _agy : _engine;

    /// <summary>An agent the engine ran is asked about on the engine, whichever route is current: agy cannot resume a
    /// conversation it never created.</summary>
    IHostedAgentRuntimeFactory RouteFor(string? runtimeTransport) =>
        runtimeTransport == AntigravityEngineRuntime.Transport ? _engine : Route;

    public string Vendor => _agy.Vendor;

    public bool IsAvailable() => _agy.IsAvailable() || _engine.IsAvailable();

    public string CliPath => Route.CliPath;

    public string? AdvertisedCliVersion(Func<string, string?> probeCli) => Route.AdvertisedCliVersion(probeCli);

    public bool SupportsUnattended => Route.SupportsUnattended;

    public UnattendedSupport DescribeUnattendedSupport() => Route.DescribeUnattendedSupport();

    public bool SupportsPrReview => Route.SupportsPrReview;

    public bool SupportsBorrowedReviewFlow => Route.SupportsBorrowedReviewFlow;

    public string? BorrowedReviewContainment => Route.BorrowedReviewContainment;

    public bool BorrowedReviewRequiresIndependentSnapshot => Route.BorrowedReviewRequiresIndependentSnapshot;

    public bool ReviewFlowRedirectsHome => Route.ReviewFlowRedirectsHome;

    public IReviewerModelResolver? ReviewerModelResolver => Route.ReviewerModelResolver;

    public bool SupportsModelSelection => Route.SupportsModelSelection;

    public bool SupportsRestartResume(string? runtimeTransport) => RouteFor(runtimeTransport).SupportsRestartResume(runtimeTransport);

    public bool SupportsReviewerRestartResume(string? runtimeTransport, WorkLocation work) =>
        RouteFor(runtimeTransport).SupportsReviewerRestartResume(runtimeTransport, work);

    public bool ResumesIdleWithoutPrompt(string? runtimeTransport) => RouteFor(runtimeTransport).ResumesIdleWithoutPrompt(runtimeTransport);

    public bool ReportsLostWork(string? transcriptPath) => Route.ReportsLostWork(transcriptPath);

    public Task<IReadOnlyList<VendorModelOption>?> ProbeModelsAsync(CancellationToken ct) => Route.ProbeModelsAsync(ct);

    public Task<IReadOnlyList<VendorModelOption>?> ProbeModelsAsync(string? configDirectory, CancellationToken ct) =>
        Route.ProbeModelsAsync(configDirectory, ct);

    public IReadOnlyList<string> CatalogFingerprintPaths => Route.CatalogFingerprintPaths;

    public IReadOnlyList<string> CatalogFingerprintPathsFor(string? configDirectory) => Route.CatalogFingerprintPathsFor(configDirectory);

    public bool CatalogWrittenByProbedCli(string path, byte[] content) => Route.CatalogWrittenByProbedCli(path, content);

    public AttachmentPlacement AttachmentPlacementFor(LaunchKind kind) => Route.AttachmentPlacementFor(kind);

    public IReadOnlyList<string> ContextCapabilities(string? cliVersion) => Route.ContextCapabilities(cliVersion);

    public AgentPostureEnforcement PostureEnforcement => Route.PostureEnforcement;

    /// <summary>Both routes keep an agent's home in the same place, so either releases it.</summary>
    public void ReleaseResumeState(string agentId) => Route.ReleaseResumeState(agentId);

    /// <summary>A resumed or continued agent starts on the route its ledger entry names.</summary>
    public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) =>
        RouteFor(ctx.RequestedTransport).StartAsync(ctx, ct);
}
