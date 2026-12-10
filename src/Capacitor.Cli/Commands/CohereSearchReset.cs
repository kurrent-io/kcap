using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Setup.Intelligence;
using Capacitor.Cli.LocalEdition;

namespace Capacitor.Cli.Commands;

/// <summary>Search by meaning with Cohere embeds through the Cohere background-intelligence connection, so moving
/// background intelligence off Cohere puts search back to its default: the built-in model, or keyword search when this
/// version offers none. It runs the reuse <c>kcap setup --local</c> runs, which restarts the server.</summary>
sealed class CohereSearchReset(ILocalInstallerFactory installers) {
    public static bool IsNeeded(LocalEmbeddingSetting? recorded, IntelligenceSetupResponse applied) =>
        recorded is { Provider: LocalEmbeddingProvider.Cohere }
     && !(applied.Mode == IntelligenceModes.Provider && applied.Vendor == IntelligenceVendor.Cohere.Id);

    public async Task<CohereSearchResetOutcome> RunAsync(IProgress<LocalInstallEvent> progress, CancellationToken ct) {
        string? skipped = null;

        try {
            var installer = installers.Create();
            var builtin   = await LocalSetupTerminal.BuiltinModelAsync(installer, installer.Preflight(), new LocalEmbeddingAnswer.Builtin(), ct);
            LocalEmbeddingAnswer answer = builtin is null ? new LocalEmbeddingAnswer.Skip() : new LocalEmbeddingAnswer.Builtin();

            await installer.InstallAsync(new(SingleUser: false, Confirmed: false, answer, builtin), new SyncProgress<LocalInstallEvent>(e => {
                if (e is LocalInstallEvent.EmbeddingsSkipped { Code: not LocalEmbeddingSkipCode.Declined } k) skipped = k.Message;
                progress.Report(e);
            }), ct);

            // Read back rather than assumed: a model that cannot be downloaded leaves the recorded choice as it was.
            return installer.EmbeddingSetting?.Provider switch {
                LocalEmbeddingProvider.Builtin => new CohereSearchResetOutcome.Builtin(),
                LocalEmbeddingProvider.None    => new CohereSearchResetOutcome.Keyword(),
                _                              => new CohereSearchResetOutcome.Failed(skipped ?? "setup left the search setting as it was"),
            };
        } catch (Exception ex) {
            return new CohereSearchResetOutcome.Failed(LocalSetupJsonLines.Classify(ex).Message);
        }
    }
}
