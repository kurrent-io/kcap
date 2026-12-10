using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Setup.Intelligence;
using Capacitor.Cli.LocalEdition;

namespace Capacitor.Cli.Commands;

/// <summary>Search by meaning with Cohere embeds through the Cohere background-intelligence connection, so moving
/// background intelligence off Cohere puts search back to its default: the built-in model, or keyword search when this
/// version offers none. It runs the reuse <c>kcap setup --local</c> runs, which restarts the server.</summary>
sealed class CohereSearchReset(ILocalInstallerFactory installers, LocalRoot root) {
    public static bool IsNeeded(LocalEmbeddingSetting? recorded, IntelligenceSetupResponse applied) =>
        recorded is { Provider: LocalEmbeddingProvider.Cohere }
     && !(applied.Mode == IntelligenceModes.Provider && applied.Vendor == IntelligenceVendor.Cohere.Id);

    public async Task<CohereSearchResetOutcome> RunAsync(IProgress<LocalInstallEvent> progress, CancellationToken ct) {
        string?         skipped   = null;
        LocalInstaller? installer = null;

        try {
            installer = installers.Create();
            var plan      = installer.Preflight();
            var offer     = await installer.ReadEmbeddingOfferAsync(plan.Existing?.Version ?? plan.Version, ct);

            // Only a manifest that names no model means keyword search; one that cannot be read says nothing.
            if (offer.Failure is { } failure)
                return new CohereSearchResetOutcome.Failed(SearchResetFailure.LookupFailed, $"The built-in search model could not be looked up ({failure}).");

            var builtin = offer.Model;
            LocalEmbeddingAnswer answer = builtin is null ? new LocalEmbeddingAnswer.Skip() : new LocalEmbeddingAnswer.Builtin();

            await installer.InstallAsync(new(SingleUser: false, Confirmed: false, answer, builtin), new SyncProgress<LocalInstallEvent>(e => {
                if (e is LocalInstallEvent.EmbeddingsSkipped { Code: not LocalEmbeddingSkipCode.Declined } k) skipped = k.Message;
                progress.Report(e);
            }), ct);

            // Read back rather than assumed: a model that cannot be downloaded leaves the recorded choice as it was.
            return installer.EmbeddingSetting?.Provider switch {
                LocalEmbeddingProvider.Builtin => new CohereSearchResetOutcome.Builtin(),
                LocalEmbeddingProvider.None    => new CohereSearchResetOutcome.Keyword(),
                _                              => new CohereSearchResetOutcome.Failed(SearchResetFailure.NotMoved, skipped ?? "setup left the search setting as it was"),
            };
        } catch (Exception ex) {
            // Setup records the new setting before it restarts and checks the server, so a later step can fail after it.
            var recorded = installer?.EmbeddingSetting;
            var moved    = recorded is not null and not { Provider: LocalEmbeddingProvider.Cohere };

            // Pending makes the next setup, or a Search save in the app, rewrite the unit with the choice unchanged.
            if (moved) LocalEmbeddingStep.Record(root, recorded! with { Pending = true }, progress);

            return new CohereSearchResetOutcome.Failed(moved ? SearchResetFailure.Unfinished : SearchResetFailure.NotMoved,
                LocalSetupJsonLines.Classify(ex).Message);
        }
    }
}
