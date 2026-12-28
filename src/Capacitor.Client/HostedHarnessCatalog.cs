using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;

namespace Capacitor.Client;

public sealed record HarnessOption(string Vendor, string Label, string TransportFamily, bool Available);

/// One curated model suggestion for the combined harness+model picker. Slug is what the wire
/// carries verbatim; Label is the picker's friendly name.
/// Efforts null means the catalog does not say which levels the model takes.
public sealed record ModelChoice(string Slug, string Label, IReadOnlyList<string>? Efforts = null);

public sealed record PermissionModeChoice(string Token, string Label);

/// The picker's vendor list. Availability comes from what the daemon advertises
/// (DaemonInfoDto.SupportedVendors), never from a version check — a vendor auto-update must not
/// silently withdraw a harness. A vendor the daemon advertises but this build has never heard of
/// is still offered, listed under its raw token: the daemon is the authority on what it can host.
public static class HostedHarnessCatalog {
    // Transport family for each vendor: how the daemon hosts it (pty, acp, or rpc).
    // Vendors absent from this map default to "rpc" — which reads as "chat" in the picker, true or
    // not, so HostedHarnessCatalogTests pins every harness Core knows to an entry here. The fallback
    // stays for a vendor only the DAEMON knows about; it is not a licence to skip an entry when one
    // is added to Core.
    static readonly Dictionary<string, string> TransportFamilies = new(StringComparer.OrdinalIgnoreCase) {
        { "claude",      "pty" },
        { "codex",       "pty" },
        { "cursor",      "acp" },
        { "copilot",     "acp" },
        { "gemini",      "acp" },
        { "kiro",        "acp" },
        { "opencode",    "acp" },
        { "antigravity", "rpc" },
        { "pi",          "rpc" },
        { "mistral-vibe", "acp" },
        { "grok",        "acp" },
        { "muse",        "rpc" },
    };

    /// The vendors with an EXPLICIT family above — what the guard test reads, since Build's
    /// fallback makes an unmapped vendor indistinguishable from a mapped "rpc" one.
    internal static IReadOnlyCollection<string> MappedVendors => TransportFamilies.Keys;

    /// Harnesses listed only when a daemon advertises one: a daemon too old to host Mistral Vibe, Grok
    /// or Muse Code says nothing about it, so a daemon's silence must not offer them.
    static readonly HashSet<string> RecordingOnly = new(StringComparer.OrdinalIgnoreCase) { "mistral-vibe", "grok", "muse" };

    public static IReadOnlyList<HarnessOption> Build(string[]? supportedVendors) {
        // null = an older daemon that never sent the field: unknown, not empty.
        var advertised = supportedVendors is null
            ? null
            : new HashSet<string>(supportedVendors, StringComparer.OrdinalIgnoreCase);

        var options = new List<HarnessOption>();
        foreach (var entry in HarnessRegistry.Entries) {
            var listed = entry.Members.Select(id => id.VendorId)
                .Where(v => !RecordingOnly.Contains(v) || advertised?.Contains(v) == true)
                .ToList();
            if (listed.Count == 0) continue;

            // The entry launches the first member this daemon can host, so model lists and settings follow it.
            var vendor = listed.FirstOrDefault(v => advertised?.Contains(v) ?? true) ?? listed[0];
            options.Add(new HarnessOption(vendor, entry.Label, FamilyFor(vendor), advertised?.Contains(vendor) ?? true));
        }

        if (advertised is null) return options;

        var known = new HashSet<string>(HarnessRegistry.Identities.Select(i => i.VendorId), StringComparer.OrdinalIgnoreCase);
        foreach (var extra in supportedVendors!.Where(v => !known.Contains(v)).Distinct(StringComparer.OrdinalIgnoreCase))
            options.Add(new HarnessOption(extra, extra, "rpc", true));

        return options;
    }

    // Curated model suggestions per vendor — a hardcoded catalog, deliberately (T3 Code ships
    // Claude's exactly this way; it lists Codex's live from `codex app-server`, which our daemon
    // could do too once a model-list IPC exists). The picker always offers "vendor default" and a
    // typed custom id besides these, so catalog drift can never block a launch.
    static readonly Dictionary<string, ModelChoice[]> ModelChoices = new(StringComparer.OrdinalIgnoreCase) {
        ["claude"] = [
            new("claude-fable-5", "Claude Fable 5"),
            new("claude-opus-5", "Claude Opus 5"),
            new("claude-sonnet-5", "Claude Sonnet 5"),
            new("claude-haiku-4-5", "Claude Haiku 4.5"),
        ],
        ["codex"] = [
            new("gpt-5.6", "GPT-5.6"),
        ],
    };

