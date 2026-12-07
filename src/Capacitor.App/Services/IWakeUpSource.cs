using Capacitor.Cli.Core.WakeUps;

namespace Capacitor.App.Services;

/// One read of a session's wake-ups, however the app reaches the server.
public interface IWakeUpSource {
    Task<SessionWakeUpsRead> ReadAsync(string sessionId, CancellationToken ct);
}
