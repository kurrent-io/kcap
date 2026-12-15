namespace Capacitor.Cli.SessionStartMemory;

internal static class SessionStartMemoryLifecyclePolicy {
    public static SessionMemoryLifecycleDecision Decide(SessionMemoryLifecycle lifecycle) {
        if (!lifecycle.ClassificationAuthoritative ||
            SessionStartMemoryIdentity.NormalizeSessionId(lifecycle.Harness, lifecycle.SessionId) is null ||
            lifecycle.Reason == SessionLifecycleReason.Unknown)
            return SessionMemoryLifecycleDecision.RetryLaterNoCommit;
        if (!lifecycle.IsTopLevel)
            return SessionMemoryLifecycleDecision.IneligibleNoCommit;
        // A compaction drops what the session was handed, so a lease it already spent must not withhold it.
        if (!lifecycle.HostKeepsContext || lifecycle.Reason == SessionLifecycleReason.Compact)
            return SessionMemoryLifecycleDecision.EligibleEveryStart;
        return lifecycle.CallbackMayRepeat
            ? SessionMemoryLifecycleDecision.EligibleWithLease
            : SessionMemoryLifecycleDecision.EligibleOneShot;
    }
}
