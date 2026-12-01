namespace Capacitor.App.ViewModels.GroupChats;

/// A participant the conversation can switch back to.
public sealed record ContinueWithParticipant(string ParticipantId, string Vendor, string Label, string? Model) {
    public string AccessibleName => $"Make {Label} the main agent";
}
