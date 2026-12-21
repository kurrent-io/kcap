namespace Capacitor.App.Services;

/// <summary>The agents a daemon stop ended that its next start will not bring back.</summary>
/// <param name="Certain">False when the daemon's resume records could not settle it for every one of them.</param>
public sealed record AgentsNotResuming(IReadOnlyList<string> Names, bool Certain) {
    public static AgentsNotResuming None { get; } = new([], true);
}
