namespace Capacitor.Client;

public enum HeldMessageDecision { Approve, Reject, Withdraw }

public static class HeldMessageDecisionExtensions {
    public static string RouteSegment(this HeldMessageDecision decision) => decision switch {
        HeldMessageDecision.Approve => "approve",
        HeldMessageDecision.Reject => "reject",
        _ => "withdraw",
    };

    public static bool TryParse(string? segment, out HeldMessageDecision decision) {
        foreach (var candidate in Enum.GetValues<HeldMessageDecision>()) {
            if (candidate.RouteSegment() != segment) continue;

            decision = candidate;
            return true;
        }

        decision = default;
        return false;
    }
}
