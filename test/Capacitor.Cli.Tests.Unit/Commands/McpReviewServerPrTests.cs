using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>Which PR a review call is about, and when the branch's own is looked up.</summary>
public class McpReviewServerPrTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static readonly PrIdentity Branch = new("acme", "widget", 7);

    readonly ConcurrentBag<string> _paths = [];
    int _detections;

    /// <summary>The requests' paths land in <see cref="_paths"/>, the lookups of the branch's PR in <see cref="_detections"/>.</summary>
    async Task<McpLoopOutput> ServeAsync(PrIdentity? bound, Func<Task<PrIdentity?>> detect, TextReader input) {
        const string url = "https://kcap.test";
        var server = new McpReviewServer(
            Config.Root, Resolutions.At(url, Config.Root), AuthFixtures.NewTokenStore(Config.Root),
            new RecordingCapacitorHttpClient(new AuthHttpScript(request => {
                _paths.Add(request.RequestUri!.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
            })),
            NoTelemetry.Startup, new GitProviderRouter(), new WorkingDirectory(AppContext.BaseDirectory), TimeProvider.System);

        var output  = new McpLoopOutput();
        var toolset = server.Toolset(bound, () => {
            Interlocked.Increment(ref _detections);
            return detect();
        });
        await McpServerHost.ServeAsync(input, output, "kcap-review", "review", [toolset], readOnly: false, TimeProvider.System);

        return output;
    }

    static StringReader Input(params string[] requests) => new(string.Join('\n', requests));

    static string Request(int id, string method) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method }.ToJsonString();

    static string Call(int id, string tool, JsonObject? arguments = null) => new JsonObject {
        ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call",
        ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() },
    }.ToJsonString();

    [Test]
    public async Task Starting_and_listing_tools_detects_nothing() {
        await using var output = await ServeAsync(null, () => Task.FromResult<PrIdentity?>(Branch), Input(Request(1, "initialize"), Request(2, "tools/list")));

        await Assert.That(output.To(2)["result"]!["tools"]!.AsArray().Count).IsGreaterThan(0);
        await Assert.That(_detections).IsEqualTo(0);
    }

    [Test]
    public async Task Concurrent_calls_without_a_pr_share_one_detection() {
        var detected = new TaskCompletionSource<PrIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var input = new McpLoopInput();

        var serving = ServeAsync(null, () => {
            asked.TrySetResult();
            return detected.Task;
        }, input);
        input.Add(Call(1, "get_pr_summary"));
        input.Add(Call(2, "list_pr_files"));
        await asked.Task;
        input.End();
        detected.SetResult(Branch);
        await using var output = await serving;

        await Assert.That(_detections).IsEqualTo(1);
        await Assert.That(_paths.Count).IsEqualTo(2);
        await Assert.That(_paths.All(p => p.StartsWith("/api/review/acme/widget/pulls/7", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task A_branch_without_a_pr_is_looked_up_once() {
        await using var output = await ServeAsync(null, () => Task.FromResult<PrIdentity?>(null), Input(Call(1, "get_pr_summary"), Call(2, "get_pr_summary")));

        await Assert.That(_detections).IsEqualTo(1);
        await Assert.That(output.To(1)["result"]!["content"]![0]!["text"]!.GetValue<string>()).Contains("This tool needs a PR reference");
        await Assert.That(output.To(2)["result"]!["isError"]!.GetValue<bool>()).IsTrue();
        await Assert.That(_paths).IsEmpty();
    }

    [Test]
    public async Task A_bound_pr_is_never_looked_up() {
        await using var output = await ServeAsync(new("acme", "gadget", 3), () => Task.FromResult<PrIdentity?>(Branch), Input(Call(1, "get_pr_summary")));

        await Assert.That(_detections).IsEqualTo(0);
        await Assert.That(_paths.Single()).StartsWith("/api/review/acme/gadget/pulls/3");
    }

    [Test]
    public async Task A_call_that_names_its_pr_or_needs_none_is_not_looked_up() {
        await using var output = await ServeAsync(null, () => Task.FromResult<PrIdentity?>(Branch), Input(
            Call(1, "get_pr_summary", new() { ["pr"] = "acme/other#9" }),
            Call(2, "get_pr_summary", new() { ["pr"] = "not a pr" }),
            Call(3, "get_pr_transcript", new() { ["session_id"] = "s-1" })));

        await Assert.That(_detections).IsEqualTo(0);
        await Assert.That(_paths).Contains(p => p.StartsWith("/api/review/acme/other/pulls/9", StringComparison.Ordinal));
    }
}
