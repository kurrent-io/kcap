namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>The coding agent behind a session, by the vendor ids a daemon advertises.</summary>
public enum AgentVendor { Claude, Codex, Cursor, Copilot, Gemini, Kiro, Pi, OpenCode, Antigravity, MistralVibe, Grok, Muse, Other }

public static class AgentVendorIds {
    public static string Wire(this AgentVendor vendor) => vendor switch {
        AgentVendor.Claude      => "claude",
        AgentVendor.Codex       => "codex",
        AgentVendor.Cursor      => "cursor",
        AgentVendor.Copilot     => "copilot",
        AgentVendor.Gemini      => "gemini",
        AgentVendor.Kiro        => "kiro",
        AgentVendor.Pi          => "pi",
        AgentVendor.OpenCode    => "opencode",
        AgentVendor.Antigravity => "antigravity",
        AgentVendor.MistralVibe => "mistral-vibe",
        AgentVendor.Grok        => "grok",
        AgentVendor.Muse        => "muse",
        _                       => "other",
    };

    /// <summary>The vendor a row names, or <see cref="AgentVendor.Other"/> for one outside the list.</summary>
    public static AgentVendor FromId(string? id) =>
        Enum.GetValues<AgentVendor>().FirstOrDefault(v => v != AgentVendor.Other && v.Wire() == id, AgentVendor.Other);
}
