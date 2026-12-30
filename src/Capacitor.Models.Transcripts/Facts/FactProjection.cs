using Capacitor.Models.Transcripts.Harness.Antigravity;
using Capacitor.Models.Transcripts.Harness.Claude;
using Capacitor.Models.Transcripts.Harness.Codex;
using Capacitor.Models.Transcripts.Harness.Kiro;
using Capacitor.Models.Transcripts.Harness.OpenCode;

namespace Capacitor.Models.Transcripts.Facts;

/// The one registration site: a vendor's fact projections live under Harness/&lt;Vendor&gt;/ and are named here, nowhere
/// else.
public static class FactProjection {
    /// For a vendor's own transcript. Null when it has no fact projection.
    public static IFactProjection? For(string vendor) => vendor.ToLowerInvariant() switch {
        "antigravity" => AntigravityFacts.Instance,
        "claude"      => ClaudeFacts.Instance,
        "codex"       => CodexFacts.Instance,
        "kiro"        => KiroFacts.Instance,
        "opencode"    => OpenCodeFacts.Instance,
        _             => null,
    };

    /// For what a vendor's process reports to the daemon that hosts it: the app server's notifications or the engine's
    /// updates. Its ids are not the transcript's, so one session takes its facts from one of the two, never both.
    public static IFactProjection? ForHosted(string vendor) => vendor.ToLowerInvariant() switch {
        "antigravity" => AntigravityEngineFacts.Instance,
        "codex"       => CodexHostedFacts.Instance,
        _             => null,
    };
}
