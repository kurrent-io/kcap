namespace Capacitor.Cli.Daemon.Services;

/// <summary>One request read off the steering socket. <see cref="Path"/> carries no query string.</summary>
internal sealed record SteeringHttpRequest(string Method, string Path, byte[] Body) {
    /// <summary>Cancelled when the client closes its connection while the route runs. A client that half-closes after
    /// sending its request reads as gone.</summary>
    public CancellationToken Closed { get; init; }
}
