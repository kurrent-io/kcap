using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The catalog an ACP factory advertises: the vendor's own list command when it has one, else
/// the list its last fresh interactive launch reported, and nothing for a vendor that cannot apply a model.</summary>
public partial class AcpHostedAgentRuntimeFactoryTests {
    sealed class LineModelList : ICliModelList {
        public IReadOnlyList<string> ArgumentsFor(string cliPath) => ["models"];
        public IReadOnlyList<string> FingerprintPaths => ["/home/u/.cursor/cli-config.json"];

        public IReadOnlyList<VendorModelOption>? Parse(string stdout) {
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
            DaemonConfig? config = null, AcpVendorDescriptor? descriptor = null, IVendorModelProbe? modelProbe = null) =>
        new(
            descriptor: descriptor ?? AcpVendorDescriptors.Copilot,
            config: config ?? BareConfig(),
            loggerFactory: NullLoggerFactory.Instance,
            connection: new CaptureServerConnection(),
            timeProvider: TimeProvider.System,
            connectionSource: fake is null
                ? _ => throw new InvalidOperationException("no launch in this test")
                : _ => (fake.ClientWriteStream, fake.ClientReadStream, new FakeAcpProcess()),
            reportedModels: reported,
            modelList: modelList,
            modelProbe: modelProbe);

    sealed class StubModelProbe(IReadOnlyList<VendorModelOption>? answer) : IVendorModelProbe {
        public List<string> Asked { get; } = [];
        public IReadOnlyList<string> FingerprintPaths => ["/home/u/.vibe/config.toml"];

        public Task<IReadOnlyList<VendorModelOption>?> ProbeAsync(string cliPath, CancellationToken ct) {
            Asked.Add(cliPath);
            return Task.FromResult(answer);
        }
    }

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

    static RuntimeStartContext CopilotContext() => MakeContext("agent-1") with { Vendor = "copilot" };

    [Test]
    public async Task An_interactive_launch_keeps_the_models_its_session_offered_for_the_catalog() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var fake      = new FakeAcpAgent();
        var factory   = CatalogFactory(reported, fake, config: new DaemonConfig { CopilotPath = "copilot" });

        await LaunchAsync(factory, fake, CopilotContext());

        var models = await factory.ProbeModelsAsync(CancellationToken.None);
        await Assert.That(models!.SequenceEqual([
            new VendorModelOption("composer-2.5[fast=true]", "composer-2.5"),
            new VendorModelOption("claude-opus-5[thinking=true]", "claude-opus-5"),
        ])).IsTrue();
    }

