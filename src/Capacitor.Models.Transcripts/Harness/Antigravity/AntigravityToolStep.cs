namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// What a tool step says of itself, kept beside its result while that waits for its call.
/// <param name="Place">Its `step_index`, which the step keeps each time it is written; null when it has none.</param>
sealed record AntigravityToolStep(string? Status, string? Place, bool HasError);