    /// The curated suggestions for a vendor; empty for one without a list (picker then offers
    /// only the default + custom rows).
    public static IReadOnlyList<ModelChoice> ModelChoicesFor(string vendor) =>
        ModelChoices.TryGetValue(vendor, out var models) ? models : [];

    /// Chip wording for a model: its label in <paramref name="listed"/> (the vendor's list in the catalog
    /// of the machine that runs it), else in the curated list, else the raw id; "Default" for the ""
    /// sentinel (same word the effort/agent pickers use for "harness chooses"). A parameterized id such
    /// as <c>composer-2.5[fast=true]</c> that no list names exactly takes its base entry's label with the
    /// parameters after it, since Cursor lists base ids and reports the parameterized one it resolved.
    public static string ModelLabelFor(string vendor, string model, IReadOnlyList<ModelChoice>? listed = null) {
        if (string.IsNullOrWhiteSpace(model)) return EffortDefaultLabel;
        if (Find(model) is { } label) return label;
        var open = model.IndexOf('[');
        if (open > 0 && model.EndsWith(']') && Find(model[..open]) is { } baseLabel) {
            var parameters = model[(open + 1)..^1].Replace(",", ", ", StringComparison.Ordinal);
            return parameters.Length == 0 ? baseLabel : $"{baseLabel} ({parameters})";
        }
        return model;

        string? Find(string id) => Listed(listed, id) ?? Listed(ModelChoicesFor(vendor), id);

        static string? Listed(IReadOnlyList<ModelChoice>? models, string id) =>
            models?.FirstOrDefault(m => string.Equals(m.Slug, id, StringComparison.OrdinalIgnoreCase))?.Label;
    }

    /// The effort ladder the daemon passes through verbatim (codex maps max→xhigh itself); the
    /// picker's Default entry (null on the wire) hands the choice back to the harness. Lives here
    /// beside the model catalog so the launch vocabularies have one authority.
    public static readonly IReadOnlyList<string> EffortLadder = ["low", "medium", "high", "xhigh", "max"];

    /// The levels to offer for a model: the ones <paramref name="listed"/> names for it, else the whole ladder.
    /// An effort-suffixed id the list does not hold takes its base entry's levels.
    public static IReadOnlyList<string> EffortsFor(IReadOnlyList<ModelChoice> listed, string model) {
        var entry = Find(model);
        if (entry is null && EffortLadder.FirstOrDefault(level => model.EndsWith($"-{level}", StringComparison.Ordinal)) is { } suffix)
            entry = Find(model[..^(suffix.Length + 1)]);
        return entry?.Efforts ?? EffortLadder;

        ModelChoice? Find(string id) => listed.FirstOrDefault(m => string.Equals(m.Slug, id, StringComparison.Ordinal));
    }

    /// Shared chip/flyout word for "omit from the wire — let the harness decide". Not "Auto":
    /// that label is Claude's permission mode, a different control.
    public const string EffortDefaultLabel = "Default";

    /// Sentence-case display for an effort wire token; unknown tokens pass through unchanged.
    public static string EffortLabelFor(string? token) => token switch {
        null or "" => EffortDefaultLabel,
        "low"      => "Low",
        "medium"   => "Medium",
        "high"     => "High",
        "xhigh"    => "Extra high",
        "max"      => "Max",
        _          => token,
    };

    /// Claude permission modes, most → least prompting. Manual is the product default and is
    /// omitted from the launch payload (same "harness default" idea as Effort's Default); the
    /// rows below it are escalations, so the flyout keeps a separator after Manual.
    public static readonly IReadOnlyList<PermissionModeChoice> PermissionModes = [
        new(ClaudePermissionModes.Manual, "Manual"),
        new(ClaudePermissionModes.AcceptEdits, "Accept edits"),
        new(ClaudePermissionModes.Auto, "Auto"),
        new(ClaudePermissionModes.BypassPermissions, "Bypass permissions"),
    ];

