using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.Tests.Unit.History;

public class HistoryIdentityTests {
    const string Server = "https://kcap.example";

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static StoredTokens Signed(string subject, string login = "octocat", string? server = Server) => new() {
        AccessToken = AccessTokens.ForSubject(subject), ExpiresAt = DateTimeOffset.UnixEpoch, GitHubUsername = login, ServerUrl = server,
    };

    /// <summary>The store's directory is named by it, so a new key is a new, empty history.</summary>
    [Test]
    public async Task A_refreshed_token_or_a_renamed_login_is_the_same_identity() {
        var first = HistoryIdentity.Of("default", Server, Signed("user-1"))!;

        await Assert.That(HistoryIdentity.Of("default", Server + "/", Signed("user-1", login: "renamed"))!.Key).IsEqualTo(first.Key);
        await Assert.That(first.Key).IsEqualTo("17314d838488cf3ef4a7cf2fbd5c62be");
    }

    [Test]
    public async Task Another_account_profile_or_server_is_another_identity() {
        string[] keys = [
            HistoryIdentity.Of("default", Server, Signed("user-1"))!.Key,
            HistoryIdentity.Of("default", Server, Signed("user-2"))!.Key,
            HistoryIdentity.Of("work", Server, Signed("user-1"))!.Key,
            HistoryIdentity.Of("default", "https://other.example", Signed("user-1", server: "https://other.example"))!.Key,
        ];

        await Assert.That(keys.Distinct().Count()).IsEqualTo(keys.Length);
    }

    [Test]
    public async Task A_token_for_another_server_names_nobody_here() =>
        await Assert.That(HistoryIdentity.Of("default", Server, Signed("user-1", server: "https://other.example"))).IsNull();

    /// <summary>Expired or not, and with no server to ask.</summary>
    [Test]
    public async Task Who_is_signed_in_is_read_from_this_machine() {
        var tokens = AuthFixtures.NewTokenStore(Config.Root);
        var server = new CapacitorServer(Server, Config.Root, Resolutions.Of(new Profile { ServerUrl = Server }));

        await Assert.That(await HistoryIdentity.CurrentAsync(server, MachineAuth.None, tokens)).IsNull();

        await tokens.SaveAsync("default", Signed("user-1"));
        await Assert.That(await HistoryIdentity.CurrentAsync(server, MachineAuth.None, tokens)).IsEqualTo(HistoryIdentity.Of("default", Server, Signed("user-1")));
    }

    /// <summary>What is sent goes as the machine whoever is signed in, so the history beside it is the machine's too.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_machine_credential_is_the_identity_whoever_is_signed_in(bool signedIn) {
        var tokens = AuthFixtures.NewTokenStore(Config.Root);
        var server = new CapacitorServer(Server, Config.Root, Resolutions.Of(new Profile { ServerUrl = Server }));
        if (signedIn) await tokens.SaveAsync("default", Signed("user-1"));

        Task<HistoryIdentity?> As(string? id, string? secret) => HistoryIdentity.CurrentAsync(server, new(id, secret, null), tokens);

        var runner = await As("client_1", "first");

        await Assert.That(runner!.Account).IsEqualTo("machine:client_1");
        await Assert.That(await As("client_1", "rotated")).IsEqualTo(runner);
        await Assert.That((await As("client_2", "first"))!.Key).IsNotEqualTo(runner.Key);

        // Nothing is sent with half a credential either.
        await Assert.That(await As("client_1", null)).IsNull();
        await Assert.That(await As(null, "first")).IsNull();
    }

    /// <summary>A server that asks for no sign-in is sent none, a machine's included.</summary>
    [Test]
    public async Task A_machine_credential_names_nobody_to_a_server_without_sign_in() {
        var server = new CapacitorServer(Server, Config.Root, Resolutions.Of(new Profile { ServerUrl = Server, AuthProvider = new(AuthProvider.None, Server) }));

        var identity = await HistoryIdentity.CurrentAsync(server, new("client_1", "secret", null), AuthFixtures.NewTokenStore(Config.Root));

        await Assert.That(identity!.Account).IsEqualTo("None");
    }

    /// <summary>A server without sign-in has one history for the profile, and only the server the stamp names is known to be
    /// one.</summary>
    [Test]
    public async Task A_server_without_sign_in_has_an_identity_of_its_own() {
        var tokens = AuthFixtures.NewTokenStore(Config.Root);

        Task<HistoryIdentity?> At(string stamped) => HistoryIdentity.CurrentAsync(
            new(Server, Config.Root, Resolutions.Of(new Profile { ServerUrl = Server, AuthProvider = new(AuthProvider.None, stamped) })), MachineAuth.None, tokens);

        await Assert.That((await At(Server))!.Account).IsEqualTo("None");
        await Assert.That(await At("https://other.example")).IsNull();
    }
}
