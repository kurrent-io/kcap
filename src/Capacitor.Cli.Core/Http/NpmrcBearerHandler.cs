namespace Capacitor.Cli.Core.Http;

/// <summary>Sends npm's own token for the URI each request actually goes to, so a client aimed somewhere else after
/// it was configured never carries a token meant for the registry.</summary>
sealed class NpmrcBearerHandler(UserHome home) : DelegatingHandler {
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        // Only https carries a token, so plain http never waits on the file. Off the caller's thread, so a file on a
        // stalled mount is bounded by the request's own timeout.
        if (request.RequestUri is { Scheme: "https" } uri
         && await Task.Run(() => NpmrcAuthToken.Read(uri, home, Environment.GetEnvironmentVariable), ct).WaitAsync(ct) is { } token)
            request.Headers.Authorization = new("Bearer", token);

        return await base.SendAsync(request, ct);
    }
}
