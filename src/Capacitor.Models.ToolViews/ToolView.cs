using Capacitor.Models.Transcripts.Replay;

namespace Capacitor.Models.ToolViews;

/// One tool use as every client shows it. A client lays it out; it never reads the vendor's arguments to choose a word.
public sealed record ToolView(ToolUseKey Key, ToolRowState State, ToolRowCategory Category) {
    /// The row's lead, such as "Read" or "Edit denied".
    public required string Verb { get; init; }

    /// What it was about, such as a path, a query or an endpoint. Plain text from the recording.
    public string? Target { get; init; }

    /// How it was done when that is not the harness's own tool, such as "shell".
    public string? Mechanism { get; init; }

    /// What the verb cannot say, such as "outcome unknown".
    public string? Note { get; init; }

    /// The user ran it, not the agent.
    public bool IsByUser { get; init; }

    /// The recording left out part of the request or the result.
    public bool IsPartial { get; init; }

    /// A call and a result that may belong together could not be paired.
    public bool IsUnmatched { get; init; }

    /// The same endpoint under any of its names; null when that is not established.
    public string? McpGroup { get; init; }

    /// The files it asked for, each once.
    public IReadOnlyList<string> Files { get; init; } = [];

    /// The files the result says it changed; null when the result does not say.
    public IReadOnlyList<string>? Changed { get; init; }

    /// The call this one ran inside.
    public ToolUseKey? Parent { get; init; }

    public IReadOnlyList<ToolSection> Sections { get; init; } = [];

    /// The whole line as text. A failure leads with what failed, so its target comes after a separator.
    public string Title {
        get {
            var isNamed = State is ToolRowState.Failed or ToolRowState.Denied or ToolRowState.Cancelled;
            var lead    = Target is null ? Verb : isNamed ? $"{Verb} · {Target}" : $"{Verb} {Target}";
            return string.Join(" · ", ((string?[])[lead, Mechanism, Note]).OfType<string>());
        }
    }
}
