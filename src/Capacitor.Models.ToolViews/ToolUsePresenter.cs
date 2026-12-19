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
            Changed     = use.Result?.Details?.AppliedChanges is { } changes ? [.. changes.Items.Select(c => c.Path).Distinct(StringComparer.Ordinal)] : null,
            Parent      = use.Parent,
            Sections    = ToolSections.Of(use, limits ?? ToolViewLimits.Default),
        };
    }

    /// One line for a run of rows: what they did by category, in the order each first appears, and how many did not work.
    /// A category in which nothing was done says what was tried.
    public static string Summarize(IReadOnlyList<ToolView> rows) {
        var parts = rows.GroupBy(r => r.Category).Select(g => Phrase(g.Key, [.. g])).ToList();
        for (var i = 1; i < parts.Count; i++) parts[i] = char.ToLowerInvariant(parts[i][0]) + parts[i][1..];

        (ToolRowState State, string Word)[] endings = [(ToolRowState.Failed, "failed"), (ToolRowState.Denied, "denied"), (ToolRowState.Cancelled, "cancelled")];
        return string.Join(" · ", endings
            .Select(e => (e.Word, Count: rows.Count(r => r.State == e.State)))
            .Where(e => e.Count > 0)
            .Select(e => $"{e.Count} {e.Word}")
            .Prepend(string.Join(", ", parts)));
    }

    static string Phrase(ToolRowCategory category, IReadOnlyList<ToolView> rows) {
        var done   = rows.Where(IsDone).ToList();
        var isDone = done.Count > 0;
        var calls  = isDone ? done.Count : rows.Count;
        var files  = Math.Max(1, (isDone ? done.SelectMany(r => r.Changed ?? r.Files) : rows.SelectMany(r => r.Files)).Distinct(StringComparer.Ordinal).Count());

        return category switch {
            ToolRowCategory.Read      => Count(Verb("Read", "read"), files, "a file", "files"),
            ToolRowCategory.Edit      => Count(Verb("Edited", "edit"), files, "a file", "files"),
            ToolRowCategory.Command   => Count(Verb("Ran", "run"), calls, "a command", "commands"),
            ToolRowCategory.Search    => Verb("Searched", "search") + " files",
            ToolRowCategory.WebSearch => Verb("Searched", "search") + " the web",
            ToolRowCategory.Fetch     => Count(Verb("Fetched", "fetch"), calls, "a page", "pages"),
            ToolRowCategory.Skill     => Count(Verb("Requested", "request"), calls, "a skill", "skills"),
            ToolRowCategory.Agent     => Verb("Worked", "work") + " with agents",
            ToolRowCategory.Plan      => Verb("Updated", "update") + " the plan",
            ToolRowCategory.Question  => Count(Verb("Asked", "ask"), calls, "a question", "questions"),
            _                         => Count(Verb("Called", "call"), calls, "a tool", "tools"),
        };

        string Verb(string past, string plain) => isDone ? past : $"Tried to {plain}";
    }

    /// A change the result confirms was made however the call ended; an edit whose result names none was made only if it
    /// succeeded. A command or a tool that failed still ran.
    static bool IsDone(ToolView row) => row.State switch {
        _ when row.Changed is { } changed && (changed.Count > 0 || row.Category == ToolRowCategory.Edit) => changed.Count > 0,
        ToolRowState.Failed                          => row.Category is ToolRowCategory.Command or ToolRowCategory.Mcp or ToolRowCategory.Other,
        ToolRowState.Denied or ToolRowState.Cancelled => false,
        ToolRowState.Succeeded                       => true,
        _                                            => row.Category != ToolRowCategory.Edit,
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
