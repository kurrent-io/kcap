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
}
