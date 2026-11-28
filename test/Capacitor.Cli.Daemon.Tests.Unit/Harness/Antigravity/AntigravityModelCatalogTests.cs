using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

[ParallelLimiter<SubprocessLimit>]
public class AntigravityModelCatalogTests {
    [TempDir] public required TempDir Tmp { get; init; }
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    static readonly AntigravityModelList List = new(new AntigravityPaths(new UserHome("/home/u"), geminiCliHome: null));

    AntigravityHostedAgentRuntimeFactory Factory(string agyPath, AntigravityModelList? list) =>
        new(new DaemonConfig { Name = "bare", Store = Daemons.Store, AntigravityPath = agyPath, Binaries = BinaryProbe.FromEnvironment() },
            NullLoggerFactory.Instance, TimeProvider.System, modelList: list);

    [Test]
    [RunOn(OS.Linux | OS.MacOs)]
    public async Task The_catalog_is_what_agy_models_lists() {
        var agy = Tmp.CreateExecutable("agy",
            "#!/bin/sh\n[ \"$1\" = models ] && printf 'gemini-4-neon-high\\tGemini 4 Neon (High)\\nclaude-opus-5-5-high\\tClaude Opus 5.5 (High)\\n'\n");

        var models = await Factory(agy, List).ProbeModelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("gemini-4-neon-high", "Gemini 4 Neon (High)"),
            new VendorModelOption("claude-opus-5-5-high", "Claude Opus 5.5 (High)"),
        ])).IsTrue();
    }

    [Test]
    public async Task A_settings_change_re_probes_the_catalog() {
        var factory = Factory(Tmp.PathTo("agy"), List);

        await Assert.That(factory.CatalogFingerprintPaths.SequenceEqual(List.FingerprintPaths)).IsTrue();
    }

    [Test]
    public async Task Without_a_list_command_there_is_no_catalog() {
        var factory = Factory(Tmp.PathTo("agy"), list: null);

        await Assert.That(await factory.ProbeModelsAsync(CancellationToken.None)).IsNull();
        await Assert.That(factory.CatalogFingerprintPaths).IsEmpty();
    }
}