    /// <summary>The daemon's watcher re-probes when a fingerprinted file changes, which is how a
    /// launch's report reaches the advertised catalog without a restart.</summary>
    [Test]
    public async Task Without_a_list_command_the_reported_list_is_the_fingerprinted_catalog_file() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));

        var paths = CatalogFactory(reported).CatalogFingerprintPaths;

        await Assert.That(paths.SequenceEqual([reported.PathFor("copilot")])).IsTrue();
    }

    [Test]
    public async Task A_review_flow_launch_keeps_no_list() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var fake      = new FakeAcpAgent();
        var factory   = CatalogFactory(reported, fake, config: new DaemonConfig(), descriptor: AcpVendorDescriptors.Cursor);

        await LaunchAsync(factory, fake, ReviewContext());

        await Assert.That(reported.Read("cursor")).IsNull();
    }

    [Test]
    public async Task A_restart_resume_keeps_no_list() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var fake      = new FakeAcpAgent();
        var factory   = CatalogFactory(reported, fake, config: new DaemonConfig { CursorPath = "cursor-agent" }, descriptor: AcpVendorDescriptors.Cursor);

        await LaunchAsync(factory, fake, MakeContext("agent-1") with { ResumeSessionId = "vendor-session-1", Prompt = "the nudge" });

        await Assert.That(fake.ReceivedCalls.Select(c => c.Method)).Contains("session/load");
        await Assert.That(reported.Read("cursor")).IsNull();
    }

    /// <summary>One source per vendor: a session's ids would replace the command's for the same models,
    /// and a pick made from one list would read as withdrawn from the other.</summary>
    [Test]
    public async Task A_vendor_with_a_list_command_keeps_no_launch_report() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var fake      = new FakeAcpAgent();
        var factory   = CatalogFactory(reported, fake, new LineModelList(),
            new DaemonConfig { CursorPath = "cursor-agent" }, AcpVendorDescriptors.Cursor);

        await LaunchAsync(factory, fake, MakeContext("agent-1"));

        await Assert.That(reported.Read("cursor")).IsNull();
        await Assert.That(factory.CatalogFingerprintPaths.SequenceEqual(["/home/u/.cursor/cli-config.json"])).IsTrue();
    }

    [Test]
    [RunOn(OS.Linux | OS.MacOs)]
    public async Task A_vendor_with_a_list_command_is_listed_by_it() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        reported.Record("cursor", [new("composer-2.5[fast=true]", "composer-2.5")]);
        var cli       = tmp.CreateExecutable("cursor-agent", "#!/bin/sh\n[ \"$1\" = models ] && printf 'auto\\ncomposer-2.5\\n'\n");
        var config    = new DaemonConfig { Name = "bare", Store = NewPaths(), CursorPath = cli, Binaries = BinaryProbe.FromEnvironment() };

        var models = await CatalogFactory(reported, modelList: new LineModelList(), config: config, descriptor: AcpVendorDescriptors.Cursor)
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

    [Test]
    public async Task A_vendor_with_a_model_probe_is_listed_by_it_and_watched_through_its_files() {
        using var tmp = new TempDir();
        var cli    = tmp.CreateExecutable(OperatingSystem.IsWindows() ? "vibe-acp.cmd" : "vibe-acp", "#!/bin/sh\n");
        var config = new DaemonConfig { Name = "bare", Store = NewPaths(), MistralVibePath = cli, Binaries = BinaryProbe.FromEnvironment() };
        var probe  = new StubModelProbe([new("mistral-medium-3.5", "Mistral Medium 3.5")]);

        var factory = CatalogFactory(new ReportedModelCatalog(tmp.PathTo("reported")), config: config,
            descriptor: AcpVendorDescriptors.MistralVibe, modelProbe: probe);
        var models = await factory.ProbeModelsAsync(CancellationToken.None);

        await Assert.That(models!.Select(m => m.Value).SequenceEqual(["mistral-medium-3.5"])).IsTrue();
        await Assert.That(probe.Asked.SequenceEqual([config.Binaries.Resolve(cli)!])).IsTrue();
        await Assert.That(factory.CatalogFingerprintPaths.SequenceEqual(["/home/u/.vibe/config.toml"])).IsTrue();
    }

    [Test]
    public async Task A_model_probe_is_not_asked_when_the_cli_does_not_resolve() {
        using var tmp = new TempDir();
        var config = new DaemonConfig { Name = "bare", Store = NewPaths(), MistralVibePath = tmp.PathTo("missing", "vibe-acp"),
                                       Binaries = BinaryProbe.FromEnvironment() };
        var probe  = new StubModelProbe([new("mistral-medium-3.5", "Mistral Medium 3.5")]);

        var models = await CatalogFactory(new ReportedModelCatalog(tmp.PathTo("reported")), config: config,
            descriptor: AcpVendorDescriptors.MistralVibe, modelProbe: probe).ProbeModelsAsync(CancellationToken.None);

        await Assert.That(models).IsNull();
        await Assert.That(probe.Asked).IsEmpty();
    }

    /// <summary>A Vibe session's list depends on its repository's own config, so a launch's report would
    /// replace the machine-wide list with one repository's.</summary>
    [Test]
    public async Task A_vendor_with_a_model_probe_keeps_no_launch_report() {
        using var tmp = new TempDir();
        var reported  = new ReportedModelCatalog(tmp.PathTo("reported"));
        var fake      = new FakeAcpAgent();
        var factory   = CatalogFactory(reported, fake, config: new DaemonConfig { Home = new UserHome("/home/kcap-test") }, descriptor: AcpVendorDescriptors.MistralVibe,
            modelProbe: new StubModelProbe(null));

        await LaunchAsync(factory, fake, MakeContext("agent-1") with { Vendor = "mistral-vibe" });

        await Assert.That(reported.Read("mistral-vibe")).IsNull();
    }
}
