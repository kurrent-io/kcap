using System.Globalization;
using System.Text.RegularExpressions;

namespace Capacitor.Cli.Core.RepoEvidence;

/// <summary>
/// One watcher's record of the <c>gh pr create</c> runs its transcript shows, fed by its vendor's
/// <see cref="ICreatedPullRequestAdapter"/>. A run counts as creating a PR only when it succeeded and the last
/// non-empty line of its output is exactly one github.com PR URL, of the <c>--repo</c> it named if it named one.
/// That turns away gh's "already exists" (a failure), a <c>--dry-run</c>, and a URL the agent only wrote in prose.
/// A create piped through <c>tail</c> or <c>head</c> succeeds whatever gh did, so its output must also not say
/// "already exists"; the matcher only lets through a filter that keeps that line in view.
/// </summary>
public sealed partial class CreatedPullRequestEvidence(int capacity = 16) {
    readonly Dictionary<string, (string? Repo, bool Filtered)> _pending = new(StringComparer.Ordinal);
    readonly List<string>                _order   = [];
    readonly List<FoundPullRequest>      _found   = [];

    readonly Dictionary<string, DateTimeOffset>             _running = new(StringComparer.Ordinal);
    readonly List<(DateTimeOffset From, DateTimeOffset To)> _ran     = [];
    readonly HashSet<string>                                _named   = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a call still waits for its result; an adapter can skip parsing results until one does.</summary>
    public bool HasPending => _pending.Count > 0;

    /// <summary>A tool call whose result arrives in a later record. Only a <c>gh pr create</c> is kept, and only
    /// the newest <c>capacity</c> of those.</summary>
    public void Call(string callId, string command) {
        if (_pending.ContainsKey(callId) || !PrCreateCommand.TryMatch(command, out var repo, out var filtered)) return;

        if (_order.Count >= capacity) {
            _pending.Remove(_order[0]);
            _order.RemoveAt(0);
        }

        _pending[callId] = (repo, filtered);
        _order.Add(callId);
    }

    /// <summary>The result of a call <see cref="Call"/> saw. Any other call's result is ignored.</summary>
    public void Result(string callId, string? output, bool succeeded) {
        if (!_pending.Remove(callId, out var create)) return;

        _order.Remove(callId);
        if (succeeded) Accept(callId, output, create.Repo, create.Filtered);
    }

    /// <summary>A call that returned before its command finished: its result arrives later under
    /// <paramref name="laterId"/>, such as the shell id a later read of that shell names.</summary>
    public void Continue(string callId, string laterId) {
        if (!_pending.Remove(callId, out var create)) return;

        _order.Remove(callId);
        _order.Remove(laterId);
        _pending[laterId] = create;
        _order.Add(laterId);
    }

    /// <summary>A record that carries a command and its result together.</summary>
    public void Completed(string? callId, string command, string? output, bool succeeded) {
        if (succeeded && PrCreateCommand.TryMatch(command, out var repo, out var filtered)) Accept(callId, output, repo, filtered);
    }

    /// <summary>A PR the harness itself records as created.</summary>
    public void Created(CreatedPullRequest pr, string? callId) => _found.Add(new(pr, callId));

    /// <summary>Whether a command <see cref="CreateStarted"/> saw has not ended yet.</summary>
    public bool HasRunningCreate => _running.Count > 0;

    /// <summary>Whether any command that may have created a PR has run, without which a named PR is ignored.</summary>
    public bool RanCreate => _ran.Count > 0;

    /// <summary>A command that mentions <c>gh pr create</c> anywhere, however it hides the output.</summary>
    public void CreateStarted(string callId, DateTimeOffset at) => _running[callId] = at;

    public void CreateEnded(string callId, DateTimeOffset at) {
        if (_running.Remove(callId, out var from)) _ran.Add((from, at));
    }

    /// <summary>Whether <paramref name="created"/> falls while one of those commands ran. <paramref name="slack"/> applies
    /// only after its end: a PR made just before the start is another session's, which gh refuses to create again.
    /// GitHub gives whole seconds, so the second the command started in counts.</summary>
    public bool RanCreateAt(DateTimeOffset created, TimeSpan slack) => _ran.Exists(r => created.AddSeconds(1) > r.From && created <= r.To + slack);

    /// <summary>The PR URLs in an agent's reply. Each is found once: a PR that already existed when first named cannot
    /// be the work of a later command.</summary>
    public void Named(string reply) {
        if (!RanCreate) return;

        foreach (Match match in NamedPullRequestUrl().Matches(reply)) {
            if (_named.Add(match.Value) && ToPullRequest(match) is { } pr) _found.Add(new(pr with { NamedInReply = true }, null));
        }
    }

    /// <summary>The PRs found since the last call.</summary>
    public IReadOnlyList<FoundPullRequest> Drain() {
        if (_found.Count == 0) return [];

        var found = _found.ToArray();
        _found.Clear();
        return found;
    }

    void Accept(string? callId, string? output, string? repo, bool filtered) {
        if (LastLinePullRequest(output) is not { } pr) return;
        if (filtered && output!.Contains("already exists", StringComparison.OrdinalIgnoreCase)) return;
        if (repo is not null && !PrCreateCommand.RepoMatches(repo, pr.Owner, pr.RepoName)) return;

        _found.Add(new(pr, callId));
    }

    static CreatedPullRequest? LastLinePullRequest(string? output) {
        if (string.IsNullOrEmpty(output)) return null;

        var span = output.AsSpan().TrimEnd();
        var line = span[(span.LastIndexOf('\n') + 1)..].Trim();

        return PullRequestUrl().Match(line.ToString()) is { Success: true } match ? ToPullRequest(match) : null;
    }

    static CreatedPullRequest? ToPullRequest(Match match) =>
        int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? new(match.Groups["owner"].Value, match.Groups["repo"].Value, number, match.Value)
            : null;

    const string UrlPattern = @"https://github\.com/(?<owner>[A-Za-z0-9][A-Za-z0-9-]*)/(?<repo>[A-Za-z0-9._-]+)/pull/(?<number>[1-9][0-9]*)";

    [GeneratedRegex("^" + UrlPattern + "$", RegexOptions.IgnoreCase)]
    private static partial Regex PullRequestUrl();

    [GeneratedRegex(UrlPattern + @"\b", RegexOptions.IgnoreCase)]
    private static partial Regex NamedPullRequestUrl();
}
