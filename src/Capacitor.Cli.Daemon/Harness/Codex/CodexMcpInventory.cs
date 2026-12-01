using System.Diagnostics;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// Authoritative enumeration of the MCP servers a spawned Codex session would load, used by
/// <see cref="CodexLauncher"/> to disable every server but the ones a review-flow reviewer or a read-only agent may
/// reach. Codex composes the list from the user <c>$CODEX_HOME/config.toml</c>, active native plugins and, in a
/// trusted directory, the project's <c>.codex/config.toml</c>. <c>codex mcp list --json</c>, run in the launch's
/// directory under its <c>CODEX_HOME</c>, reports exactly that list, so it is the enumeration authority. Failure to
/// run or parse it is fail-closed: the caller rejects the launch.
/// </summary>
internal static class CodexMcpInventory {
    /// <summary>Max time to wait for <c>codex mcp list --json</c> before treating enumeration as
    /// failed (fail-closed). Generous: the command only reads config + plugin manifests.</summary>
    const int TimeoutMs = 15_000;

    /// <summary>
    /// Runs <c>{codexPath} mcp list --json</c> in <paramref name="cwd"/>, with <paramref name="overlay"/> set and
    /// <paramref name="remove"/> unset over this process's environment, and returns the effective MCP servers, each
    /// with its transport url when it has one. Throws <see cref="CodexReviewerMcpIsolationException"/> if the process
    /// can't be started, times out, exits non-zero (a malformed config file does), or emits output that isn't a
    /// parseable JSON array — never returns a partial/empty list to mask such a failure.
    /// </summary>
    public static IReadOnlyList<InheritedMcpServer> ListInheritedServers(
            string codexPath, string cwd, IReadOnlyDictionary<string, string> overlay, IReadOnlyCollection<string> remove) {
        string stdout;
        string stderr;
        int    exitCode;

        try {
            var psi = new ProcessStartInfo {
                FileName               = codexPath,
                WorkingDirectory       = cwd,
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                ArgumentList           = { "mcp", "list", "--json" }
            };
            foreach (var key in remove) psi.Environment.Remove(key);
            foreach (var (key, value) in overlay) psi.Environment[key] = value;

            using var process = Process.Start(WindowsLaunchCommand.Apply(psi, BinaryProbe.FromEnvironment()))
                ?? throw new CodexReviewerMcpIsolationException(
                    $"Could not start '{codexPath} mcp list --json' to enumerate the launch's MCP servers.");

            // Read to end BEFORE WaitForExit to avoid a full-pipe deadlock on large output.
            stdout = process.StandardOutput.ReadToEnd();
            stderr = process.StandardError.ReadToEnd();

            if (!process.WaitForExit(TimeoutMs)) {
                try { ProcessTree.Kill(process); } catch { /* best-effort */ }

                throw new CodexReviewerMcpIsolationException(
                    $"'{codexPath} mcp list --json' timed out while enumerating the launch's MCP servers.");
            }

            exitCode = process.ExitCode;
        } catch (CodexReviewerMcpIsolationException) {
            throw;
        } catch (Exception ex) {
            throw new CodexReviewerMcpIsolationException(
                $"Failed to enumerate the launch's Codex MCP servers via '{codexPath} mcp list --json': {ex.Message}");
        }

        if (exitCode != 0) {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;

            throw new CodexReviewerMcpIsolationException(
                $"'{codexPath} mcp list --json' exited {exitCode} while enumerating the launch's MCP servers: {detail.Trim()}");
        }

        try {
            return ParseServers(stdout);
        } catch (CodexReviewerMcpIsolationException) {
            throw;
        } catch (Exception ex) {
            // Parse-time surprises must reach the orchestrator AS the isolation exception — its
            // launch-rejection catch filters on that type, and anything else would bypass the
            // fail-closed LaunchFailed cleanup path.
            throw new CodexReviewerMcpIsolationException(
                $"Could not interpret 'codex mcp list --json' output: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses the <c>codex mcp list --json</c> payload — a JSON array of
    /// <c>{ "name": string, "transport": { "url": string?, … }?, … }</c> objects — into the list of
    /// servers. Pure and side-effect free (unit-testable without the codex binary). Throws
    /// <see cref="CodexReviewerMcpIsolationException"/> when the payload isn't a JSON array or an
    /// element has no string <c>name</c>: an unparseable enumeration must fail closed, not silently
    /// drop servers. The transport url is best-effort (null when absent or non-string) — either
    /// value still yields a DISABLING override downstream, so it can shape but never bypass the
    /// isolation. A valid empty array (<c>[]</c>) returns an empty list.
    /// </summary>
    public static IReadOnlyList<InheritedMcpServer> ParseServers(string json) {
        JsonNode? root;

        try {
            root = JsonNode.Parse(json);
        } catch (Exception ex) {
            throw new CodexReviewerMcpIsolationException(
                $"Could not parse 'codex mcp list --json' output as JSON: {ex.Message}");
        }

        if (root is not JsonArray array) {
            throw new CodexReviewerMcpIsolationException(
                "'codex mcp list --json' output was not a JSON array.");
        }

        var servers = new List<InheritedMcpServer>(array.Count);

        foreach (var element in array) {
            // Shape-check BEFORE any string indexer: JsonNode's indexer THROWS on a non-object
            // node, and an unwrapped exception type would escape the
            // CodexReviewerMcpIsolationException contract the orchestrator's fail-closed
            // launch-rejection path catches.
            if (element is not JsonObject entry ||
                entry["name"] is not JsonValue nameNode ||
                !nameNode.TryGetValue<string>(out var name) ||
                string.IsNullOrEmpty(name)) {
                throw new CodexReviewerMcpIsolationException(
                    "'codex mcp list --json' returned an MCP server entry with no usable name.");
            }

            var url = entry["transport"] is JsonObject transport &&
                      transport["url"] is JsonValue urlNode &&
                      urlNode.TryGetValue<string>(out var value) &&
                      !string.IsNullOrEmpty(value)
                ? value
                : null;

            servers.Add(new(name, url));
        }

        return servers;
    }
}

/// <summary>One effective MCP server a spawned Codex session would inherit. <see cref="Url"/> is the
/// transport url for a url-based (streamable_http) server, null for stdio/transport-less ones — it
/// selects the shape of the disabling override in <see cref="CodexLauncher"/>.</summary>
internal readonly record struct InheritedMcpServer(string Name, string? Url = null);
