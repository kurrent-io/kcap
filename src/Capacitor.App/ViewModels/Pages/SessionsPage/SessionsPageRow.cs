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
    string? OwnerAvatarUrl = null);
