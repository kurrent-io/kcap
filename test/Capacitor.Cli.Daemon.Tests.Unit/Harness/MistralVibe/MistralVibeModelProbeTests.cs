using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.MistralVibe;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.MistralVibe;

public class MistralVibeModelProbeTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    [TempDir] public required TempDir Tmp { get; init; }

    sealed class FakeAcpProcess : IAcpProcess {
        public bool Terminated { get; private set; }
        public int  Pid        => 4242;
        public bool HasExited  => Terminated;
        public int? ExitCode   => Terminated ? 0 : null;
        public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;
        public Task TerminateAsync(TimeSpan? timeout = null) { Terminated = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Every spawn the probe makes, each a fresh agent answering with <see cref="SessionNew"/>.</summary>
    sealed class Spawner : IAsyncDisposable {
        readonly List<(FakeAcpAgent Agent, Task Run)> _agents = [];
        readonly CancellationTokenSource _cts = new();

        public JsonElement SessionNew { get; set; } = VibeSessionNew(("mistral-medium-3.5", "Mistral Medium 3.5"));
        public Action<FakeAcpAgent>? Arrange { get; set; }
        public List<FakeAcpProcess> Processes { get; } = [];
        public List<string> WorkingDirectories { get; } = [];
        public int Count => Processes.Count;

        public (Stream, Stream, IAcpProcess) Start(string cliPath, string workingDirectory) {
            var agent = new FakeAcpAgent();
            agent.SetSessionNewResult(SessionNew);
            Arrange?.Invoke(agent);
            _agents.Add((agent, agent.RunAsync(_cts.Token)));

            var process = new FakeAcpProcess();
            Processes.Add(process);
            WorkingDirectories.Add(workingDirectory);
            return (agent.ClientWriteStream, agent.ClientReadStream, process);
        }

        public IReadOnlyList<(string Method, JsonElement? Params)> Calls(int spawn) => _agents[spawn].Agent.ReceivedCalls;

        public async ValueTask DisposeAsync() {
            await _cts.CancelAsync();
            foreach (var (agent, run) in _agents) {
                try { await run.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
                await agent.DisposeAsync();
            }
            _cts.Dispose();
        }
    }

    /// <summary>The shape <c>vibe-acp</c> 3.0.1 answers <c>session/new</c> with: the model is a
    /// <c>configOptions</c> select whose values are aliases.</summary>
    static JsonElement VibeSessionNew(params (string Alias, string DisplayName)[] models) {
        var options = string.Join(",", models.Select(m =>
            $$"""{"value":"{{m.Alias}}","name":"{{m.DisplayName}}","description":"{{m.Alias}}-name"}"""));
        return JsonElement.Parse($$"""
            {"sessionId":"{{FakeAcpAgent.FixedSessionId}}",
             "configOptions":[
               {"id":"mode","name":"Session Mode","category":"mode","type":"select","currentValue":"ask",
                "options":[{"value":"ask","name":"Ask"}]},
               {"id":"model","name":"Model","category":"model","type":"select","currentValue":"{{models[0].Alias}}",
                "options":[{{options}}]}]}
            """);
    }

    MistralVibePaths Paths() => new(new UserHome(Tmp.CreateDir("home")), vibeHome: null);

    MistralVibeModelProbe Probe(Spawner spawner, TimeProvider? time = null, Action? refresh = null) =>
        new(Paths(), Tmp.PathTo("probe"), time ?? TimeProvider.System, NullLogger.Instance, spawner.Start, refresh);

    string Cli() => Tmp.CreateFile("bin/vibe-acp", "");

    [Test]
    public async Task The_list_is_the_model_option_vibe_offers_a_new_session_keyed_by_alias() {
        await using var spawner = new Spawner();
        var cwd = Tmp.PathTo("cwd");

        var models = await MistralVibeModelProbe.RunAsync(() => spawner.Start("vibe-acp", cwd), cwd,
            HangGuard, TimeProvider.System, NullLogger.Instance, CancellationToken.None);

        await Assert.That(models!.Select(m => (m.ModelId, m.Name)).SequenceEqual([("mistral-medium-3.5", "Mistral Medium 3.5")])).IsTrue();
        await Assert.That(spawner.Processes[0].Terminated).IsTrue();
    }

    /// <summary>The session's directory decides which project config Vibe reads, and the kcap MCP servers
    /// a launch adds would only slow the probe down.</summary>
    [Test]
    public async Task The_session_starts_in_the_probe_directory_with_no_added_servers() {
        await using var spawner = new Spawner();
        var cwd = Tmp.PathTo("cwd");

        await MistralVibeModelProbe.RunAsync(() => spawner.Start("vibe-acp", cwd), cwd,
            HangGuard, TimeProvider.System, NullLogger.Instance, CancellationToken.None);

        var sessionNew = spawner.Calls(0).Single(c => c.Method == "session/new").Params!.Value;
        await Assert.That(sessionNew.GetProperty("cwd").GetString()).IsEqualTo(cwd);
        await Assert.That(sessionNew.GetProperty("mcpServers").GetArrayLength()).IsEqualTo(0);
        await Assert.That(Directory.Exists(cwd)).IsTrue();
    }

    [Test]
    public async Task A_refused_handshake_answers_null() {
        await using var spawner = new Spawner { Arrange = a => a.FailNextInitialize(-32000, "Authentication required") };
        var cwd = Tmp.PathTo("cwd");

        var models = await MistralVibeModelProbe.RunAsync(() => spawner.Start("vibe-acp", cwd), cwd,
            HangGuard, TimeProvider.System, NullLogger.Instance, CancellationToken.None);

        await Assert.That(models).IsNull();
        await Assert.That(spawner.Processes[0].Terminated).IsTrue();
    }

    [Test]
    public async Task A_session_that_never_answers_is_killed_at_the_deadline() {
        var gate = new TaskCompletionSource();
        await using var spawner = new Spawner { Arrange = a => a.HoldSessionNewResponse = gate };
        var cwd = Tmp.PathTo("cwd");

        var models = await MistralVibeModelProbe.RunAsync(() => spawner.Start("vibe-acp", cwd), cwd,
            TimeSpan.FromMilliseconds(200), TimeProvider.System, NullLogger.Instance, CancellationToken.None).WaitAsync(HangGuard);

        await Assert.That(models).IsNull();
        await Assert.That(spawner.Processes[0].Terminated).IsTrue();
        gate.SetResult();
    }

    /// <summary>The daemon's startup awaits the catalog probe, and a real one takes over ten seconds.</summary>
    [Test]
    public async Task With_nothing_stored_the_first_call_answers_at_once_and_the_probe_asks_for_a_refresh() {
        await using var spawner = new Spawner();
        var refreshed = 0;
        var probe     = Probe(spawner, refresh: () => Interlocked.Increment(ref refreshed));
        var cli       = Cli();

        var first = await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);
        var second = await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);

        await Assert.That(first).IsNull();
        await Assert.That(refreshed).IsEqualTo(1);
        await Assert.That(second!.SequenceEqual([new VendorModelOption("mistral-medium-3.5", "Mistral Medium 3.5")])).IsTrue();
        await Assert.That(spawner.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_stored_list_whose_inputs_are_unchanged_spawns_nothing_after_a_restart() {
        await using var spawner = new Spawner();
        var cli = Cli();
        var before = Probe(spawner);
        await before.ProbeAsync(cli, CancellationToken.None);
        await before.Background.WaitAsync(HangGuard);

        var restarted = Probe(spawner);
        var models    = await restarted.ProbeAsync(cli, CancellationToken.None);
        await restarted.Background.WaitAsync(HangGuard);

        await Assert.That(models).IsNotNull();
        await Assert.That(spawner.Count).IsEqualTo(1);
    }

    /// <summary>A failed or slow probe never withdraws a working list: the previous one is advertised
    /// until the new answer is stored.</summary>
    [Test]
    public async Task An_edited_config_answers_the_previous_list_and_probes_again() {
        await using var spawner = new Spawner();
        var probe = Probe(spawner);
        var cli   = Cli();
        await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);

        spawner.SessionNew = VibeSessionNew(("mistral-medium-3.5", "Mistral Medium 3.5"), ("devstral-2", "Devstral 2"));
        Tmp.CreateFile("home/.vibe/config.toml", "[[models]]\nname = \"devstral-2-latest\"\nalias = \"devstral-2\"\n");

        var stale = await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);
        var fresh = await probe.ProbeAsync(cli, CancellationToken.None);

        await Assert.That(stale!.Select(m => m.Value).SequenceEqual(["mistral-medium-3.5"])).IsTrue();
        await Assert.That(fresh!.Select(m => m.Value).SequenceEqual(["mistral-medium-3.5", "devstral-2"])).IsTrue();
        await Assert.That(spawner.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_failed_probe_is_not_repeated_for_the_same_inputs_until_the_backoff_passes() {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var spawner = new Spawner { Arrange = a => a.FailNextInitialize(-32000, "Authentication required") };
        var probe = Probe(spawner, time);
        var cli   = Cli();

        await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);
        await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);
        var withinBackoff = spawner.Count;

        time.Advance(MistralVibeModelProbe.FailureBackoff);
        await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);

        await Assert.That(withinBackoff).IsEqualTo(1);
        await Assert.That(spawner.Count).IsEqualTo(2);
    }

    /// <summary>With the files unchanged nothing else would ask again, so a signed-out Vibe that is
    /// signed in later would never be listed.</summary>
    [Test]
    public async Task A_failed_probe_asks_for_a_refresh_once_its_backoff_passes() {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var refreshed = 0;
        await using var spawner = new Spawner { Arrange = a => a.FailNextInitialize(-32000, "Authentication required") };
        using var probe = Probe(spawner, time, () => Interlocked.Increment(ref refreshed));

        await probe.ProbeAsync(Cli(), CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);
        var beforeBackoff = refreshed;
        time.Advance(MistralVibeModelProbe.FailureBackoff);

        await Assert.That(beforeBackoff).IsEqualTo(0);
        await Assert.That(refreshed).IsEqualTo(1);
    }

    /// <summary>A Vibe session start rewrites its experiment cache, and an experiment can add a model, so
    /// that file changes the list as surely as the user's config does.</summary>
    [Test]
    public async Task The_catalog_is_watched_through_every_file_vibe_builds_its_list_from() {
        await using var spawner = new Spawner();
        var paths = Paths();

        await Assert.That(Probe(spawner).FingerprintPaths.SequenceEqual([
            paths.ConfigToml, paths.ModelCatalogCacheJson, paths.ExperimentCacheJson, paths.ManagedConfigCacheJson,
        ])).IsTrue();
    }

    [Test]
    public async Task A_rewritten_experiment_cache_probes_again() {
        await using var spawner = new Spawner();
        var probe = Probe(spawner);
        var cli   = Cli();
        await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);

        Tmp.CreateFile("home/.vibe/experiment_eval_cache.json", "{}");
        await probe.ProbeAsync(cli, CancellationToken.None);
        await probe.Background.WaitAsync(HangGuard);

        await Assert.That(spawner.Count).IsEqualTo(2);
    }
}
