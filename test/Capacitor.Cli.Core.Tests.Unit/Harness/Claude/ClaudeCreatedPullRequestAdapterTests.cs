using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.RepoEvidence;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Claude;

public class ClaudeCreatedPullRequestAdapterTests {
    static string ToolResult(string pr) =>
        """{"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_1","type":"tool_result","content":"https://github.com/kurrent-io/kcap-cli/pull/1917"}]},"toolUseResult":{"stdout":"https://github.com/kurrent-io/kcap-cli/pull/1917","stderr":"","gitOperation":{"pr":"""
      + pr + "}}}";

    [Test]
    public async Task A_created_pr_is_read_from_the_tool_result_annotation() {
        var pr = ClaudeCreatedPullRequestAdapter.FromLine(ToolResult("""{"number":1917,"url":"https://github.com/kurrent-io/kcap-cli/pull/1917","action":"created"}"""));

        await Assert.That(pr).IsEqualTo(new CreatedPullRequest("kurrent-io", "kcap-cli", 1917, "https://github.com/kurrent-io/kcap-cli/pull/1917"));
    }

    // Editing, commenting on or merging a PR says nothing about who opened it.
    [Test]
    [Arguments("edited")]
    [Arguments("commented")]
    [Arguments("merged")]
    public async Task Any_other_pr_action_links_nothing(string action) {
        var pr = ClaudeCreatedPullRequestAdapter.FromLine(ToolResult($$"""{"number":1917,"url":"https://github.com/kurrent-io/kcap-cli/pull/1917","action":"{{action}}"}"""));

        await Assert.That(pr).IsNull();
    }

    [Test]
    public async Task A_number_that_disagrees_with_the_url_links_nothing() {
        var pr = ClaudeCreatedPullRequestAdapter.FromLine(ToolResult("""{"number":1918,"url":"https://github.com/kurrent-io/kcap-cli/pull/1917","action":"created"}"""));

        await Assert.That(pr).IsNull();
    }

    // The server's link route records a github.com remote, whatever host the PR lives on.
    [Test]
    public async Task A_pr_on_another_host_links_nothing() {
        var pr = ClaudeCreatedPullRequestAdapter.FromLine(ToolResult("""{"number":7,"url":"https://ghe.example.com/team/app/pull/7","action":"created"}"""));

        await Assert.That(pr).IsNull();
    }

    // A PR URL the agent merely printed is no evidence it opened that PR.
    [Test]
    public async Task A_pr_url_without_the_annotation_links_nothing() {
        const string line = """{"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_1","type":"tool_result","content":"https://github.com/kurrent-io/kcap-cli/pull/1917"}]},"toolUseResult":{"stdout":"https://github.com/kurrent-io/kcap-cli/pull/1917"}}""";

        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine(line)).IsNull();
    }

    // A create piped away and followed by `gh pr list --json number,url` prints its URL only inside JSON.
    [Test]
    public async Task An_annotated_url_the_output_does_not_print_on_its_own_line_is_unconfirmed_as_of_the_line() {
        const string line = """{"type":"user","timestamp":"2026-11-26T12:53:04.303Z","toolUseResult":{"stdout":"[{\"number\":3105,\"url\":\"https://github.com/kurrent-io/kcap/pull/3105\"}]","stderr":"","gitOperation":{"pr":{"number":3105,"url":"https://github.com/kurrent-io/kcap/pull/3105","action":"created"}}}}""";

        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine(line)).IsEqualTo(new CreatedPullRequest(
            "kurrent-io", "kcap", 3105, "https://github.com/kurrent-io/kcap/pull/3105", new DateTimeOffset(2026, 11, 26, 12, 53, 4, 303, TimeSpan.Zero)));
    }

    // Claude Code annotates a create whenever the command mentions `gh pr create` and the output holds a PR URL
    // anywhere, here a test-fixture line printed by grep. Without the line's time nothing can confirm it.
    [Test]
    public async Task An_unconfirmed_url_on_a_line_without_a_time_links_nothing() {
        const string line = """{"type":"user","toolUseResult":{"stdout":"36:    [Arguments(\"printf '%s\\\\n' https://github.com/o/r/pull/1; bash -c 'gh pr create --repo o/r --fill' >/dev/null\")]\nBuild succeeded.","stderr":"","gitOperation":{"pr":{"number":1,"url":"https://github.com/o/r/pull/1","action":"created"}}}}""";

        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine(line)).IsNull();
    }

    static readonly DateTimeOffset LineTime = new(2026, 11, 26, 12, 53, 4, 303, TimeSpan.Zero);

    static string TimedResult(string stdout) =>
        """{"type":"user","timestamp":"2026-11-26T12:53:04.303Z","toolUseResult":{"stdout":""" + $"\"{stdout}\""
      + ""","stderr":"","gitOperation":{"pr":{"number":1917,"url":"https://github.com/kurrent-io/kcap-cli/pull/1917","action":"created"}}}}""";

    // An empty output contradicts nothing, but it confirms nothing either.
    [Test]
    public async Task An_annotation_on_an_empty_output_is_unconfirmed_as_of_the_line() {
        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine(TimedResult(""))).IsEqualTo(new CreatedPullRequest(
            "kurrent-io", "kcap-cli", 1917, "https://github.com/kurrent-io/kcap-cli/pull/1917", LineTime));
    }

    // gh names the existing PR on a line of its own, and a pipe through tail makes the refusal succeed. The date check
    // cannot stand in: another session's PR, opened minutes earlier, would pass it.
    [Test]
    public async Task A_create_gh_refused_because_the_pr_already_exists_links_nothing() {
        var line = TimedResult("""a pull request for branch \"feature\" into branch \"main\" already exists:\nhttps://github.com/kurrent-io/kcap-cli/pull/1917\n""");

        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine(line)).IsNull();
    }

    [Test]
    public async Task Another_command_saying_already_exists_leaves_a_printed_create_confirmed() {
        var line = TimedResult("""error: remote origin already exists.\nhttps://github.com/kurrent-io/kcap-cli/pull/1917\n""");

        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine(line)).IsEqualTo(new CreatedPullRequest(
            "kurrent-io", "kcap-cli", 1917, "https://github.com/kurrent-io/kcap-cli/pull/1917"));
    }

    [Test]
    public async Task An_annotated_url_gh_printed_among_other_lines_still_links() {
        const string line = """{"type":"user","toolUseResult":{"stdout":"Warning: 2 uncommitted changes\nhttps://github.com/kurrent-io/kcap-cli/pull/1917\n","stderr":"","gitOperation":{"pr":{"number":1917,"url":"https://github.com/kurrent-io/kcap-cli/pull/1917","action":"created"}}}}""";

        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine(line)).IsNotNull();
    }

    [Test]
    public async Task A_malformed_line_links_nothing() {
        await Assert.That(ClaudeCreatedPullRequestAdapter.FromLine("""{"gitOperation": """)).IsNull();
    }
}
