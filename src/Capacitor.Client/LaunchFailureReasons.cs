using System.Text.RegularExpressions;
using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// Reads the reasons a launch fails with: the daemon's and the server's own wording, which carry no code of their own.
public static partial class LaunchFailureReasons {
    public const string DeniedByOwner = "denied_by_owner";
    public const string AtCapacity = "at_capacity";
    public const string MissingBaseRef = "missing_base_ref";
    public const string Other = "other";

    /// What kind of failure a reason is: one of the codes above.
    public static string Code(string reason) {
        reason = WithoutHubLead(reason);
        if (reason.StartsWith(WireTokens.LaunchDeniedByOwnerPrefix, StringComparison.Ordinal)) return DeniedByOwner;
        if (IsAtCapacity(reason)) return AtCapacity;
        if (IsMissingBaseRef(reason)) return MissingBaseRef;
        return Other;
    }

    /// SignalR prefixes a hub's refusal with transport wording nobody has a use for.
    public static string WithoutHubLead(string reason) {
        const string lead = "HubException: ";
        var at = reason.IndexOf(lead, StringComparison.Ordinal);
        return at >= 0 && reason.StartsWith("An unexpected error occurred invoking '", StringComparison.Ordinal)
            ? reason[(at + lead.Length)..]
            : reason;
    }

    public static bool IsAtCapacity(string reason) =>
        DaemonFull().IsMatch(reason) || DaemonAtCapacity().IsMatch(reason) || reason.StartsWith("At max capacity (", StringComparison.Ordinal);

    /// A launch that failed because its base ref resolves nowhere, so the ref is not worth offering again.
    public static bool IsMissingBaseRef(string reason) =>
        reason.StartsWith("invalid_base_ref:", StringComparison.Ordinal) || MissingRemoteRef(reason) is not null;

    /// The ref named by a fetch origin could not serve: a branch it lacks, or a sha it will not hand out.
    public static string? MissingRemoteRef(string reason) {
        if (!reason.StartsWith("git fetch ", StringComparison.Ordinal)) return null;

        const string notFound = "couldn't find remote ref ";
        var at = reason.IndexOf(notFound, StringComparison.OrdinalIgnoreCase);
        if (at >= 0) return reason[(at + notFound.Length)..].Split('\n', 2)[0].Trim();

        if (!reason.Contains("not our ref", StringComparison.Ordinal)) return null;
        // "git fetch origin <ref>:<fetched-ref> failed: …" — the ref is the refspec's source.
        var refspec = reason.Split(' ').FirstOrDefault(word => word.Contains(':') && !word.EndsWith(':'));
        return refspec?.Split(':')[0];
    }

    [GeneratedRegex(@"^Daemon '(?<name>[^'\p{C}]+)' is full \((?<used>\d+) of (?<max>\d+) in use\)")]
    public static partial Regex DaemonFull();

    [GeneratedRegex(@"^Daemon '(?<name>[^'\p{C}\r\n]+)' is at capacity\.\z")]
    public static partial Regex DaemonAtCapacity();
}
