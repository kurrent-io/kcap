using System.Globalization;
using System.Text.Json;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.RepoEvidence;

namespace Capacitor.Cli.Core.Harness.Claude;

/// <summary>
/// The github.com pull request a Claude transcript line records the agent creating, read from the
/// <c>gitOperation</c> annotation Claude Code puts on a tool result. It holds whichever checkout
/// the PR came from — a `gh pr create --repo` run anywhere, a subagent's worktree, one of several
/// branches in a shared worktree — none of which a probe of a checked-out branch can see.
/// A command that hides gh's output gets no annotation, or one for a single PR of several, so the PRs
/// the agent's reply names after it are reported too, for GitHub's creation time to confirm.
/// </summary>
public sealed class ClaudeCreatedPullRequestAdapter : ICreatedPullRequestAdapter {
    public static ClaudeCreatedPullRequestAdapter Instance { get; } = new();

    ClaudeCreatedPullRequestAdapter() { }

    public void Observe(string line, CreatedPullRequestEvidence evidence) {
        if (FromLine(line) is { } pr) evidence.Created(pr, null);

        ObserveCommandsAndReplies(line, evidence);
    }

    static void ObserveCommandsAndReplies(string line, CreatedPullRequestEvidence evidence) {
        var call   = line.Contains("gh pr create", StringComparison.Ordinal);
        var result = evidence.HasRunningCreate && line.Contains("\"tool_result\"", StringComparison.Ordinal);
        var reply  = evidence.RanCreate && line.Contains("/pull/", StringComparison.Ordinal);
        if (!call && !result && !reply) return;

        try {
            using var doc = JsonDocument.Parse(line);

            var type = doc.RootElement.Str("type");
            if (type is not ("assistant" or "user")
             || doc.RootElement.Obj("message")?.Arr("content") is not { } content
             || !DateTimeOffset.TryParse(doc.RootElement.Str("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) {
                return;
            }

            foreach (var block in content.EnumerateArray()) {
                switch (type, block.Str("type")) {
                    case ("assistant", "tool_use") when block.Str("name") == "Bash" && block.Str("id") is { } id
                                                     && block.Obj("input")?.Str("command")?.Contains("gh pr create", StringComparison.Ordinal) == true:
                        evidence.CreateStarted(id, at);
                        break;
                    case ("user", "tool_result") when block.Str("tool_use_id") is { } id:
                        evidence.CreateEnded(id, at);
                        break;
                    case ("assistant", "text") when block.Str("text") is { } text:
                        evidence.Named(text, at);
                        break;
                }
            }
        } catch (JsonException) {
            // fail-open: an unreadable line links nothing
        }
    }

    public static CreatedPullRequest? FromLine(string jsonlLine) {
        if (!jsonlLine.Contains("\"gitOperation\"", StringComparison.Ordinal)) return null;

        try {
            using var doc = JsonDocument.Parse(jsonlLine);

            if (doc.RootElement.Obj("toolUseResult") is not { } result
             || result.Obj("gitOperation")?.Obj("pr") is not { } pr
             || pr.Str("action") != "created"
             || pr.Str("url") is not { } url
             || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
             || !string.Equals(uri.IdnHost, "github.com", StringComparison.OrdinalIgnoreCase)
             || !PrRefParser.TryParse(url, out var owner, out var name, out var number)
             || pr.Num("number") is { } declared && declared != number) {
                return null;
            }

            var output = $"{result.Str("stdout")}\n{result.Str("stderr")}";
            if (RefusesAsExisting(output, url)) return null;
            if (PrintsOnItsOwnLine(output, url)) return new CreatedPullRequest(owner, name, number, url);

            return DateTimeOffset.TryParse(doc.RootElement.Str("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var claimed)
                ? new CreatedPullRequest(owner, name, number, url, claimed)
                : null;
        } catch (JsonException) {
            return null;
        }
    }

    /// <summary>
    /// Claude Code annotates a create when the command merely mentions <c>gh pr create</c> and a PR URL appears
    /// anywhere in the output, as in a grep over test fixtures. gh prints the URL on a line of its own; any other
    /// output, an empty one included, leaves the create unconfirmed.
    /// </summary>
    static bool PrintsOnItsOwnLine(string output, string url) {
        foreach (var line in output.AsSpan().EnumerateLines()) {
            if (line.Trim().Equals(url, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>
    /// gh's refusal to open a PR that already exists names that PR on the line after
    /// <c>a pull request for branch "x" into branch "main" already exists:</c>, and a pipe through <c>tail</c> makes
    /// it succeed. It is no evidence of a create, not even dated: another session may have opened the PR minutes ago.
    /// </summary>
    static bool RefusesAsExisting(string output, string url) {
        var refusing = false;

        foreach (var line in output.AsSpan().EnumerateLines()) {
            var trimmed = line.Trim();
            if (refusing && trimmed.Equals(url, StringComparison.Ordinal)) return true;

            refusing = trimmed.Contains("a pull request for branch", StringComparison.OrdinalIgnoreCase)
                    && trimmed.EndsWith("already exists:", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
