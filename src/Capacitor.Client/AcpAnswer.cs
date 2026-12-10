namespace Capacitor.Client;

public sealed record AcpAnswer(IReadOnlyList<string> SelectedOptionIds, string? FreeText);
