using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Commands.Harness;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Recording.PrDetection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>
/// A Kiro Crew session on Kiro's KAS backend, as Crew runs its agentSpawn hook there: the id is
/// <c>sess_&lt;uuid&gt;</c>, the session lives under <c>~/.kiro/sessions/&lt;hash&gt;/</c>, and a sub-agent's payload
/// names the chat that spawned it. Shaped like a real Crew 0.15 chat and one of its workers.
/// </summary>
public class KiroKasSessionStartTests : IDisposable {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempHome]       public required TempHome       Home   { get; init; }

    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    const string Chat      = "dashboard:chat-3-1797268161";
    const string Parent    = "5f76193c-b84c-4a21-b059-444bf6baf0da";
    const string Child     = "e4124f9f-f0ed-4563-85cc-3811ca3b1972";
    const string Discarded = "b25e53e4-ad33-413d-b74f-d212165b1dfb";

    void SeedKasSession(string hash, string id, string createdAt, string agentMode) =>
        Home.CreateFile([".kiro", "sessions", hash, $"sess_{id}", "session.json"],
            $"{{\"id\": \"sess_{id}\", \"agentMode\": \"{agentMode}\", \"workspacePaths\": [\"/tmp\"], \"createdAt\": \"{createdAt}\", \"modelId\": \"gpt-5.6-terra\"}}");

    void SeedChat(string? discarded = null) {
        var discardedField = discarded is null ? "" : $", \"discarded_sid\": \"{discarded}\"";
        Home.CreateFile([".kiro", "crew", "session_map.json"],
            $"{{\"{Chat}\": {{\"sid\": \"sess_{Parent}\", \"provider\": \"kas\", \"head_sid\": \"sess_{Parent}\"{discardedField}}}}}");
        SeedKasSession("3cf6183eec465fec", Parent, "2026-12-14T19:51:46.812Z", "kirocrew");
    }

    async Task<(JsonNode Body, FakeWatcherSpawner Watchers)> SpawnAsync(string rawSessionId, string? parentChatKey = null) {
        await ConfigMutator.MutateAsync(Config.Root, _ => new ProfileConfig {
            ActiveProfile = "work",
            Profiles      = new() { ["work"] = new Profile { ServerUrl = _server.Url } }
        });

        _server.Given(Request.Create().WithPath("/hooks/session-start/kiro").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("{}"));

        var profiles = Resolutions.At(_server.Url!, Config.Root);
        var http     = new FixedCapacitorHttpClient();
        var spawner  = new FakeWatcherSpawner();
        var watchers = TestWatchers.For(Config.Root, profiles, http, spawner);

        var payload = new JsonObject { ["hook_event_name"] = "agentSpawn", ["cwd"] = "/tmp", ["session_id"] = rawSessionId };
        if (parentChatKey is not null) payload["parent_session_key"] = parentChatKey;

        await new KiroHookCommand(
                Config.Root, profiles, new HookClock(TimeProvider.System), Home, TestHarnesses.Under(Home),
                HostedAgent.Terminal, http, watchers, new GitProviderRouter(), new WorkingDirectory(AppContext.BaseDirectory))
            .Handle(new StringReader(payload.ToJsonString()), ["hook", "--kiro", "--event", "agentSpawn"]);

        var deadline = DateTime.UtcNow.AddSeconds(15);
        var requests = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-start/kiro").UsingPost());
        while (requests.Count == 0 && DateTime.UtcNow < deadline) {
            await Task.Delay(100);
            requests = _server.FindLogEntries(Request.Create().WithPath("/hooks/session-start/kiro").UsingPost());
        }

        await Assert.That(requests.Count).IsEqualTo(1);

        return (JsonNode.Parse(requests[0].RequestMessage.Body!)!, spawner);
    }

    /// <summary>The server refuses a hyphenated id that is not a GUID, so the session is stored by its UUID and its
    /// watcher tails the KAS log.</summary>
    [Test]
    public async Task A_kas_session_starts_under_its_uuid_and_watches_its_kas_log() {
        SeedChat();

        var (body, watchers) = await SpawnAsync($"sess_{Parent}");

        await Assert.That(body["session_id"]?.GetValue<string>()).IsEqualTo(Parent);
        await Assert.That(body["model"]?.GetValue<string>()).IsEqualTo("gpt-5.6-terra");
        await Assert.That(watchers.Spawned.Select(s => s.TranscriptPath))
            .IsEquivalentTo([Home.PathTo(".kiro", "sessions", "3cf6183eec465fec", $"sess_{Parent}", "messages.jsonl")]);
    }

    /// <summary>On KAS, Crew withholds KIROCREW_SPAWNED and may not have recorded the sub-agent yet, but names the
    /// spawning chat in the payload.</summary>
    [Test]
    [NotInParallel]
    public async Task A_kas_sub_agent_names_its_parent_from_the_chat_its_payload_names() {
        SeedChat();
        SeedKasSession("972de524ba7a2713", Child, "2026-12-14T19:52:03.061Z", "kirocrew-worker");
        using var crew = EnvScope.Exclusive("KIROCREW_SPAWNED", null);

        var (body, _) = await SpawnAsync($"sess_{Child}", Chat);

        await Assert.That(body["session_id"]?.GetValue<string>()).IsEqualTo(Child);
        await Assert.That(body["parent_session_id"]?.GetValue<string>()).IsEqualTo(Parent);
    }

    [Test]
    public async Task A_kas_chat_names_the_session_it_discarded() {
        SeedChat(discarded: Discarded);

        var (body, _) = await SpawnAsync($"sess_{Parent}");

        await Assert.That(body["previous_session_id"]?.GetValue<string>()).IsEqualTo(Discarded);
    }

    [Test]
    public async Task A_kas_chat_names_its_recorded_sub_agents() {
        SeedChat();
        SeedKasSession("972de524ba7a2713", Child, "2026-12-14T19:52:03.061Z", "kirocrew-worker");
        Home.CreateFile([".kiro", "crew", "subagents", "415ecab417135b3a", "state.json"],
            $"{{\"id\": \"415ecab417135b3a\", \"parent_session\": \"{Chat}\", \"started\": 1797277921.322103, \"session_id\": \"sess_{Child}\", \"provider\": \"kas\"}}");

        var (body, _) = await SpawnAsync($"sess_{Parent}");

        await Assert.That(body["subagent_session_ids"]!.AsArray().Select(n => n!.GetValue<string>())).IsEquivalentTo([Child]);
    }
}
