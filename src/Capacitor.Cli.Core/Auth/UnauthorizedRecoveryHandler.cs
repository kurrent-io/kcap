using System.Net;
using System.Net.Http.Headers;

namespace Capacitor.Cli.Core.Auth;

/// <summary>
/// Applies the credential source's bearer, and — unless <paramref name="recover"/> says otherwise —
/// recovers from a single 401 by rotating it and resending once, since a bearer can be locally valid
/// yet already refused. Only ONE component may own 401-retry on a client, or one rejection multiplies
/// into several rotations, so only the client-construction choke point installs it.
///
/// <para>Applying the bearer is not optional: a lane that omits this handler sends anonymously. A
/// lane that wants the credential but not the rotation takes <paramref name="recover"/> false.</para>
/// </summary>
internal sealed class UnauthorizedRecoveryHandler(ICredentialSource source, bool recover = true) : DelegatingHandler {
    // Swapped whole, never mutated in place, so concurrent requests see one bearer or the other.
    string? _current;

    // Memoized so a no-bearer state (NoAuthRequired, Expired, NotAuthenticated, WrongServer) is
    // resolved once per handler instance rather than once per send. IHttpClientFactory rotates the
    // handler chain on its own lifetime, so a credential that appears later still reaches a fresh instance.
    Task<Seed>? _seed;

    protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) {
        // The handler's own bearer, not the client's default header, which still carries the refused one.
        var applied    = Volatile.Read(ref _current);
        var unanswered = false;

        Task<Seed>? seed = null;

        if (applied is null) {
            seed                  = StartSeed(cancellationToken);
            (applied, unanswered) = await SeedAsync(seed);
        }

        if (applied is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", applied);

        var response = await base.SendAsync(request, cancellationToken);

        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
        if (!recover) return response;

        // A refusal with nothing sent says the credential did not exist when this handler resolved,
        // not that it never will: a session client is built once and held for the process's life, so
        // a login finishing after that would otherwise leave every later send anonymous. Dropping the
        // memo is what lets the next one ask again. Only this send's own: a later send may be waiting on a newer one.
        if (applied is null) Forget(seed);

        if (!CanResend(request)) return Marked(response);

        // `applied`, not a re-read: a peer may have rotated already, and blaming its fresh credential
        // would discard one the server never refused. With nothing refused the source re-reads, which
        // is the only repair available when the rejection names no token.
        var rotated = await source.RotateAsync(applied, cancellationToken);

        unanswered = rotated.RefreshUnanswered;

        if (rotated.Bearer is null) return Marked(response);

        Volatile.Write(ref _current, rotated.Bearer);

        // Asked after the rotation, which can take a while: a request its caller has withdrawn meanwhile gets the
        // refusal it already has. A request with no guard is resent as ever.
        if (request.Options.TryGetValue(HttpClientExtensions.MayResend, out var mayResend) && !mayResend()) return Marked(response);

        response.Dispose();

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rotated.Bearer);

        // base.SendAsync, not recursion: exactly one extra attempt, so a second 401 reaches the caller.
        return Marked(await base.SendAsync(request, cancellationToken));

        HttpResponseMessage Marked(HttpResponseMessage answer) {
            if (unanswered && answer.StatusCode == HttpStatusCode.Unauthorized) answer.MarkRefreshUnanswered(request);

            return answer;
        }
    }

    // A registered client resolves on first send, because the container cannot resolve it at build
    // time. Concurrent first sends may both start a resolve, but only the one that wins the
    // CompareExchange is awaited by every caller.
    Task<Seed> StartSeed(CancellationToken ct) {
        if (Volatile.Read(ref _seed) is { } already) return already;

        var started = ResolveOnceAsync(ct);

        return Interlocked.CompareExchange(ref _seed, started, null) ?? started;
    }

    async Task<Seed> SeedAsync(Task<Seed> seed) {
        try {
            var state = await seed;

            // Kept, it would leave every later send anonymous once the refresh can be answered again.
            if (state.RefreshUnanswered) Forget(seed);

            return state;
        } catch {
            // A throw is not an answer, and neither is the first caller's cancellation. Memoized, one
            // of them would be this handler's verdict for every later send it serves.
            Forget(seed);

            throw;
        }
    }

    void Forget(Task<Seed>? seed) => _ = Interlocked.CompareExchange(ref _seed, null, seed);

    async Task<Seed> ResolveOnceAsync(CancellationToken ct) {
        var state = await source.ResolveAsync(ct);

        if (state.Bearer is null) return new(null, state.RefreshUnanswered);

        Interlocked.CompareExchange(ref _current, state.Bearer, null);

        return new(Volatile.Read(ref _current), false);
    }

    // Not the whole CredentialState: its resolution holds the refresh token, and a handler can live as long as the process.
    readonly record struct Seed(string? Bearer, bool RefreshUnanswered);

    // Only a body that re-serializes can be replayed; a stream-backed one is consumed by the first
    // attempt. JsonContent must stay listed or the JSON-posting call sites lose recovery.
    static bool CanResend(HttpRequestMessage request) => request.Content is null || CanReplay(request.Content);

    static bool CanReplay(HttpContent content) =>
        content is ByteArrayContent or JsonContent || content is MultipartContent parts && parts.All(CanReplay);
}
