using System.Runtime.Versioning;
using Capacitor.Cli.Core.Harness.Kiro;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Kiro;

public class KiroKasSessionsTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    [ExcludeOn(OS.Windows), UnsupportedOSPlatform("windows")]
    public async Task An_unreadable_workspace_costs_none_of_the_others() {
        var id       = Guid.Parse("0f8b6c1e-6a1d-4c5e-9a43-3c2f1d0e9b7a");
        var readable = Tmp.CreateDir($"aaaa/sess_{id:D}");
        var locked   = Tmp.CreateDir("bbbb");
        Tmp.CreateDir($"bbbb/sess_{Guid.NewGuid():D}");
        File.SetUnixFileMode(locked, UnixFileMode.None);

        try {
            await Assert.That(KiroKasSessions.Enumerate(Tmp.Path).ToList()).IsEquivalentTo([(id, readable.Path)]);
        } finally {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>A link would send whatever it names as a session's log.</summary>
    [Test]
    [ExcludeOn(OS.Windows), UnsupportedOSPlatform("windows")]
    public async Task A_linked_session_or_log_is_not_a_session() {
        var root    = Tmp.CreateDir("sessions");
        var outside = Tmp.CreateDir("outside");
        var linked  = Guid.Parse("1d2c3b4a-5e6f-4a7b-8c9d-0e1f2a3b4c5d");
        var foreign = Tmp.CreateDir($"outside/sess_{linked:D}");
        Directory.CreateSymbolicLink(Path.Combine(root, "ws-link"), outside);
        Directory.CreateSymbolicLink(Tmp.CreateDir("sessions/ws").PathTo($"sess_{linked:D}"), foreign);

        var real = Tmp.CreateDir("sessions/ws2/sess_2e3d4c5b-6a7f-4b8c-9d0e-1f2a3b4c5d6e");
        File.CreateSymbolicLink(KiroKasSessions.MessagesPath(real), Tmp.CreateFile("secret.jsonl", "{}"));

        await Assert.That(KiroKasSessions.Find(root, linked)).IsNull();
        await Assert.That(KiroKasSessions.Enumerate(root).Select(s => s.Id)).IsEquivalentTo([Guid.Parse("2e3d4c5b-6a7f-4b8c-9d0e-1f2a3b4c5d6e")]);
        await Assert.That(KiroKasSessions.Messages(real)).IsNull();
    }
}
