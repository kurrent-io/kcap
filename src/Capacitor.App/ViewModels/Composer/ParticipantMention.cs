namespace Capacitor.App.ViewModels.Composer;

/// A group participant the composer can ask. ReadOnlyEnforced: its vendor enforces a read-only ask rather than only instructing it.
public sealed record ParticipantMention(string ParticipantId, string Display, string Vendor, bool ReadOnlyEnforced);
