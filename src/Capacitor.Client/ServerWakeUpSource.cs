using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.WakeUps;

namespace Capacitor.Client;

public sealed class ServerWakeUpSource : IWakeUpSource, IAsyncDisposable {
    readonly AuthenticatedServerReads<SessionWakeUpsClient> _reads;

    public ServerWakeUpSource(ConfigRoot config, ProfileContext? profiles, ProfileOverrides env,
            MachineAuth machine, AuthenticatedServerReads<SessionWakeUpsClient>.ClientFactory? factory = null,
            LocalRoot? localRoot = null) {
        _reads = new(config, profiles, env, machine, (http, url) => new SessionWakeUpsClient(http, url), factory, localRoot: localRoot);
    }

    public ServerWakeUpSource(ConfigRoot config, ProfileContext? profiles,
            AuthenticatedServerReads<SessionWakeUpsClient>.ClientFactory factory) {
        _reads = new(config, profiles, (http, url) => new SessionWakeUpsClient(http, url), factory);
    }

    public Task<SessionWakeUpsRead> ReadAsync(string sessionId, CancellationToken ct) =>
        _reads.ReadAsync((channel, token) => channel.ReadAsync(sessionId, token), read => read.Kind == SessionWakeUpsReadKind.SignedOut,
            SessionWakeUpsRead.Of(SessionWakeUpsReadKind.SignedOut), SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable), ct);

    public void InvalidateAuthentication() => _reads.Invalidate();

    public ValueTask DisposeAsync() => _reads.DisposeAsync();
}
