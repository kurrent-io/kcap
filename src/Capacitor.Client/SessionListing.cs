namespace Capacitor.Client;

/// What a listing read is asked for: one project's sessions or, with none, every project's, and whose.
public sealed record SessionListing(string? Project, RailScope Scope);
