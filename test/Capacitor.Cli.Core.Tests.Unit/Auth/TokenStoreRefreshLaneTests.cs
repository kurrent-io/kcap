using System.Net;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Core.Tests.Unit.Auth;

/// <summary>
/// The refreshes run on a client the store is handed, never one it builds. A store that makes its
/// own reaches the real WorkOS host from a unit test, and the only way to tell the two apart is to
/// hand it a client and see whether the request arrives.
/// </summary>
public class TokenStoreRefreshLaneTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static StoredTokens Expired => new() {
        AccessToken    = "stale",
        RefreshToken   = "rt",
        ClientId       = "cid",
        ExpiresAt      = DateTimeOffset.UtcNow.AddMinutes(-1),
        GitHubUsername = "alice",
        Provider       = AuthProvider.WorkOS
    };

    [Test]
    public async Task The_workos_refresh_reaches_the_client_it_was_given() {
        using var script = new AuthHttpScript(
            _ => AuthHttp.Json("""{"access_token":"fresh","refresh_token":"rotated"}"""));
        var store = AuthFixtures.NewTokenStore(Config.Root, script);
        await store.SaveAsync("default", Expired);

        var refreshed = await store.GetValidTokensForProfileAsync("default");

        await Assert.That(script.Seen)
            .Contains("POST https://api.workos.com/user_management/authenticate");
        await Assert.That(refreshed!.AccessToken).IsEqualTo("fresh");
    }

    /// The rotated refresh token is persisted, not just returned: WorkOS spends the old one on use,
    /// so a store that returned the new pair without writing it would re-send a consumed token.
    [Test]
    public async Task The_rotated_refresh_token_is_written_back() {
        using var script = new AuthHttpScript(
            _ => AuthHttp.Json("""{"access_token":"fresh","refresh_token":"rotated"}"""));
        var store = AuthFixtures.NewTokenStore(Config.Root, script);
        await store.SaveAsync("default", Expired);

        await store.GetValidTokensForProfileAsync("default");

        var persisted = await store.LoadAsync("default");
        await Assert.That(persisted!.RefreshToken).IsEqualTo("rotated");
    }

    /// A refresh token WorkOS refused is retired on disk, so the next read reports Expired without
    /// presenting it again, while the identity stays for `kcap status` to name.
    [Test]
    public async Task A_refused_refresh_token_is_retired_and_never_sent_again() {
        using var script = new AuthHttpScript(
            _ => AuthHttp.Status(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""));
        var store = AuthFixtures.NewTokenStore(Config.Root, script);
        await store.SaveAsync("default", Expired);

        await Assert.That(await store.GetValidTokensForProfileAsync("default")).IsNull();

        var later = await store.GetValidTokensForServerAsync("default", "https://kcap.example.com");

        await Assert.That(later.Status).IsEqualTo(AuthStatus.Expired);
        await Assert.That(script.Seen.Count(s => s.EndsWith("/user_management/authenticate", StringComparison.Ordinal))).IsEqualTo(1);

        var persisted = await store.LoadAsync("default");
        await Assert.That(persisted!.RefreshToken).IsNull();
        await Assert.That(persisted.GitHubUsername).IsEqualTo("alice");
    }

    /// Once WorkOS has refused the token, the retirement is written even if the caller cancels:
    /// a cancelled write would leave the refused token on disk to be sent again.
    [Test]
    public async Task A_refused_refresh_token_is_retired_when_the_caller_cancels_after_the_refusal() {
        using var cts    = new CancellationTokenSource();
        using var script = new AuthHttpScript(_ => {
            cts.Cancel();

            return AuthHttp.Status(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
        });
        var store = AuthFixtures.NewTokenStore(Config.Root, script);
        await store.SaveAsync("default", Expired);

        try {
            await store.ForceRefreshAsync("default", "stale", ct: cts.Token);
        } catch (OperationCanceledException) { }

        await Assert.That(script.Seen.Count).IsEqualTo(1);
        await Assert.That((await store.LoadAsync("default"))!.RefreshToken).IsNull();
    }

    /// A reader that saw a refresh token before the lock, and finds it retired by a peer once it holds
    /// the lock, reports the token expired without sending anything.
    [Test]
    public async Task A_reader_queued_behind_a_retirement_sends_nothing() {
        using var script = new AuthHttpScript(
            _ => AuthHttp.Json("""{"access_token":"fresh","refresh_token":"rotated"}"""));
        var store = AuthFixtures.NewTokenStore(Config.Root, script);
        await store.SaveAsync("default", Expired);
        var tokenFile = store.TokenPath("default");
        var retired   = (await File.ReadAllTextAsync(tokenFile)).Replace("\"rt\"", "null", StringComparison.Ordinal);

        Task<StoredTokens?> reader;
        await using (new FileStream(Path.ChangeExtension(tokenFile, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
            reader = store.GetValidTokensForProfileAsync("default");
            await Task.Delay(200);
            await File.WriteAllTextAsync(tokenFile, retired);
        }

        await Assert.That(await reader).IsNull();
        await Assert.That(script.Seen).IsEmpty();
    }

    static StoredTokens ExpiredFrom(string provider) => Expired with {
        Provider  = provider,
        ServerUrl = "https://kcap.example.com",
    };

    /// A caller that can wait must be able to tell a sign-in that needs replacing from a network that is not up yet.
    [Test]
    [Arguments(AuthProvider.WorkOS, HttpStatusCode.ServiceUnavailable, true)]
    [Arguments(AuthProvider.WorkOS, HttpStatusCode.BadRequest, false)]
    [Arguments(AuthProvider.GitHubApp, HttpStatusCode.ServiceUnavailable, true)]
    [Arguments(AuthProvider.GitHubApp, HttpStatusCode.Unauthorized, false)]
    public async Task An_unanswered_refresh_is_told_apart_from_a_refused_one(string provider, HttpStatusCode answer, bool unanswered) {
        using var script = new AuthHttpScript(_ => AuthHttp.Status(answer, "{}"));
        var store = StoreWithoutReplays(script);
        await store.SaveAsync("default", ExpiredFrom(provider));

        var resolution = await store.GetValidTokensForServerAsync("default", "https://kcap.example.com");

        await Assert.That(resolution.Status).IsEqualTo(AuthStatus.Expired);
        await Assert.That(resolution.RefreshUnanswered).IsEqualTo(unanswered);
    }

    [Test]
    public async Task A_refresh_lock_held_by_a_peer_throughout_counts_as_unanswered() {
        using var script = new AuthHttpScript(_ => AuthHttp.Json("""{"access_token":"fresh"}"""));
        var time  = new FakeTimeProvider(DateTimeOffset.UtcNow) { AutoAdvanceAmount = TimeSpan.FromMinutes(1) };
        var store = AuthFixtures.NewTokenStore(Config.Root, script, time: time);
        await store.SaveAsync("default", ExpiredFrom(AuthProvider.WorkOS));

        TokenResolution resolution;
        await using (new FileStream(Path.ChangeExtension(store.TokenPath("default"), ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            resolution = await store.GetValidTokensForServerAsync("default", "https://kcap.example.com").WaitAsync(TimeSpan.FromSeconds(20));

        await Assert.That(resolution.RefreshUnanswered).IsTrue();
        await Assert.That(script.Seen).IsEmpty();
    }

    TokenStore StoreWithoutReplays(HttpMessageHandler handler) {
        var factory = new PlainHttpClientFactory(handler);
        var workos  = new WorkOSClient(factory, TimeProvider.System, replayBudget: TimeSpan.Zero);

        return new TokenStore(Config.Root, ProfileOverrides.None, factory, workos, TimeProvider.System);
    }
}
