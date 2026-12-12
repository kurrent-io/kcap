namespace Capacitor.Cli.Core.LocalEdition;

/// <summary>What a version's signed manifest says about a built-in model set.</summary>
/// <param name="Model">The model set it offers, or null when it offers none or could not be read.</param>
/// <param name="Failure">Why the manifest could not be fetched or verified, or null when it was read: a null
/// <paramref name="Model"/> then means the version offers none.</param>
public sealed record LocalEmbeddingOfferLookup(LocalEmbeddingModelManifest? Model, string? Failure);
