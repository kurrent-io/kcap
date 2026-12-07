using System.Text.RegularExpressions;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Core.Harness.Antigravity;

/// <summary>
/// The language server the Antigravity desktop app ships inside its bundle, which a hosted agent can
/// run when no <c>agy</c> CLI is installed. It is an engine driven over RPC, not a CLI.
/// </summary>
public sealed partial record AntigravityAppEngine(string BinaryPath, string AppVersion) {
    public const string UnknownVersion = "unknown";

    static readonly string Bundle = Path.Combine("Antigravity.app", "Contents");

    static readonly BinaryProbe Launchable = BinaryProbe.Searching(null);

    /// <summary>The bundled engine, or null: off macOS, with no app, or with no launchable binary in it.</summary>
    public static AntigravityAppEngine? Find(DesktopAppProbe apps, bool? macHost = null) {
        if (!(macHost ?? OperatingSystem.IsMacOS())) return null;

        foreach (var app in apps.Directories(Bundle)) {
            var binary = Launchable.Resolve(Path.Combine(app, "Resources", "bin", "language_server"));
            if (binary is not null) return new(binary, ReadVersion(Path.Combine(app, "Info.plist")));
        }

        return null;
    }

    static string ReadVersion(string plist) {
        try {
            var match = VersionKey().Match(File.ReadAllText(plist));

            return match.Success ? match.Groups[1].Value.Trim() : UnknownVersion;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return UnknownVersion;
        }
    }

    [GeneratedRegex(@"<key>CFBundleShortVersionString</key>\s*<string>([^<]+)</string>")]
    private static partial Regex VersionKey();
}