    /// What a launch that names no mode sends. An absent flag lets the user's own Claude <c>permissions.defaultMode</c>
    /// decide, and that can be <c>auto</c>.
    public const string DefaultPermissionMode = ClaudePermissionModes.Manual;

    public static string PermissionModeLabelFor(string token) => LabelIn(PermissionModes, token);

    /// The daemon rejects a mode for any other vendor, so the chip is withheld rather than sent
    /// and refused.
    public static bool SupportsPermissionMode(string vendor) =>
        string.Equals(vendor, "claude", StringComparison.OrdinalIgnoreCase);

    /// Codex CLI sandbox tokens, most → least contained. The daemon accepts exactly these.
    public static readonly IReadOnlyList<PermissionModeChoice> CodexSandboxes = [
        new("read-only", "Read only"),
        new("workspace-write", "Workspace write"),
        new("danger-full-access", "Full access"),
    ];

    /// Codex CLI approval tokens, most → least prompting. The daemon rejects on-failure, so it is
    /// not offered. <see cref="CodexAutoApproval"/> is the launcher's own token, not Codex's: it
    /// launches on-request with Codex's auto-review deciding each request instead of the user.
    public static readonly IReadOnlyList<PermissionModeChoice> CodexApprovals = [
        new("untrusted", "Untrusted"),
        new("on-request", "On request"),
        new(CodexAutoApproval, "Auto"),
        new("never", "Never"),
    ];

    public const string CodexAutoApproval = "auto";

    /// What the daemon applies to an interactive owned-worktree launch that names no posture.
    public const string DefaultCodexSandbox = "workspace-write";
    public const string DefaultCodexApproval = "on-request";

    public static string CodexSandboxLabelFor(string token) => LabelIn(CodexSandboxes, token);

    public static string CodexApprovalLabelFor(string token) => LabelIn(CodexApprovals, token);

    static string LabelIn(IReadOnlyList<PermissionModeChoice> choices, string token) =>
        choices.FirstOrDefault(m => string.Equals(m.Token, token, StringComparison.Ordinal))?.Label ?? token;

    /// The daemon rejects a posture for any other vendor.
    public static bool SupportsCodexPosture(string vendor) =>
        string.Equals(vendor, "codex", StringComparison.OrdinalIgnoreCase);

    /// Null for any vendor that takes no mode. Manual is sent like any other mode: an absent flag
    /// lets the user's own Claude <c>permissions.defaultMode</c> decide, and that can be <c>auto</c>.
    public static string? PermissionModeFor(string vendor, string mode) =>
        SupportsPermissionMode(vendor) ? mode : null;

    /// Null for any vendor but codex, and for the daemon's own default pair, so an untouched
    /// launcher sends no posture and a daemon without posture support still accepts the launch.
    /// Both halves go together once either differs — the daemon rejects a partial posture.
    public static CodexLaunchPosture? CodexPostureFor(string vendor, string sandbox, string approval) =>
        !SupportsCodexPosture(vendor) ? null
      : string.Equals(approval, CodexAutoApproval, StringComparison.Ordinal)
            ? new CodexLaunchPosture(sandbox, DefaultCodexApproval, CodexApprovalsReviewers.AutoReview)
      : string.Equals(sandbox, DefaultCodexSandbox, StringComparison.Ordinal)
     && string.Equals(approval, DefaultCodexApproval, StringComparison.Ordinal)
            ? null
            : new CodexLaunchPosture(sandbox, approval);

    // Monograms and palette keys for vendor identity; status and selection colors stay off identity.
    static readonly Dictionary<string, (string Glyph, string BrushKey)> VendorTiles = new(StringComparer.OrdinalIgnoreCase) {
        ["claude"]      = ("✳", "KcapClaudeBrandBrush"),
        ["codex"]       = ("Cx", "KcapTextBrush"),
        ["cursor"]      = ("Cu", "KcapTextBrush"),
        ["copilot"]     = ("Cp", "KcapTextBrush"),
        ["gemini"]      = ("Ge", "KcapTextBrush"),
        ["kiro"]        = ("Ki", "KcapTextBrush"),
        ["opencode"]    = ("Oc", "KcapTextBrush"),
        ["antigravity"] = ("An", "KcapTextBrush"),
        ["pi"]          = ("π", "KcapTextBrush"),
        ["mistral-vibe"] = ("Mv", "KcapMistralBrandBrush"),
        ["muse-assistant"] = ("MA", "KcapMuseAssistantBrandBrush"),
        ["grok"]        = ("Gk", "KcapGrokBrandBrush"),
        ["grok-bot"]    = ("GB", "KcapGrokBrandBrush"),
        ["muse"]         = ("Mu", "KcapMuseBrandBrush"),
    };

