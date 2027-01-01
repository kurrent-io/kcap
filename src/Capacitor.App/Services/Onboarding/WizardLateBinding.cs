using Capacitor.App.Services.LocalSetup;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Files;
using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.App.Services.Onboarding;

/// <summary>
/// <see cref="ILocalControlOps"/> that resolves its daemon socket per CALL. The wizard's Defaults
/// step can rename the daemon after the daemon step was composed, and a pinned name would send the
/// consent put to a socket nobody answers — which fails closed, and therefore silently.
/// </summary>
public sealed class LateBoundLocalControlOps(Func<ILocalControlOps> bind) : ILocalControlOps {
    public Task<StopAgentResult> StopAgentAsync(string agentId, bool force, CancellationToken ct) =>
        bind().StopAgentAsync(agentId, force, ct);

    public Task<ConsentPolicyDto> GetConsentPolicyAsync(CancellationToken ct) =>
        bind().GetConsentPolicyAsync(ct);

    public Task<ConsentAckDto> PutConsentPolicyAsync(ConsentPolicyDto policy, CancellationToken ct) =>
        bind().PutConsentPolicyAsync(policy, ct);

    public Task<ConsentAckDto> PutConsentPolicyV2Async(ConsentPolicyPutV2Dto put, CancellationToken ct) =>
        bind().PutConsentPolicyV2Async(put, ct);

    public Task<ConsentAckDto> ResolveConsentAsync(ConsentResolveDto resolve, CancellationToken ct) =>
        bind().ResolveConsentAsync(resolve, ct);

    public Task<PermissionAckDto> ResolvePermissionAsync(PermissionResolveDto resolve, CancellationToken ct) =>
        bind().ResolvePermissionAsync(resolve, ct);

    public Task<SendTextResult> SendTextAsync(string agentId, string text, CancellationToken ct) =>
        bind().SendTextAsync(agentId, text, ct);

    public Task<SendTextResult> SendTextWithAttachmentsAsync(string agentId, string text, IReadOnlyList<string> attachmentIds, CancellationToken ct) =>
        bind().SendTextWithAttachmentsAsync(agentId, text, attachmentIds, ct);

    public Task<DaemonSettingsAckDto> PutDaemonSettingsAsync(DaemonSettingsPutDto put, CancellationToken ct) =>
        bind().PutDaemonSettingsAsync(put, ct);

    public Task<SessionRenameAckDto> RenameSessionAsync(SessionRenameDto rename, CancellationToken ct) =>
        bind().RenameSessionAsync(rename, ct);

    public Task<HandoffProbeReplyDto?> ProbeHandoffAsync(HandoffProbeRequestDto request, CancellationToken ct) =>
        bind().ProbeHandoffAsync(request, ct);

    public Task<HandoffOutcomeDto?> ReadHandoffOutcomeAsync(string sessionId, CancellationToken ct) =>
        bind().ReadHandoffOutcomeAsync(sessionId, ct);

    public Task<ResumeProbeReplyDto?> ProbeResumeAsync(ResumeProbeRequestDto request, CancellationToken ct) =>
        bind().ProbeResumeAsync(request, ct);

    public Task<IReadOnlyList<HostedAgentCommand>> ListCommandsAsync(string agentId, CancellationToken ct) =>
        bind().ListCommandsAsync(agentId, ct);

    public Task<CommandsQueryReplyDto> QueryCommandsAsync(CommandsQueryDto query, CancellationToken ct) => bind().QueryCommandsAsync(query, ct);

    public Task<FileSearchResult> QueryFilesAsync(FilesQueryDto query, CancellationToken ct) => bind().QueryFilesAsync(query, ct);
    public IAsyncEnumerable<LiveReply> WatchReplyAsync(string agentId, CancellationToken ct) =>
        bind().WatchReplyAsync(agentId, ct);
}

/// <summary>
/// <see cref="IKcapCli"/> rebound per CALL, for the same reason: profile, canonical server and
/// daemon name are all still being written while the wizard is open. <see cref="CliPath"/> is the
/// exception — the binary can't move mid-wizard, and it is read from UI bindings, which must not
/// pay a config load per get.
/// </summary>
public sealed class LateBoundKcapCli(Func<IKcapCli> bind, string? cliPath) : IKcapCli {
    public string? CliPath => cliPath;

    public Task<string?> VersionAsync(CancellationToken ct) => bind().VersionAsync(ct);

    public Task<ServiceSnapshot?> ServiceStatusAsync(CancellationToken ct) => bind().ServiceStatusAsync(ct);

    public Task<ServiceSnapshot?> ServiceStatusAsync(string daemonName, CancellationToken ct) =>
        bind().ServiceStatusAsync(daemonName, ct);

    public Task<bool> SupportsServiceRetireAsync(CancellationToken ct) => bind().SupportsServiceRetireAsync(ct);
    public Task<bool> SupportsServiceInstallFlagsAsync(IReadOnlyList<string> flags, CancellationToken ct) =>
        bind().SupportsServiceInstallFlagsAsync(flags, ct);

