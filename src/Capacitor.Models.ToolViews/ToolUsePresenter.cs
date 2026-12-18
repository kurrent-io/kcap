using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.ToolViews;

/// Words and orders a tool use for every client. It reads nothing but the use it is given, whose text must already be
/// what the reader may see.
public static class ToolUsePresenter {
    public static ToolView Present(ToolUse use, ToolViewLimits? limits = null) {
        var state  = State(use);
        var call   = use.Call;
        var phrase = call is null ? new(ToolRowCategory.Other, "Result with no recorded call", "Result with no recorded call", "Unmatched call") : ToolPhrases.Of(call, use.Endpoint);

        var isRefused = state is ToolRowState.Failed or ToolRowState.Denied or ToolRowState.Cancelled;
        var target    = isRefused && phrase.Files > 1 ? $"{phrase.Target} requested" : phrase.Target ?? (isRefused ? null : phrase.Alone);

        return new(use.Key, state, phrase.Category) {
            Verb = state switch {
                ToolRowState.Pending   => phrase.Running,
                ToolRowState.Failed    => $"{phrase.Noun} failed",
                ToolRowState.Denied    => $"{phrase.Noun} denied",
                ToolRowState.Cancelled => $"{phrase.Noun} cancelled",
                _                      => phrase.Past,
            },
            Target      = target,
            Mechanism   = Mechanism(call, use.Endpoint, phrase),
            Note        = Note(use, state),
            IsByUser    = call?.Invocation?.Actor == ToolTerms.Actor.User,
            IsPartial   = call?.Invocation?.Partial == true || use.Result?.Details?.Partial == true,
            IsUnmatched = use.Gap != ToolUseGap.None,
            McpGroup    = use.Endpoint?.GroupKey,
            Files       = call is null ? [] : [.. call.Operations.Select(File).OfType<string>().Distinct(StringComparer.Ordinal)],
            Parent      = use.Parent,
            Sections    = ToolSections.Of(use, limits ?? ToolViewLimits.Default),
        };
    }

    /// One line for a run of rows: what they did by category, in the order each first appears, and how many did not work.
    public static string Summarize(IReadOnlyList<ToolView> rows) {
        var parts = rows.GroupBy(r => r.Category).Select(g => Phrase(g.Key, g.Count(), g.SelectMany(r => r.Files).Distinct(StringComparer.Ordinal).Count())).ToList();
        for (var i = 1; i < parts.Count; i++) parts[i] = char.ToLowerInvariant(parts[i][0]) + parts[i][1..];

        var line   = string.Join(", ", parts);
        var failed = rows.Count(r => r.State == ToolRowState.Failed);
        return failed == 0 ? line : $"{line} · {failed} failed";
    }

    static string Phrase(ToolRowCategory category, int calls, int files) => category switch {
        ToolRowCategory.Read      => Count("Read", Math.Max(files, 1), "a file", "files"),
        ToolRowCategory.Edit      => Count("Edited", Math.Max(files, 1), "a file", "files"),
        ToolRowCategory.Command   => Count("Ran", calls, "a command", "commands"),
        ToolRowCategory.Search    => "Searched files",
        ToolRowCategory.WebSearch => "Searched the web",
        ToolRowCategory.Fetch     => Count("Fetched", calls, "a page", "pages"),
        ToolRowCategory.Skill     => Count("Requested", calls, "a skill", "skills"),
        ToolRowCategory.Agent     => "Worked with agents",
        ToolRowCategory.Plan      => "Updated the plan",
        ToolRowCategory.Question  => Count("Asked", calls, "a question", "questions"),
        _                         => Count("Called", calls, "a tool", "tools"),
    };

    static string Count(string verb, int count, string one, string many) => count == 1 ? $"{verb} {one}" : $"{verb} {count} {many}";

    static ToolRowState State(ToolUse use) => use.State switch {
        ToolUseState.Pending     => ToolRowState.Pending,
        ToolUseState.Missing     => ToolRowState.Missing,
        ToolUseState.Unavailable => ToolRowState.Unavailable,
        _ => use.Result?.Outcome switch {
            ToolTerms.Outcome.Succeeded => ToolRowState.Succeeded,
            ToolTerms.Outcome.Failed    => ToolRowState.Failed,
            ToolTerms.Outcome.Denied    => ToolRowState.Denied,
            ToolTerms.Outcome.Cancelled => ToolRowState.Cancelled,
            _                           => ToolRowState.Unknown,
        },
    };

    static string? Note(ToolUse use, ToolRowState state) => state switch {
        ToolRowState.Missing     => "No final result recorded",
        ToolRowState.Unavailable => "Result unavailable",
        ToolRowState.Unknown     => use.Result?.Outcome is { } word and not ToolTerms.Outcome.Unknown ? $"outcome: {word}" : "outcome unknown",
        _                        => null,
    };

    static string? Mechanism(ToolCallInfo? call, ToolEndpoint? endpoint, ToolPhrase phrase) => call?.Invocation?.Via switch {
        ToolTerms.Via.Shell                                          => call.Invocation.Language == "powershell" ? "PowerShell" : "shell",
        _ when endpoint is not null && phrase.Category != ToolRowCategory.Mcp => ToolPhrases.Name(endpoint.Endpoint),
        _                                                            => null,
    };

    static string? File(ToolOperation operation) => operation.TargetCase switch {
        ToolOperation.TargetOneofCase.FileRead   => operation.FileRead.Path,
        ToolOperation.TargetOneofCase.FileChange => operation.FileChange.Path,
        ToolOperation.TargetOneofCase.MediaPath  => operation.MediaPath,
        _                                        => null,
    };
}
