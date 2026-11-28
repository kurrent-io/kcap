using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The catalog an ACP factory advertises: the list the last interactive launch reported, else
/// the vendor's own list command, and nothing for a vendor that cannot apply a model.</summary>
public partial class AcpHostedAgentRuntimeFactoryTests {
    sealed class CountingModelList : ICliModelList {
        public int Parsed { get; private set; }
        public IReadOnlyList<string> Arguments => ["models"];
        public IReadOnlyList<string> FingerprintPaths => ["/home/u/.cursor/cli-config.json"];

        public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
            Parsed++;
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? null : [.. lines.Select(l => new VendorModelOption(l, l))];
        }
    }

    static readonly IReadOnlyList<(string ModelId, string Name)> SessionModels = [
        ("composer-2.5[fast=true]", "composer-2.5"),
        ("claude-opus-5[thinking=true]", "claude-opus-5"),
    ];

    AcpHostedAgentRuntimeFactory CatalogFactory(
            ReportedModelCatalog reported, FakeAcpAgent? fake = null, ICliModelList? modelList = null,
            DaemonConfig? config = null, AcpVendorDescriptor? descriptor = null) =>
        new(
            descriptor: descriptor ?? AcpVendorDescriptors.Cursor,
            config: config ?? BareConfig(),
            loggerFactory: NullLoggerFactory.Instance,
            connection: new CaptureServerConnection(),
            timeProvider: TimeProvider.System,
            connectionSource: fake is null
                ? _ => throw new InvalidOperationException("no launch in this test")
                : _ => (fake.ClientWriteStream, fake.ClientReadStream, new FakeAcpProcess()),
            reportedModels: reported,
            modelList: modelList);

    static async Task LaunchAsync(AcpHostedAgentRuntimeFactory factory, FakeAcpAgent fake, RuntimeStartContext ctx) {
        fake.SetSessionNewResult(FakeAcpAgent.BuildSessionNewResult(
            FakeAcpAgent.FixedSessionId, currentModelId: SessionModels[0].ModelId, availableModels: [.. SessionModels]));

        using var cts   = new CancellationTokenSource();
        var fakeRunTask = fake.RunAsync(cts.Token);
        var started     = await factory.StartAsync(ctx, cts.Token).WaitAsync(HangGuard);

        cts.Cancel();
        try { await fakeRunTask.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
        await started.Runtime.DisposeAsync();
        await fake.DisposeAsync();
    }

    [Test]
    public async Task An_interactive_launch_keeps_the_models_its_session_offered_for_the_catalog() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var fake      = new FakeAcpAgent();
        var factory   = CatalogFactory(reported, fake);

        await LaunchAsync(factory, fake, MakeContext("agent-1"));

        var models = await factory.ProbeModelsAsync(CancellationToken.None);
        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("composer-2.5[fast=true]", "composer-2.5"),
            new VendorModelOption("claude-opus-5[thinking=true]", "claude-opus-5"),
        ])).IsTrue();
    }

    /// <summary>The daemon's watcher re-probes when a fingerprinted file changes, which is how a
    /// launch's report reaches the advertised catalog without a restart.</summary>
    [Test]
    public async Task The_reported_list_is_a_fingerprinted_catalog_file() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));

        var paths = CatalogFactory(reported, modelList: new CountingModelList()).CatalogFingerprintPaths;

        await Assert.That(paths.SequenceEqual([reported.PathFor("cursor"), "/home/u/.cursor/cli-config.json"])).IsTrue();
    }

    [Test]
    public async Task A_review_flow_launch_keeps_no_list() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var fake      = new FakeAcpAgent();
        var factory   = CatalogFactory(reported, fake, config: new DaemonConfig());

        await LaunchAsync(factory, fake, ReviewContext());

        await Assert.That(reported.Read("cursor")).IsNull();
    }

    [Test]
    public async Task A_reported_list_is_advertised_without_running_the_list_command() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        reported.Record("cursor", [new("composer-2.5[fast=true]", "composer-2.5")]);
        var modelList = new CountingModelList();

        var models = await CatalogFactory(reported, modelList: modelList).ProbeModelsAsync(CancellationToken.None);

        await Assert.That(models!.Single().Value).IsEqualTo("composer-2.5[fast=true]");
        await Assert.That(modelList.Parsed).IsEqualTo(0);
    }

    [Test]
    [RunOn(OS.Linux | OS.MacOs)]
    public async Task Before_any_launch_the_vendors_list_command_answers() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var cli       = tmp.CreateExecutable("cursor-agent", "#!/bin/sh\n[ \"$1\" = models ] && printf 'auto\\ncomposer-2.5\\n'\n");
        var config    = new DaemonConfig { Name = "bare", Store = NewPaths(), CursorPath = cli, Binaries = BinaryProbe.FromEnvironment() };

        var models = await CatalogFactory(reported, modelList: new CountingModelList(), config: config)
            .ProbeModelsAsync(CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(models!.Select(m => m.Value).SequenceEqual(["auto", "composer-2.5"])).IsTrue();
    }

    /// <summary>A vendor whose selector cannot apply a model drops every pick at launch, so offering a
    /// list would only promise models the session will not run.</summary>
    [Test]
    public async Task A_vendor_that_cannot_apply_a_model_advertises_no_list() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        reported.Record("gemini", [new("gemini-3.1-pro-preview", "gemini-3.1-pro-preview")]);

        var factory = CatalogFactory(reported, descriptor: AcpVendorDescriptors.Gemini);

        await Assert.That(await factory.ProbeModelsAsync(CancellationToken.None)).IsNull();
        await Assert.That(factory.CatalogFingerprintPaths).IsEmpty();
    }
}
