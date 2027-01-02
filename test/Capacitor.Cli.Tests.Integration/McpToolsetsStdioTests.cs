using System.Diagnostics;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Mcp;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Integration;

/// <summary><c>kcap mcp --toolsets</c> in the real binary, each run fed its whole input at once.</summary>
public class McpToolsetsStdioTests : IDisposable {
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }
    [TempDir]         public required TempDir         Work    { get; init; }

    readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    static JsonObject Rpc(int id, string method, JsonObject? parameters = null) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };

    Task<(int ExitCode, Dictionary<int, JsonNode> Results, string Error)> RunAsync(string arguments, string? boundPr, params JsonObject[] requests) =>
        RunAsync(["mcp", .. arguments.Split(' ')], boundPr, requests);

    async Task<(int ExitCode, Dictionary<int, JsonNode> Results, string Error)> RunAsync(string[] arguments, string? boundPr, params JsonObject[] requests) {
        _server.Given(Request.Create().WithPath("/auth/config").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"provider":"None"}"""));

        var psi = KcapProcess.StartInfo(Daemons.Store, Config.Root, arguments);
        psi.WorkingDirectory = Work.Path;
        // An address on the command line has to win over the environment's.
        psi.Environment["KCAP_URL"] = arguments.Contains("--server-url") ? "http://127.0.0.1:9" : _server.Url!;
        if (boundPr is null) psi.Environment.Remove(ReviewLaunchBuilder.BoundPrEnvVar);
        else psi.Environment[ReviewLaunchBuilder.BoundPrEnvVar] = boundPr;

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start kcap process");
        using var budget  = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try {
            var output = process.StandardOutput.ReadToEndAsync(budget.Token);
            var error  = process.StandardError.ReadToEndAsync(budget.Token);
            // A server that refuses to start has closed its input.
            try {
                foreach (var request in requests) await process.StandardInput.WriteLineAsync(request.ToJsonString());
                process.StandardInput.Close();
            } catch (IOException) { /* ignored */ }
            await process.WaitForExitAsync(budget.Token);

            return (process.ExitCode, (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!)
                .ToDictionary(r => r["id"]!.GetValue<int>(), r => r["result"]!), await error);
        } finally {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [Test]
    [Arguments("--toolsets workitems,plans,sessions,review,handoff,analytics", "kcap", 46)]
    [Arguments("--toolsets workitems,plans,sessions,review,handoff,analytics --read-only", "kcap", 27)]
    [Arguments("--toolsets memory,knowledge", "kcap", 18)]
    [Arguments("--toolsets pages,sharing,pass", "kcap", 19)]
    [Arguments("--toolsets flows --driver cursor", "kcap", 16)]
    [Arguments("--no-update-check --toolsets review,plans", "kcap", 10)]
    [Arguments("--toolsets pages", "kcap", 8)]
    [Arguments("--toolsets memory,plans", "kcap", 14)]
    [Arguments("knowledge", "kcap-knowledge", 8)]
    [Arguments("sharing", "kcap-sharing", 4)]
    public async Task Each_command_line_serves_its_tools(string arguments, string server, int tools) {
        OfferPasses();

        var (exit, results, _) = await RunAsync(arguments, null, Rpc(1, "initialize"), Rpc(2, "tools/list"));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(results[1]["serverInfo"]!["name"]!.GetValue<string>()).IsEqualTo(server);
        await Assert.That(results[2]["tools"]!.AsArray().Count).IsEqualTo(tools);
    }

    void OfferPasses() =>
        _server.Given(Request.Create().WithPath("/api/users/me/surfaces").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"passes":true}"""));

    /// <summary>What one command answers to <c>initialize</c> and <c>tools/list</c>.</summary>
    async Task<(string Server, string? Instructions, string[] Tools)> ServedAsync(params string[] arguments) {
        var (exit, results, error) = await RunAsync(arguments, null, Rpc(1, "initialize"), Rpc(2, "tools/list"));
        await Assert.That(exit).IsEqualTo(0).Because(error);

        return (results[1]["serverInfo"]!["name"]!.GetValue<string>(), results[1]["instructions"]?.GetValue<string>(),
            [.. results[2]["tools"]!.AsArray().Select(t => t!.ToJsonString())]);
    }

    /// <summary>A config written by an older kcap names these commands, and has to work with both versions.</summary>
    [Test]
    public async Task An_old_command_serves_its_one_toolset_under_its_own_name() {
        OfferPasses();

        foreach (var toolset in KcapMcpToolsets.Names.Append("artefacts")) {
            var current = toolset is "artefacts" ? "pages" : toolset;
            var old     = await ServedAsync("mcp", toolset);
            var now     = await ServedAsync("mcp", "--toolsets", current);

            await Assert.That(old.Server).IsEqualTo($"kcap-{current}");
            await Assert.That(old.Instructions).IsEqualTo(now.Instructions).Because(toolset);
            await Assert.That(old.Tools).IsNotEmpty();
            await Assert.That(string.Join('\n', old.Tools)).IsEqualTo(string.Join('\n', now.Tools));
        }
    }

    [Test]
    public async Task An_old_config_gives_the_tools_of_the_four_servers_and_no_name_twice() {
        OfferPasses();

        var old = new List<string>();
        foreach (var toolset in KcapMcpToolsets.Names)
            old.AddRange((await ServedAsync(KcapMcpReplacements.OldRegistration($"kcap-{toolset}", "cursor")!.Args)).Tools);
        var now = new List<string>();
        foreach (var server in KcapMcpServers.ForHarness("cursor")) now.AddRange((await ServedAsync(server.Args)).Tools);

        await Assert.That(old.Count).IsEqualTo(99);
        await Assert.That(old.Select(t => (string)JsonNode.Parse(t)!["name"]!).Distinct().Count()).IsEqualTo(99);
        await Assert.That(old).IsEquivalentTo(now);
    }

    /// <summary>A misspelled option would otherwise start a server that can do more than it was asked to.</summary>
    [Test]
    [Arguments("--toolsets nope", "`nope`")]
    [Arguments("--toolsets plans --read-only=true", "`--read-only=true`")]
    [Arguments("--read-only", "--toolsets is required")]
    [Arguments("work", "Unknown mcp subcommand: work")]
    [Arguments("knowledge --read-only", "--read-only")]
    [Arguments("sharing --toolsets pages", "--toolsets")]
    [Arguments("flows --driver cursor --read-only=true", "--read-only")]
    public async Task What_the_command_does_not_know_starts_nothing(string arguments, string reason) {
        var (exit, results, error) = await RunAsync(arguments, null, Rpc(1, "initialize"));

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(results).IsEmpty();
        await Assert.That(error).Contains(reason);
    }

    [Test]
    public async Task An_unknown_toolset_is_warned_about_and_the_rest_served() {
        var (exit, results, error) = await RunAsync("--toolsets plans,nope", null, Rpc(1, "tools/list"));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(results[1]["tools"]!.AsArray().Count).IsEqualTo(4);
        await Assert.That(error).Contains("`nope`");
    }

    [Test]
    public async Task The_server_url_option_still_picks_the_server() {
        var (exit, results, _) = await RunAsync($"--server-url {_server.Url} --toolsets review", "acme/widget#7",
            Rpc(1, "tools/call", new() { ["name"] = "get_pr_summary", ["arguments"] = new JsonObject() }));

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(results).ContainsKey(1);
        await Assert.That(_server.LogEntries.Select(e => e.RequestMessage.Path)).Contains("/api/review/acme/widget/pulls/7");
    }

    [Test]
    [Arguments("--toolsets review --owner acme --repo widget --pr 7", "other/repo#1")]
    [Arguments("--toolsets plans,review", "acme/widget#7")]
    [Arguments("review", "acme/widget#7")]
    [Arguments("review --owner acme --repo widget --pr 7", "other/repo#1")]
    public async Task A_pr_review_is_bound_by_arguments_or_else_the_environment(string arguments, string boundPr) {
        await RunAsync(arguments, boundPr, Rpc(1, "tools/call", new() { ["name"] = "get_pr_summary", ["arguments"] = new JsonObject() }));

        await Assert.That(_server.LogEntries.Select(e => e.RequestMessage.Path)).Contains("/api/review/acme/widget/pulls/7");
    }

    /// <summary>Only the stamp tells the server which harness drives it where that harness exports nothing of its own.</summary>
    [Test]
    [Arguments("--toolsets plans,flows --driver cursor")]
    [Arguments("flows --driver cursor")]
    public async Task The_driver_option_reaches_the_flows_tools(string arguments) {
        _server.Given(Request.Create().WithPath("/api/daemons").UsingGet()).RespondWith(Response.Create().WithStatusCode(200).WithBody("[]"));

        var (_, results, _) = await RunAsync(arguments, null,
            Rpc(1, "tools/call", new() { ["name"] = "list_reviewer_vendors", ["arguments"] = new JsonObject() }));

        var answer = JsonNode.Parse(results[1]["content"]![0]!["text"]!.GetValue<string>())!;
        await Assert.That(answer["driver_vendor"]!.GetValue<string>()).IsEqualTo("cursor");
    }
}
