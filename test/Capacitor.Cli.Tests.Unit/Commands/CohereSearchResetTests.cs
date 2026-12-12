using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Setup.Intelligence;
using Capacitor.Cli.LocalEdition;
using Capacitor.Cli.Tests.Unit.LocalEdition.Fakes;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Tests.Unit.Commands;

// The local edition's unit and modes have no Windows counterpart in these fakes.
[ExcludeOn(OS.Windows)]
public class CohereSearchResetTests {
    const string Version = "1.2.3";

    [TempDir] public required TempDir Tmp { get; init; }

    readonly List<string> _log = [];
    readonly RecordingProgress<LocalInstallEvent> _events = new();

    UserHome Home => field ??= NewHome();

    UserHome NewHome() {
        Tmp.CreateDir("home");
        return new(Tmp.GetResolvedPath("home"));
    }

    LocalRoot Root => field ??= LocalRoot.Resolve(null, Home);

    FakeLocalServerService Service => field ??= new(_log, Home);

    FakeLocalServer Server => field ??= new(_log, Root);

    [Before(Test)]
    public void WriteConfig() =>
        Tmp.CreateFile("cfg/config.json", """{"version":2,"active_profile":"default","profiles":{"default":{}}}""");

    LocalInstaller Installer(FakeBundle bundle, FakeOllama ollama) =>
        new(Root, new ConfigRoot(Tmp.PathTo("cfg"), ManagedSource.None), Home, Service, bundle.Client(), new HttpClient(Server),
            bundle.Key, new LocalPlatform(true, false, false, Architecture.Arm64), TimeProvider.System, _ => []) {
            Version     = Version,
            SocketLimit = int.MaxValue,
            Ollama      = ollama.Client(),
        };

    /// <summary>Installs with search by meaning through Cohere, then moves search off it.</summary>
    async Task<CohereSearchResetOutcome> ResetFromCohere(FakeBundle bundle, bool manifestLost = false) {
        using var ollama = new FakeOllama();
        await Installer(bundle, ollama).InstallAsync(new(true, true, new LocalEmbeddingAnswer.Cohere()), _events, CancellationToken.None);
        bundle.ManifestMissing = manifestLost;

        return await new CohereSearchReset(new FakeLocalInstallerFactory(() => Installer(bundle, ollama)), Root).RunAsync(_events, CancellationToken.None);
    }

    string? ServedProvider() =>
        Service.Installed!.Environment.SingleOrDefault(e => e.Key == "Embedding__Provider").Value;

    public enum Recorded { Nothing, Cohere, Builtin }

    /// <summary>Only an answer that leaves Cohere, over search that embeds through it, touches search.</summary>
    [Test]
    [Arguments(Recorded.Cohere,  IntelligenceModes.None,       null,     true)]
    [Arguments(Recorded.Cohere,  IntelligenceModes.LocalAgent, null,     true)]
    [Arguments(Recorded.Cohere,  IntelligenceModes.Provider,   "openai", true)]
    [Arguments(Recorded.Cohere,  IntelligenceModes.Provider,   "cohere", false)]
    [Arguments(Recorded.Builtin, IntelligenceModes.None,       null,     false)]
    [Arguments(Recorded.Nothing, IntelligenceModes.None,       null,     false)]
    public async Task Search_is_reset_only_when_it_uses_cohere_and_intelligence_leaves_cohere(Recorded recorded, string mode, string? vendor, bool needed) {
        LocalEmbeddingSetting? setting = recorded switch {
            Recorded.Cohere  => LocalEmbeddingSetting.Cohere,
            Recorded.Builtin => LocalEmbeddingSetting.Builtin(new string('a', 64)),
            _                => null,
        };
        var applied = new IntelligenceSetupResponse(mode, mode == IntelligenceModes.LocalAgent ? "claude" : null, vendor, false, 200, []);

        await Assert.That(CohereSearchReset.IsNeeded(setting, applied)).IsEqualTo(needed);
    }

    [Test]
    public async Task Moving_off_cohere_serves_the_builtin_model() {
        using var bundle = new FakeBundle(Tmp.PathTo("models.tar.gz"), Version) {
            ModelFiles = new Dictionary<string, byte[]> { ["model.onnx"] = RandomNumberGenerator.GetBytes(2_000) },
        };

        var outcome = await ResetFromCohere(bundle);

        await Assert.That(outcome).IsEqualTo(new CohereSearchResetOutcome.Builtin());
        await Assert.That(LocalEmbeddingFile.Read(Root)).IsEqualTo(LocalEmbeddingSetting.Builtin(bundle.ModelSet));
        await Assert.That(ServedProvider()).IsEqualTo("builtin");
    }

    /// <summary>A version that offers no built-in model falls back to keyword search rather than keep Cohere.</summary>
    [Test]
    public async Task Without_a_builtin_model_search_falls_back_to_keyword() {
        using var bundle = new FakeBundle(Tmp.PathTo("bundle.tar.gz"), Version);

        var outcome = await ResetFromCohere(bundle);

        await Assert.That(outcome).IsEqualTo(new CohereSearchResetOutcome.Keyword());
        await Assert.That(LocalEmbeddingFile.Read(Root)).IsEqualTo(LocalEmbeddingSetting.Declined);
        await Assert.That(ServedProvider()).IsNull();
    }

    /// <summary>A manifest that cannot be read says nothing about the built-in model, so search keeps Cohere and the
    /// reset fails instead of dropping to keyword search for good</summary>
    [Test]
    public async Task A_manifest_that_cannot_be_read_fails_the_reset_and_keeps_cohere() {
        using var bundle = new FakeBundle(Tmp.PathTo("bundle.tar.gz"), Version);

        var outcome = await ResetFromCohere(bundle, manifestLost: true);

        await Assert.That(outcome).IsTypeOf<CohereSearchResetOutcome.Failed>();
        await Assert.That(((CohereSearchResetOutcome.Failed)outcome).Kind).IsEqualTo(SearchResetFailure.LookupFailed);
        await Assert.That(LocalEmbeddingFile.Read(Root)).IsEqualTo(LocalEmbeddingSetting.Cohere);
        await Assert.That(ServedProvider()).IsEqualTo("cohere");
    }

    /// <summary>A failure after the new setting is recorded must not claim search still uses Cohere: the setting moved,
    /// and only setup's later steps did not finish, so it is left pending for the next setup or Search save to finish</summary>
    [Test]
    public async Task A_failure_after_the_setting_moved_says_setup_did_not_finish() {
        using var bundle = new FakeBundle(Tmp.PathTo("bundle.tar.gz"), Version);
        using var ollama = new FakeOllama();
        await Installer(bundle, ollama).InstallAsync(new(true, true, new LocalEmbeddingAnswer.Cohere()), _events, CancellationToken.None);
        Server.WhileAllowed = FakeAuthConfig.Forbidden;

        var outcome = await new CohereSearchReset(new FakeLocalInstallerFactory(() => Installer(bundle, ollama)), Root).RunAsync(_events, CancellationToken.None);

        await Assert.That(LocalEmbeddingFile.Read(Root)).IsEqualTo(LocalEmbeddingSetting.Declined with { Pending = true });
        await Assert.That(outcome).IsTypeOf<CohereSearchResetOutcome.Failed>();
        await Assert.That(((CohereSearchResetOutcome.Failed)outcome).Kind).IsEqualTo(SearchResetFailure.Unfinished);
    }
}
