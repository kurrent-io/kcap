using System.Globalization;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Recording.PrDetection;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Recording.Tests.Unit;

/// <summary>A subagent recorded as its own session is linked to its parent once the vendor's files name it and the
/// server has both sessions.</summary>
public class SubagentParentLinkTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [TempHome] public required TempHome Home { get; init; }

    const string Parent = "2866d254-1111-4222-8333-944455556666";
    const string Child  = "f86b6e1d-aaaa-4bbb-8ccc-dddddddddddd";

    readonly WatchState _state = new();

    readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-14T12:00:00Z", CultureInfo.InvariantCulture));

    static WireMockServer Answering(int status) {
        var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/hooks/subagent-link").UsingPost()).RespondWith(Response.Create().WithStatusCode(status));

        return server;
    }

    static List<JsonNode> Links(WireMockServer server) =>
        server.LogEntries.Select(e => JsonNode.Parse(e.RequestMessage.Body!)!).ToList();

    async Task<RecorderHousekeeping> PreparedAsync(string vendor, string transcript, string serverUrl) {
        var housekeeping = new RecorderHousekeeping(
            new RecordingSource(Child, null, transcript, vendor, null), skipTitle: true, parentPid: null, new FakeRecorderHost(),
            Config.Root, Resolutions.At(serverUrl, Config.Root), TestHarnesses.Under(Home), new FixedCapacitorHttpClient(),
            new GitProviderRouter(), _time, new AccountStore(Config.PathTo("accounts")), Home, _ => { }, () => { });
        await housekeeping.PrepareAsync(_state, CancellationToken.None);

        return housekeeping;
    }

    string CursorChildTranscript() =>
        Path.Combine(Home.Path, ".cursor", "projects", "ws", "agent-transcripts", Parent, "subagents", $"{Child}.jsonl");

    Task DrainAsync(RecorderHousekeeping housekeeping, TimeSpan after) {
        _time.Advance(after);

        return housekeeping.AfterDrainAsync(_state, "", [], CancellationToken.None);
    }

    [Test]
    public async Task A_cursor_subagent_is_linked_once_to_the_session_its_transcript_sits_under() {
        using var server       = Answering(200);
        var       housekeeping = await PreparedAsync("cursor", CursorChildTranscript(), server.Url!);

        await DrainAsync(housekeeping, TimeSpan.Zero);
        await DrainAsync(housekeeping, TimeSpan.FromSeconds(10));
        await housekeeping.AfterFinalDrainAsync(_state, [], _time.GetTimestamp(), CancellationToken.None);

        var links = Links(server);
        await Assert.That(links.Count).IsEqualTo(1);
        await Assert.That(links[0]["session_id"]!.GetValue<string>()).IsEqualTo(Child);
        await Assert.That(links[0]["parent_session_id"]!.GetValue<string>()).IsEqualTo(Parent);
    }

    /// <summary>Not ready is retried a retry gap later, not sooner, until the window closes; the final drain tries once more.</summary>
    [Test]
    public async Task A_link_the_server_is_not_ready_for_is_retried_until_the_window_closes() {
        using var server       = Answering(409);
        var       housekeeping = await PreparedAsync("cursor", CursorChildTranscript(), server.Url!);

        await DrainAsync(housekeeping, TimeSpan.Zero);
        await DrainAsync(housekeeping, TimeSpan.FromSeconds(1));
        await Assert.That(server.LogEntries.Count).IsEqualTo(1);

        await DrainAsync(housekeeping, TimeSpan.FromSeconds(5));
        await Assert.That(server.LogEntries.Count).IsEqualTo(2);

        await DrainAsync(housekeeping, SubagentParentLink.LookFor);
        await Assert.That(server.LogEntries.Count).IsEqualTo(2);

        await housekeeping.AfterFinalDrainAsync(_state, [], _time.GetTimestamp(), CancellationToken.None);
        await Assert.That(server.LogEntries.Count).IsEqualTo(3);
    }

    [Test]
    public async Task A_refused_link_is_not_retried() {
        using var server       = Answering(403);
        var       housekeeping = await PreparedAsync("cursor", CursorChildTranscript(), server.Url!);

        await DrainAsync(housekeeping, TimeSpan.Zero);
        await DrainAsync(housekeeping, TimeSpan.FromSeconds(10));
        await housekeeping.AfterFinalDrainAsync(_state, [], _time.GetTimestamp(), CancellationToken.None);

        await Assert.That(server.LogEntries.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_top_level_cursor_session_posts_no_link() {
        using var server       = Answering(200);
        var       transcript   = Path.Combine(Home.Path, ".cursor", "projects", "ws", "agent-transcripts", Child, $"{Child}.jsonl");
        var       housekeeping = await PreparedAsync("cursor", transcript, server.Url!);

        await DrainAsync(housekeeping, TimeSpan.Zero);
        await housekeeping.AfterFinalDrainAsync(_state, [], _time.GetTimestamp(), CancellationToken.None);

        await Assert.That(server.LogEntries).IsEmpty();
    }

    /// <summary>Crew names a sub-agent's session in its state file only after the sub-agent's first hook has run.</summary>
    [Test]
    public async Task A_kiro_crew_sub_agent_is_linked_once_crew_names_its_session() {
        using var server = Answering(200);
        const string chat = "dashboard:chat-3-1797268161";
        var crew = Path.Combine(Home.Path, ".kiro", "crew");
        Directory.CreateDirectory(Path.Combine(crew, "subagents", "65eed35b"));
        await File.WriteAllTextAsync(Path.Combine(crew, "session_map.json"), $$$"""{"{{{chat}}}": {"sid": "{{{Parent}}}"}}""");
        Directory.CreateDirectory(Path.Combine(Home.Path, ".kiro", "sessions", "cli"));
        await File.WriteAllTextAsync(Path.Combine(Home.Path, ".kiro", "sessions", "cli", $"{Parent}.json"),
            $$"""{"session_id": "{{Parent}}", "created_at": "{{_time.GetUtcNow().AddMinutes(-5).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture)}}"}""");
        var housekeeping = await PreparedAsync("kiro", Path.Combine(Home.Path, ".kiro", "sessions", "cli", $"{Child}.jsonl"), server.Url!);

        await DrainAsync(housekeeping, TimeSpan.Zero);
        await Assert.That(server.LogEntries).IsEmpty();

        var started = _time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;
        await File.WriteAllTextAsync(Path.Combine(crew, "subagents", "65eed35b", "state.json"),
            string.Create(CultureInfo.InvariantCulture,
                $$"""{"id": "65eed35b", "parent_session": "{{chat}}", "started": {{started}}, "session_id": "{{Child}}"}"""));
        await DrainAsync(housekeeping, TimeSpan.FromSeconds(5));

        var links = Links(server);
        await Assert.That(links.Count).IsEqualTo(1);
        await Assert.That(links[0]["parent_session_id"]!.GetValue<string>()).IsEqualTo(Parent);
    }
}
