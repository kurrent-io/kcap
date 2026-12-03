using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Harness.Muse;
using Capacitor.Cli.Daemon.Harness.Pi;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services.ContextLog;

/// Each vendor's advertised context claims come from its own runtime factory, with the reserved server claimed only
/// while the context server can be served.
public class HostedVendorCapabilityMatrixTests {
    [TempHome] public required TempHome Home { get; init; }

    static DaemonConfig Config => new() { ClaudePath = "claude", CodexPath = "codex", CapacitorPath = "kcap" };

    Dictionary<string, IHostedAgentRuntimeFactory> Factories() {
        var harnesses     = TestHarnesses.Under(Home);
        var codexLauncher = new CodexLauncher(Config, harnesses, NullLogger<CodexLauncher>.Instance);
        IHostedAgentRuntimeFactory[] factories = [
            new PtyHostedAgentRuntimeFactory(new ClaudeLauncher(Config, harnesses, NullLogger<ClaudeLauncher>.Instance) { ReadHelp = static _ => null },
                new SpyPtyProcessFactory(), NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home),
            new CodexHostedAgentRuntimeFactory(codexLauncher,
                new PtyHostedAgentRuntimeFactory(codexLauncher, new SpyPtyProcessFactory(),
                    NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home),
                Config, NullLoggerFactory.Instance, TimeProvider.System),
            .. new[] {
                AcpVendorDescriptors.Cursor, AcpVendorDescriptors.Kiro, AcpVendorDescriptors.OpenCode, AcpVendorDescriptors.Grok,
                AcpVendorDescriptors.Gemini, AcpVendorDescriptors.MistralVibe, AcpVendorDescriptors.Copilot,
            }.Select(d => new AcpHostedAgentRuntimeFactory(
                d, new DaemonConfig(), NullLoggerFactory.Instance, new CaptureServerConnection(), TimeProvider.System)),
            new MuseHostedAgentRuntimeFactory(new DaemonConfig(), NullLoggerFactory.Instance, TimeProvider.System,
                new CaptureServerConnection(), new MusePaths(Home, null, null)),
            new PiRpcHostedAgentRuntimeFactory(new DaemonConfig(), NullLoggerFactory.Instance, TimeProvider.System),
            new AntigravityHostedAgentRuntimeFactory(new DaemonConfig(), NullLoggerFactory.Instance, TimeProvider.System),
        ];

        return factories.ToDictionary(f => f.Vendor, StringComparer.Ordinal);
    }

    static readonly Dictionary<string, string?> NoVersions = new(StringComparer.Ordinal);

    string[] Claims(string vendor, bool contextServerReady = true, IReadOnlyDictionary<string, string?>? versions = null) =>
        HostedVendorCapabilityMatrix.Build(Factories(), versions ?? NoVersions, contextServerReady)?.GetValueOrDefault(vendor) ?? [];

    const string Reserved = HostedVendorCapabilities.ReservedServer;
    const string Attest   = HostedVendorCapabilities.TurnAttest;

    public static IEnumerable<Func<(string Vendor, string[] Claims)>> Rows() => [
        () => ("claude", [Reserved, HostedVendorCapabilities.AskReadOnly]),
        () => ("codex", [Reserved, HostedVendorCapabilities.AskReadOnly]),
        () => ("kiro", [Reserved, Attest]),
        () => ("grok", [Reserved, Attest]),
        () => ("cursor", [Attest]),
        () => ("opencode", [Attest]),
        () => ("gemini", [Attest]),
        () => ("pi", [Attest]),
        () => ("antigravity", []),
    ];

    [Test, MethodDataSource(nameof(Rows))]
    public async Task A_vendor_claims_what_its_runtime_serves(string vendor, string[] claims) =>
        await Assert.That(Claims(vendor)).IsEquivalentTo(claims);

    [Test]
    public async Task Copilot_and_Muse_never_claim_the_reserved_server() {
        await Assert.That(Claims("copilot")).IsEquivalentTo([Attest]);
        await Assert.That(Claims("muse")).IsEquivalentTo([Attest]);
    }

    [Test]
    public async Task An_untested_codex_claims_no_inject() {
        var codex = Claims("codex", versions: new Dictionary<string, string?>(StringComparer.Ordinal) { ["codex"] = "0.1.0" });

        await Assert.That(codex).DoesNotContain(HostedVendorCapabilities.SeedInject);
        await Assert.That(codex).Contains(Reserved);
    }

    [Test]
    public async Task No_context_server_means_no_reserved_claim_anywhere() {
        var matrix = HostedVendorCapabilityMatrix.Build(Factories(), NoVersions, contextServerReady: false)!;

        await Assert.That(matrix.Values.SelectMany(c => c)).DoesNotContain(Reserved);
        await Assert.That(matrix["claude"]).IsEquivalentTo([HostedVendorCapabilities.AskReadOnly]);
    }

    [Test]
    public async Task Mistral_vibe_attests_turns() =>
        await Assert.That(Claims("mistral-vibe")).Contains(Attest);

    [Test]
    public async Task No_claims_anywhere_advertises_null() {
        var only = Factories().Where(f => f.Key == "antigravity").ToDictionary(StringComparer.Ordinal);

        await Assert.That(HostedVendorCapabilityMatrix.Build(only, NoVersions, contextServerReady: true)).IsNull();
    }
}
