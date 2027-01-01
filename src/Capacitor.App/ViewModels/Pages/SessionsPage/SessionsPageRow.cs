namespace Capacitor.App.ViewModels.Pages.SessionsPage;

/// <param name="OwnerName">Null on the viewer's own sessions.</param>
public sealed record SessionsPageRow(
    string SessionId,
    string Title,
    string Subtitle,
    string LastActiveText,
    AgentStatusPresentation Status,
    string? Vendor = null,
    string? OwnerName = null,
    string? OwnerInitials = null,
    string? OwnerAvatarUrl = null) {
    /// The vendor's mark takes the leading slot while no status glyph needs it; an active status glyph replaces it in place.
    public bool VendorLeads => Vendor is { Length: > 0 } && !Status.HasGlyph;
}
