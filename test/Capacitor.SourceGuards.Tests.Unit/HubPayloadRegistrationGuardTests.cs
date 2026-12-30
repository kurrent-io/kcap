using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace Capacitor.SourceGuards.Tests.Unit;

/// <summary>
/// The daemon serializes hub payloads with <c>CapacitorJsonContext</c> alone, so a payload type missing from it makes
/// every send throw, which best-effort sends only log at debug level.
/// </summary>
public partial class HubPayloadRegistrationGuardTests {
    [GeneratedRegex(@"_hub\.(?:Send|Invoke)Async[^;]*?\bnew (?<type>\w+)\(")]
    private static partial Regex SentPayload();

    [GeneratedRegex(@"\[JsonSerializable\(typeof\((?:\w+\.)*(?<type>\w+)\)")]
    private static partial Regex Registration();

    [Test]
    public async Task Every_payload_the_daemon_sends_is_in_its_json_context() {
        var root = RepoRoot();
        string Read(params string[] path) => File.ReadAllText(Path.Combine([root, "src", .. path]));

        var sent       = Types(SentPayload(), Read("Capacitor.Cli.Daemon", "Services", "ServerConnection.cs"));
        var registered = Types(Registration(), Read("Capacitor.Cli.Core", "Models.cs"));

        await Assert.That(sent).Contains("AgentStatusChanged");
        await Assert.That(sent.Except(registered)).IsEmpty()
            .Because("add [JsonSerializable(typeof(…))] to CapacitorJsonContext, or the daemon cannot send it");
    }

    static HashSet<string> Types(Regex pattern, string source) => [.. pattern.Matches(source).Select(m => m.Groups["type"].Value)];

    static string RepoRoot([CallerFilePath] string path = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
}
