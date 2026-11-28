using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>
/// agy keeps its sign-in in the macOS login keychain, and macOS finds that keychain under <c>HOME</c>, so
/// the private home a hosted agy runs under hides it. Linking <c>Library/Keychains</c> back in lets agy
/// sign in as it does in a terminal. The folder holds no agy config, so the isolation stands, and
/// <see cref="AntigravityReviewerHome.Delete"/> removes the link without following it.
/// </summary>
internal static class AntigravityHomeKeychain {
    /// <summary>A failure costs only the sign-in, which the launch then reports as an auth failure, so it
    /// does not stop the launch.</summary>
    internal static void Apply(string userHome, string privateHome, ILogger log) {
        var source = Path.Combine(userHome, "Library", "Keychains");

        if (!Directory.Exists(source)) return;

        try {
            var link = Path.Combine(privateHome, "Library", "Keychains");
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            Directory.CreateSymbolicLink(link, source);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            log.LogWarning(ex, "Antigravity: could not link the login keychain into {Home}; agy's own sign-in is unavailable to this launch", privateHome);
        }
    }
}
