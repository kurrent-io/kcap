using System.Net;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Recording.PrDetection;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>The settings each server's toolset carries into whichever process serves it.</summary>
public class McpToolsetWiringTests {
    const string Url = "https://kcap.test";

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }
    [TempDir]        public required TempDir        Work   { get; init; }

    readonly RecordingCapacitorHttpClient _http = new(new AuthHttpScript(_ => new(HttpStatusCode.NotFound)));

    McpCaptureScope Scope() =>
        new(Config.Root, Resolutions.At(Url, Config.Root), new GitProviderRouter(), new UserHome(Work.Path), new WorkingDirectory(Work.Path), TimeProvider.System);

    McpToolset Toolset(string name) {
        var profiles = Resolutions.At(Url, Config.Root);
        var tokens   = AuthFixtures.NewTokenStore(Config.Root);
        var router   = new GitProviderRouter();
        var workdir  = new WorkingDirectory(Work.Path);
        var time     = TimeProvider.System;

        return name switch {
            "flows"     => new McpFlowsServer(Config.Root, profiles, tokens, _http, NoTelemetry.Startup, router, workdir, time).Toolset(null),
            "knowledge" => new McpKnowledgeServer(Config.Root, profiles, tokens, _http, NoTelemetry.Startup, router, workdir, time).Toolset(),
            "pages"     => new McpArtefactsServer(Config.Root, profiles, tokens, _http, NoTelemetry.Startup, Scope(), time).Toolset(outOfScope: false),
            "plans"     => new McpPlansServer(Config.Root, profiles, tokens, _http, NoTelemetry.Startup, workdir, Scope(), time).Toolset(outOfScope: false),
            _           => throw new ArgumentOutOfRangeException(nameof(name), name, null)
        };
    }

    static JsonObject Call(string tool, JsonObject? arguments = null) => new() {
        ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
        ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() },
    };

    /// <summary>These servers hold a request open for longer than HttpClient's default timeout, and aborting it reads as a cancel.</summary>
    [Test]
    [Arguments("flows")]
    [Arguments("knowledge")]
    [Arguments("pages")]
    public async Task Calls_go_out_on_a_client_without_a_timeout(string name) {
        await using var output = new McpLoopOutput();

        await McpServerHost.ServeAsync(
            new StringReader(Call("no_such_tool").ToJsonString()), output, $"kcap-{name}", name, [Toolset(name)], readOnly: false, TimeProvider.System);

        await Assert.That(_http.Clients.Single().Timeout).IsEqualTo(Timeout.InfiniteTimeSpan);
    }

    [Test]
    public async Task Every_plan_call_is_ordered_with_the_others() {
        var plans = Toolset("plans");

        var keys = plans.Tools.Select(t => plans.OrderKey?.Invoke(Call(t.Name))).Distinct().ToList();

        await Assert.That(keys.Count).IsEqualTo(1);
        await Assert.That(keys[0]).IsNotNull();
    }

    [Test]
    public async Task Rounds_of_one_flow_are_ordered_and_other_flow_calls_are_not() {
        var flows = Toolset("flows");
        string? Key(string tool, string flow) => flows.OrderKey?.Invoke(Call(tool, new() { ["flow_run_id"] = flow }));

        await Assert.That(Key("submit_review_round", "f1")).IsNotNull();
        await Assert.That(Key("submit_review_round", "f1")).IsNotEqualTo(Key("submit_review_round", "f2"));
        await Assert.That(Key("get_flow_status", "f1")).IsNull();
    }
}
