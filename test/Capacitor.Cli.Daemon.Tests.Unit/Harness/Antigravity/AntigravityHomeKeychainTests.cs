using Capacitor.Cli.Daemon.Harness.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

/// <summary>
/// macOS finds the login keychain under <c>HOME</c>, so a hosted agy's private home hides the sign-in agy
/// keeps there. The launch links <c>Library/Keychains</c> back in. The link itself works on Linux too;
/// Windows needs a privilege to create one.
/// </summary>
public class AntigravityHomeKeychainTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    [RunOn(OS.Linux | OS.MacOs)]
    public async Task The_private_home_sees_the_user_keychains() {
        var keychains = Tmp.CreateDir("user", "Library", "Keychains");
        keychains.CreateFile("login.keychain-db", "kc");
        var home = Tmp.CreateDir("home");

        AntigravityHomeKeychain.Apply(Tmp.PathTo("user"), home, NullLogger.Instance);

        var link = Path.Combine(home, "Library", "Keychains");
        await Assert.That(new DirectoryInfo(link).LinkTarget).IsEqualTo(keychains.Path);
        await Assert.That(File.ReadAllText(Path.Combine(link, "login.keychain-db"))).IsEqualTo("kc");
    }

    /// <summary>A link to nothing would only turn agy's "not signed in" into a broken-path error.</summary>
    [Test]
    public async Task A_user_without_keychains_gets_no_link() {
        Tmp.CreateDir("user");
        var home = Tmp.CreateDir("home");

        AntigravityHomeKeychain.Apply(Tmp.PathTo("user"), home, NullLogger.Instance);

        await Assert.That(Path.Exists(Path.Combine(home, "Library"))).IsFalse();
    }

    /// <summary>The home is deleted after every launch and by the stale sweep. Following the link there would
    /// delete the user's keychains, so the deletion must remove the link and nothing behind it.</summary>
    [Test]
    [RunOn(OS.Linux | OS.MacOs)]
    public async Task Deleting_the_home_leaves_the_user_keychains_in_place() {
        var keychain = Tmp.CreateFile(["user", "Library", "Keychains", "login.keychain-db"], "kc");
        var stateDir = Tmp.CreateDir("state");
        var home     = AntigravityReviewerHome.Create(stateDir, "epoch", "agent", [], grantInjectedMcpTools: false);

        AntigravityHomeKeychain.Apply(Tmp.PathTo("user"), home, NullLogger.Instance);
        AntigravityReviewerHome.Delete(home, stateDir);

        await Assert.That(Directory.Exists(home)).IsFalse();
        await Assert.That(File.ReadAllText(keychain)).IsEqualTo("kc");
    }
}
