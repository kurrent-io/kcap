using Capacitor.Cli.Core.Commands;

namespace Capacitor.Cli.Core.Tests.Unit.Commands;

public class ReviewLaunchBuilderTests {
    [Test]
    public async Task A_bound_pr_reads_back_as_written() {
        var parsed = ReviewLaunchBuilder.TryParseBoundPr(ReviewLaunchBuilder.BoundPr("acme", "widgets", 42), out var owner, out var repo, out var pr);

        await Assert.That(parsed).IsTrue();
        await Assert.That((owner, repo, pr)).IsEqualTo(("acme", "widgets", 42));
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("acme/widgets")]
    [Arguments("acme#42")]
    [Arguments("acme/widgets/x#42")]
    [Arguments("/widgets#42")]
    [Arguments("acme/widgets#0")]
    [Arguments("acme/widgets#-1")]
    [Arguments("acme/widgets#4#2")]
    public async Task A_malformed_bound_pr_is_ignored(string? value) =>
        await Assert.That(ReviewLaunchBuilder.TryParseBoundPr(value, out _, out _, out _)).IsFalse();

    [Test]
    public async Task Claude_writes_mcp_config_file_and_populates_descriptor() {
        var launch = await ReviewLaunchBuilder.BuildAsync(
            vendor: "claude", cliPath: "/opt/kcap", baseUrl: "https://srv",
            owner: "acme", repo: "widgets", prNumber: 42);

        try {
            await Assert.That(launch.McpConfigPath).IsNotNull();
            await Assert.That(File.Exists(launch.McpConfigPath!)).IsTrue();
            var json = await File.ReadAllTextAsync(launch.McpConfigPath!);
            await Assert.That(json).Contains("kcap-review");
            await Assert.That(json).Contains("/opt/kcap");

            await Assert.That(launch.Mcp.Command).IsEqualTo("/opt/kcap");
            await Assert.That(launch.Mcp.Args).Contains("--owner");
            await Assert.That(launch.Mcp.Args).Contains("acme");
            await Assert.That(launch.Mcp.Args).Contains("42");
            await Assert.That(launch.Mcp.Env["KCAP_URL"]).IsEqualTo("https://srv");
            await Assert.That(launch.SystemPrompt).Contains("acme");
        } finally {
            if (launch.McpConfigPath is not null) File.Delete(launch.McpConfigPath);
        }
    }

    [Test]
    public async Task Codex_writes_no_file_and_populates_descriptor() {
        var launch = await ReviewLaunchBuilder.BuildAsync(
            vendor: "codex", cliPath: "/opt/kcap", baseUrl: "https://srv",
            owner: "acme", repo: "widgets", prNumber: 42);

        await Assert.That(launch.McpConfigPath).IsNull();
        await Assert.That(launch.Mcp.Command).IsEqualTo("/opt/kcap");
        await Assert.That(launch.Mcp.Args).Contains("review");
        await Assert.That(launch.Mcp.Args).Contains("widgets");
        await Assert.That(launch.Mcp.Env["KCAP_URL"]).IsEqualTo("https://srv");
        await Assert.That(launch.SystemPrompt).Contains("widgets");
    }

    [Test]
    public async Task Task_prompt_names_the_pr_everywhere_it_is_referenced() {
        var task = ReviewLaunchBuilder.TaskPrompt("acme", "widgets", 42);

        await Assert.That(task).StartsWith("Review PR #42 in acme/widgets");
        await Assert.That(task).Contains("pr: \"acme/widgets#42\"");
        await Assert.That(task).DoesNotContain("{");
    }
}
