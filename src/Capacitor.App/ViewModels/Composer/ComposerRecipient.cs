namespace Capacitor.App.ViewModels.Composer;

/// The guest picked with @, and where its "@{Display}" token sits in the composer text.
public sealed record ComposerRecipient(string ParticipantId, string Display, int Start, int Length);
