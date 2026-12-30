using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Pi;

internal sealed class PiReviewerModelResolver(DaemonConfig config) : IReviewerModelResolver {
    public string Vendor => DaemonRunner.PiVendor;
    public string PolicyVersion => "pi-reviewer-model-v1";

    public ReviewerModelResolution Resolve(string requestedModel) {
        if (!ReviewerModelSyntax.IsWellFormed(requestedModel))
            return new(ReviewerModelDisposition.Invalid, DiagnosticCode: "malformed_model_id");

        var model = requestedModel.Trim();
        var slash = model.IndexOf('/');
        if (slash <= 0 || slash == model.Length - 1 || model.StartsWith('-')
            || config.VendorModels?.GetValueOrDefault(Vendor)?.Any(option => option.Value == model) != true)
            return new(ReviewerModelDisposition.Unavailable);

        // Provider and id are both case-sensitive. An id may itself contain slashes.
        return new(ReviewerModelDisposition.Accept,
            CanonicalRequestedModel: model,
            LaunchModel: model,
            EquivalenceKey: $"pi/{model}");
    }
}