    public Task<ProcessResult> ServiceStartVerifiedAsync(CancellationToken ct) => bind().ServiceStartVerifiedAsync(ct);

    public Task<ProcessResult> ServiceReloadAsync(CancellationToken ct) => bind().ServiceReloadAsync(ct);
    public Task<ProcessResult> RepointFromAsync(string dir, CancellationToken ct) => bind().RepointFromAsync(dir, ct);

    public Task<ProcessResult> ServiceInstallWindowsServiceAsync(CancellationToken ct) => bind().ServiceInstallWindowsServiceAsync(ct);

    public Task<ProcessResult> ServiceInstallVerifiedAsync(
            bool replace, CancellationToken ct, string? retireServiceId = null, string? retireProfile = null, bool activate = false) =>
        bind().ServiceInstallVerifiedAsync(replace, ct, retireServiceId, retireProfile, activate);

    public Task<ProcessResult> DetachedStartAsync(string bootAttemptId, CancellationToken ct) =>
        bind().DetachedStartAsync(bootAttemptId, ct);

    public Task<ProcessResult> DaemonStopAsync(bool supervised, CancellationToken ct) => bind().DaemonStopAsync(supervised, ct);

    public Task<ImportDiscoveryReport?> ImportDiscoverAsync(IReadOnlyList<string> vendorFlags, CancellationToken ct) =>
        bind().ImportDiscoverAsync(vendorFlags, ct);

    public Task<Cli.Core.Setup.Intelligence.IntelligenceSetupOutcome> LocalIntelligenceAsync(
            Cli.Core.Setup.Intelligence.IntelligenceAnswer answer, string? model, string? apiKey, string? baseUrl, bool? importOutcomes,
            CancellationToken ct) =>
        bind().LocalIntelligenceAsync(answer, model, apiKey, baseUrl, importOutcomes, ct);

    public Task<Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome> LocalIntelligenceStatusAsync(CancellationToken ct) =>
        bind().LocalIntelligenceStatusAsync(ct);

    public Task<Cli.Core.Setup.Intelligence.IntelligenceSettingsOutcome> LocalIntelligencePreferencesAsync(
            bool? importOutcomes, int? dailyLimit, CancellationToken ct) =>
        bind().LocalIntelligencePreferencesAsync(importOutcomes, dailyLimit, ct);

    public Task<ProcessResult> PluginInstallAsync(string? vendorFlag, CancellationToken ct, IReadOnlyList<string>? options = null) =>
        bind().PluginInstallAsync(vendorFlag, ct, options);

    public Task<ProcessResult> PluginRemoveAsync(string? vendorFlag, CancellationToken ct) => bind().PluginRemoveAsync(vendorFlag, ct);
    public Task<ProcessResult> PluginRecordingAsync(string vendorFlag, bool enabled, CancellationToken ct) =>
        bind().PluginRecordingAsync(vendorFlag, enabled, ct);

    public Task<ProcessResult> AccountsAsync(MutationVerb verb, AccountArgs args, CancellationToken ct) =>
        bind().AccountsAsync(verb, args, ct);

    public Task<StreamingResult> ImportAsync(ImportRequest request, Action<StreamedLine> onLine, CancellationToken ct) =>
        bind().ImportAsync(request, onLine, ct);

    public Task<StreamingResult> SetupLocalAsync(
            LocalEmbeddingChoice embeddings, Action<StreamedLine> onLine, CancellationToken interrupt, CancellationToken ct,
            bool windowsService = false) =>
        bind().SetupLocalAsync(embeddings, onLine, interrupt, ct, windowsService);

    public Task<StreamingResult> LocalFetchAsync(Action<StreamedLine> onLine, CancellationToken interrupt) =>
        bind().LocalFetchAsync(onLine, interrupt);

    public Task<StreamingResult> LocalUpgradeAsync(Action<StreamedLine> onLine, CancellationToken interrupt, CancellationToken ct) =>
        bind().LocalUpgradeAsync(onLine, interrupt, ct);

    public Task<StreamingResult> UninstallAsync(bool purgeLocal, bool keepConfig, Action<StreamedLine> onLine, CancellationToken ct) =>
        bind().UninstallAsync(purgeLocal, keepConfig, onLine, ct);

    public Task<ProcessResult> LocalStartAsync(CancellationToken ct) => bind().LocalStartAsync(ct);

    public Task<Cli.Core.LocalEdition.LocalServerReading?> LocalStatusAsync(CancellationToken ct) => bind().LocalStatusAsync(ct);
    public Task<ProcessResult> HideSessionAsync(string sessionId, CancellationToken ct) => bind().HideSessionAsync(sessionId, ct);
    public Task<ProcessResult> DisableSessionAsync(string sessionId, CancellationToken ct) => bind().DisableSessionAsync(sessionId, ct);
}
