using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Antigravity;

/// <summary>Which engine inside the Antigravity app's bundle is launched. The layout is the macOS
/// bundle's, whose binary carries no extension, so Windows cannot launch it and skips.</summary>
public class AntigravityAppEngineTests {
    [TempDir] public required TempDir Apps { get; init; }

    DesktopAppProbe Probe => DesktopAppProbe.Searching(Apps.Path);

    static readonly string Bundle = Path.Combine("Antigravity.app", "Contents");

    string StageEngine() => Apps.CreateExecutable(Path.Combine(Bundle, "Resources", "bin", "language_server"), "#!/bin/sh\n");

    void StagePlist(string xml) => Apps.CreateFile(Path.Combine(Bundle, "Info.plist"), xml);

    [Before(Test)]
    public void NotOnWindows() => Skip.When(OperatingSystem.IsWindows(), "macOS bundle layout");

    [Test]
    public async Task Finds_the_engine_inside_Antigravity_app() {
        var binary = StageEngine();
        StagePlist("""
            <plist><dict>
              <key>CFBundleShortVersionString</key>
              <string>2.35.1</string>
            </dict></plist>
            """);

        var engine = AntigravityAppEngine.Find(Probe, macHost: true);

        await Assert.That(engine).IsNotNull();
        await Assert.That(engine!.BinaryPath).IsEqualTo(binary);
        await Assert.That(engine.BinaryPath).EndsWith(Path.Combine("bin", "language_server"));
        await Assert.That(engine.AppVersion).IsEqualTo("2.35.1");
    }

    [Test]
    public async Task Returns_null_without_the_binary() {
        StagePlist("<key>CFBundleShortVersionString</key><string>2.35.1</string>");

        await Assert.That(AntigravityAppEngine.Find(Probe, macHost: true)).IsNull();
    }

    [Test]
    public async Task Returns_null_off_macOS() {
        StageEngine();

        await Assert.That(AntigravityAppEngine.Find(Probe, macHost: false)).IsNull();
    }

    [Test]
    public async Task Unknown_version_when_plist_unreadable() {
        StageEngine();

        var missing = AntigravityAppEngine.Find(Probe, macHost: true);
        await Assert.That(missing!.AppVersion).IsEqualTo("unknown");

        StagePlist("not a plist");
        await Assert.That(AntigravityAppEngine.Find(Probe, macHost: true)!.AppVersion).IsEqualTo("unknown");
    }
}
