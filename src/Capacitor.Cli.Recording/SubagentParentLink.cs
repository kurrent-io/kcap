using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Kiro;

namespace Capacitor.Cli.Recording;

/// <summary>
/// Links a subagent recorded as a session of its own to the session that spawned it, for a vendor whose hooks cannot
/// name the parent in time. The server adopts only once both sessions are recorded, so the link is retried until it
/// lands, is refused, or the session has been recorded for <see cref="LookFor"/>; the final drain tries once more.
/// </summary>
internal sealed class SubagentParentLink(Func<string?> findParent, TimeProvider time) {
    /// <summary>Crew names a sub-agent's session in its state file seconds after the sub-agent's first hook.</summary>
    public static readonly TimeSpan LookFor = TimeSpan.FromMinutes(5);

    static readonly TimeSpan RetryGap = TimeSpan.FromSeconds(5);

    readonly DateTimeOffset _until = time.GetUtcNow() + LookFor;

    DateTimeOffset _next = DateTimeOffset.MinValue;
    string?        _parent;
    bool           _settled;

    public static SubagentParentLink? For(RecordingSource source, HarnessRegistry harnesses, TimeProvider time) {
        if (source.AgentId is not null) return null;

        switch (source.Vendor) {
            case "cursor": {
                var parent = CursorSubagentTranscript.ParentOf(source.TranscriptPath, source.SessionId);

                return parent is null ? null : new(() => parent, time);
            }
            case "kiro": {
                var kiro = harnesses.Of<KiroHarness>();

                return kiro.Crew.IsPresent()
                    ? new(() => KiroCrewParentResolver.ParentOf(kiro.Crew, kiro.Paths.SessionsDir, source.SessionId), time)
                    : null;
            }
            default: return null;
        }
    }

    /// <summary>Tries the link if it is due. <paramref name="lastChance"/> is the time left before the recorder stops,
    /// given only for the final attempt, which is made whenever it is due or not.</summary>
    public async Task TryAsync(SubagentScanContext context, string sessionId, TimeSpan? lastChance, CancellationToken ct) {
        var now   = time.GetUtcNow();
        var final = lastChance is not null;
        if (_settled || (!final && (now < _next || now >= _until)) || lastChance <= TimeSpan.Zero) return;

        _next = now + RetryGap;

        try {
            _parent ??= findParent();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            context.Log($"subagent parent lookup failed for {sessionId}: {ex.Message}");
        }

        if (_parent is null) return;

        switch (await context.PostSubagentLinkAsync(sessionId, _parent, lastChance ?? RetryGap, ct)) {
            case SubagentLinkOutcome.Linked:
                context.Log($"Linked to parent session {_parent}");
                _settled = true;
                break;
            case SubagentLinkOutcome.Refused:
                context.Log($"Server refused the link to parent session {_parent}");
                _settled = true;
                break;
            case SubagentLinkOutcome.NotYet when final || now >= _until:
                context.Log($"Gave up linking to parent session {_parent}: not recorded yet");
                break;
        }
    }
}