    /// Glyph and palette key for a vendor token; an unmapped token gets its first letter in neutral grey
    /// (the daemon is the authority on what it can host — see Build's same rule).
    public static (string Glyph, string BrushKey) TileFor(string vendor) =>
        VendorTiles.TryGetValue(vendor, out var tile)
            ? tile
            : (vendor.Length > 0 ? vendor[..1].ToUpperInvariant() : "?", "KcapMutedBrush");

    /// Display label for a vendor token: the option's Label when the list carries one, the harness's
    /// own name when it does not (a harness listed only when advertised, such as a stored Mistral Vibe
    /// session's), and the raw token only for one this build has never heard of.
    public static string LabelFor(IReadOnlyList<HarnessOption> options, string vendor) =>
        options.FirstOrDefault(o => string.Equals(o.Vendor, vendor, StringComparison.OrdinalIgnoreCase))?.Label ?? LabelFor(vendor);

    /// The option that launches a vendor token: its own, else the one listing another member of its
    /// entry, so a remembered "cursor" lands on the entry while it launches "grok" and the other way round.
    public static HarnessOption? OptionFor(IReadOnlyList<HarnessOption> options, string? vendor) {
        if (vendor is null) return null;
        if (options.FirstOrDefault(o => string.Equals(o.Vendor, vendor, StringComparison.OrdinalIgnoreCase)) is { } own)
            return own;
        if (HarnessId.From(vendor.ToLowerInvariant()) is not { } id) return null;
        var entry = HarnessRegistry.EntryOf(id);
        return options.FirstOrDefault(o => HarnessId.From(o.Vendor.ToLowerInvariant()) is { } member && entry.Contains(member));
    }

    /// Display name for a vendor token with no option list in hand. An unknown token stays as given.
    public static string LabelFor(string vendor) =>
        HarnessRegistry.Identities.FirstOrDefault(i =>
            string.Equals(i.VendorId, vendor, StringComparison.OrdinalIgnoreCase))?.Name ?? vendor;

    public static string DescriptionFor(HarnessOption option) => option.TransportFamily switch {
        "pty" => "PTY · terminal + chat",
        "acp" => "ACP · chat",
        _     => "chat",
    };

    /// Family for a vendor token, unmapped defaulting to "rpc" — the shared seam so
    /// the workspace never duplicates the private map.
    public static string FamilyFor(string vendor) =>
        TransportFamilies.TryGetValue(vendor, out var family) ? family : "rpc";

    /// The Terminal-tab gate: the daemon's has_terminal when present, the vendor
    /// family guess when an older daemon sent null.
    public static bool ShowsTerminal(bool? hasTerminal, string vendor) =>
        hasTerminal ?? FamilyFor(vendor) == "pty";

    /// Header family, corrected: has_terminal=false cannot distinguish acp/rpc/
    /// app-server, so only a CONFLICTING pty guess is overridden (to generic chat);
    /// an already-non-PTY family is preserved.
    public static string EffectiveFamily(bool? hasTerminal, string vendor) {
        var family = FamilyFor(vendor);
        return hasTerminal == false && family == "pty" ? "rpc" : family;
    }

    /// The one source of the no-terminal wording, which the terminal pane carries as its state.
    /// Suffixed only when the family is reliably known: ACP is; the rpc/"chat" bucket also covers
    /// claude/codex/any unmapped vendor whose has_terminal came back false for a reason this build
    /// can't classify further, so it gets no family token at all rather than leaking "RPC" (an
    /// internal transport name, not a user-facing concept).
    public static string NoTerminalNote(bool? hasTerminal, string vendor) =>
        EffectiveFamily(hasTerminal, vendor) == "acp"
            ? "This session runs over ACP — no terminal to attach to."
            : "This session has no terminal.";
}
