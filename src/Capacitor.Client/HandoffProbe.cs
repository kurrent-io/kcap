using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// <summary>Where a hand-off's new session would start: the target the server's context names, and the daemon's probe of
/// this machine's checkouts for it. The answer is a code, which each client words its own way.</summary>
public static class HandoffProbe {
    public const string NoCheckout         = "no_checkout";
    public const string NotAllowed         = "not_allowed";
    public const string InvalidTarget      = "invalid_target";
    public const string CheckoutUnreadable = "checkout_unreadable";
    public const string ProbeFailed        = "probe_failed";
    public const string OriginSignIn       = "origin_sign_in";
    public const string OriginTimedOut     = "origin_timed_out";
    public const string OriginOffline      = "origin_offline";
    public const string OriginUnreadable   = "origin_unreadable";

    public sealed record Target(string? Branch, int? PullRequestNumber, bool HeadIsFork, string? HeadOwner, string? HeadRepo);

    /// <summary>What a probe sends, and the checkouts it may ask about, in order.</summary>
    public sealed record Plan(IReadOnlyList<string> Checkouts, string Owner, string Name, Target Target, IReadOnlyList<string>? Commits);

    /// <summary>A start, a checkout whose start only origin can name, or a refusal. <see cref="Checkout"/> is the
    /// checkout the answer is about, the refused one for <see cref="NotAllowed"/>. <see cref="FetchError"/> is git's
    /// own account of a failed read, for the log only: it spans lines and speaks of prompts nobody saw.</summary>
    public sealed record Verdict(
        string? Refusal, string? Checkout = null, HandoffLaunchStart? Start = null, string? Completeness = null,
        IReadOnlyList<string>? MissingCommits = null, bool NeedsOrigin = false, string? FetchError = null) {
        public bool OriginFailed => Refusal is OriginSignIn or OriginTimedOut or OriginOffline or OriginUnreadable;
    }

    /// <summary>A verified fork's head, or a head in the session's own repository; anything else, including a head the
    /// server could not classify, falls back to the recorded branch.</summary>
    public static Target TargetFor(HandoffContextDto context, string? recordedBranch) {
        if (context.PullRequest is { HeadRef: { Length: > 0 } headRef } pr) {
            if (pr is { HeadIsFork: true, HeadOwner: { Length: > 0 } forkOwner, HeadRepo: { Length: > 0 } forkRepo })
                return new(headRef, pr.Number, true, forkOwner, forkRepo);
            if (pr.HeadIsFork == false && SameRepository(pr, context))
                return new(headRef, pr.Number, false, null, null);
        }
        return new(recordedBranch, null, false, null, null);
    }

    /// <summary>A checkout the daemon refuses as the wrong repository or out of bounds may have a sibling it takes, so
    /// those two move on to the next; every other answer settles it.</summary>
    public static async Task<Verdict> ProbeAsync(
            Plan plan, bool localOnly, Func<HandoffProbeRequestDto, CancellationToken, Task<HandoffProbeReplyDto?>> probe,
            CancellationToken ct) {
        var target = plan.Target;
        Verdict? refused = null;
        foreach (var checkout in plan.Checkouts) {
            var request = new HandoffProbeRequestDto(
                checkout, plan.Owner, plan.Name, target.Branch, target.PullRequestNumber, target.HeadIsFork, target.HeadOwner,
                target.HeadRepo, plan.Commits, localOnly);
            HandoffProbeReplyDto? reply;
            try {
                reply = await probe(request, ct);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                reply = null;
            }

            switch (reply) {
                case { Refusal: HandoffRefusals.RepoMismatch }:
                    refused ??= new(NoCheckout, checkout);
                    continue;
                case { Refusal: HandoffRefusals.RepoNotAllowed }:
                    refused ??= new(NotAllowed, checkout);
                    continue;
                case { Refusal: not null }: return new(InvalidTarget, checkout);
                case { FetchError: { } detail }:
                    return new(localOnly ? CheckoutUnreadable : OriginFailure(detail), checkout, FetchError: detail);
                case { Start: { } start, Completeness: var completeness, MissingCommits: var missing }:
                    return new(null, checkout, start, completeness, missing);
                case { NeedsOrigin: true } when localOnly:
                    return new(null, checkout, NeedsOrigin: true);
                default: return new(ProbeFailed, checkout);
            }
        }
        return refused ?? new(NoCheckout);
    }

    /// <summary>What git's stderr for a failed read of origin says went wrong.</summary>
    public static string OriginFailure(string? detail) {
        var text = detail ?? "";
        if (OriginSignInMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))) return OriginSignIn;
        if (text.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return OriginTimedOut;
        if (OriginNetworkMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))) return OriginOffline;
        return OriginUnreadable;
    }

    static bool SameRepository(HandoffPullRequestDto pr, HandoffContextDto context) =>
        (pr.HeadOwner is null || string.Equals(pr.HeadOwner, context.RepoOwner, StringComparison.OrdinalIgnoreCase))
     && (pr.HeadRepo is null || string.Equals(pr.HeadRepo, context.RepoName, StringComparison.OrdinalIgnoreCase));

    static readonly string[] OriginSignInMarkers = [
        "authentication failed", "could not read username", "could not read password", "terminal prompts disabled",
        "cannot prompt", "permission denied", "repository not found", "invalid username or password",
        "returned error: 401", "returned error: 403",
    ];

    static readonly string[] OriginNetworkMarkers = [
        "could not resolve host", "failed to connect", "connection refused", "network is unreachable", "no route to host",
        "unable to access", "connection reset",
    ];
}
