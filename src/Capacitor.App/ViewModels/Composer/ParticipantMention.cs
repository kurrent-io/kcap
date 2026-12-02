namespace Capacitor.App.ViewModels.Composer;

/// A group participant the composer can ask. ReadOnlyEnforced: its vendor enforces a read-only ask rather than only instructing it.
/// Detail: its model and effort as the picker shows them beside its name; null when neither is known.
public sealed record ParticipantMention(string ParticipantId, string Display, string Vendor, bool ReadOnlyEnforced, string? Detail = null) {
    /// What "@" types for it: <see cref="Display"/> without its spaces, so the name is one token ("Codex 2" is "@Codex2").
    public string Handle => MentionHandles.Of(Display);
}
