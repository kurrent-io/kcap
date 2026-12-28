namespace Capacitor.Client;

/// <summary>The next-work targets a launch can carry: work items and loose ends, whose launch the server claims and
/// attaches.</summary>
public static class NextWorkTargets {
    public const string WorkItemPrefix = "wi:";
    public const string LooseEndPrefix = "le:";

    static readonly HashSet<string> RefusalCodes = new(StringComparer.Ordinal) {
        "target_not_launchable", "target_not_visible", "repo_unknown", "no_matching_daemon", "requested_checkout_unavailable",
        "vendor_not_offered", "model_invalid", "already_in_progress", "loose_end_claims_unavailable", "daemon_at_capacity", "failed",
    };

    public static bool IsLaunchTarget(string? key) =>
        key is not null && (key.StartsWith(WorkItemPrefix, StringComparison.Ordinal) || key.StartsWith(LooseEndPrefix, StringComparison.Ordinal));

    /// <summary>The code of the hub's refusal of a launch carrying a next-work target, which reads
    /// <c>code: sentence</c>; null for any other refusal.</summary>
    public static (string Code, string Sentence)? Refusal(string reason) {
        reason = LaunchFailureReasons.WithoutHubLead(reason);
        var colon = reason.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 && RefusalCodes.Contains(reason[..colon]) ? (reason[..colon], reason[(colon + 2)..]) : null;
    }
}
