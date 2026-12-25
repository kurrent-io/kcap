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

        var changes   = use.Result?.Details?.AppliedChanges?.Items;
        var changed   = changes?.Select(c => c.Path).Distinct(StringComparer.Ordinal).ToList();
        var isRefused = state is ToolRowState.Failed or ToolRowState.Denied or ToolRowState.Cancelled;
        // A finished edit says what its result says it changed, and one that cannot be said to have changed anything was tried.
        var isEdit    = phrase.Category == ToolRowCategory.Edit && !isRefused && state != ToolRowState.Pending;
        var tried     = isEdit && !IsDone(state, phrase.Category, changed);
        var confirmed = isEdit && !tried ? changed : null;
        var target    = isRefused && phrase.Files > 1    ? $"{phrase.Target} requested"
                      : confirmed is [var only]           ? only
                      : confirmed is { Count: > 1 } many  ? $"{many.Count} files"
                                                          : phrase.Target ?? (isRefused ? null : phrase.Alone);

        return new(use.Key, state, phrase.Category) {
            Verb = state switch {
                ToolRowState.Pending         => phrase.Running,
                ToolRowState.Failed          => $"{phrase.Noun} failed",
                ToolRowState.Denied          => $"{phrase.Noun} denied",
                ToolRowState.Cancelled       => $"{phrase.Noun} cancelled",
                _ when tried                 => $"Tried to {phrase.Noun.ToLowerInvariant()}",
                _ when confirmed is not null => ToolPhrases.Change(changes!.Select(c => c.Op)).Past,
                _                            => phrase.Past,
            },
            Target      = target,
            Mechanism   = Mechanism(call, use.Endpoint, phrase),
            Note        = Note(use, state),
            IsByUser    = call?.Invocation?.Actor == ToolTerms.Actor.User,
            IsPartial   = call?.Invocation?.Partial == true || use.Result?.Details?.Partial == true,
            IsUnmatched = use.Gap != ToolUseGap.None,
            McpGroup    = use.Endpoint?.GroupKey,
            Files       = call is null ? [] : [.. call.Operations.Select(File).OfType<string>().Distinct(StringComparer.Ordinal)],
            Changed     = changed,
            Parent      = use.Parent,
            Sections    = ToolSections.Of(use, limits ?? ToolViewLimits.Default),
        };
    }

    /// One line for a run of rows: what they did by category, in the order each first appears, then how many did not work or
    /// have no result. A category in which nothing was done says what is being done, or else what was tried.
    public static string Summarize(IReadOnlyList<ToolView> rows) {
        var parts = rows.GroupBy(r => r.Category).Select(g => Phrase(g.Key, [.. g])).ToList();
        for (var i = 1; i < parts.Count; i++) parts[i] = char.ToLowerInvariant(parts[i][0]) + parts[i][1..];

        (string Word, int Count)[] counts = [
            ("running", rows.GroupBy(r => r.Category).Where(g => g.Any(IsDone)).Sum(g => g.Count(r => r.State == ToolRowState.Pending))),
            ("failed", rows.Count(r => r.State == ToolRowState.Failed)),
            ("denied", rows.Count(r => r.State == ToolRowState.Denied)),
            ("cancelled", rows.Count(r => r.State == ToolRowState.Cancelled)),
            ("without a result", rows.Count(r => r.State is ToolRowState.Missing or ToolRowState.Unavailable)),
        ];
        return string.Join(" · ", counts
            .Where(e => e.Count > 0)
            .Select(e => $"{e.Count} {e.Word}")
            .Prepend(string.Join(", ", parts)));
    }

    static string Phrase(ToolRowCategory category, IReadOnlyList<ToolView> rows) {
        var done    = rows.Where(IsDone).ToList();
        var running = rows.Where(r => r.State == ToolRowState.Pending).ToList();
        var told    = done.Count > 0 ? done : running.Count > 0 ? running : rows;
        var calls   = told.Count;
        var files   = Math.Max(1, told.SelectMany(r => done.Count > 0 ? r.Changed ?? r.Files : r.Files).Distinct(StringComparer.Ordinal).Count());

        return category switch {
            ToolRowCategory.Read      => Count(Verb("Read", "Reading", "read"), files, "a file", "files"),
            ToolRowCategory.Edit      => Count(Verb("Edited", "Editing", "edit"), files, "a file", "files"),
            ToolRowCategory.Command   => Count(Verb("Ran", "Running", "run"), calls, "a command", "commands"),
            ToolRowCategory.Search    => Verb("Searched", "Searching", "search") + " files",
            ToolRowCategory.WebSearch => Verb("Searched", "Searching", "search") + " the web",
            ToolRowCategory.Fetch     => Count(Verb("Fetched", "Fetching", "fetch"), calls, "a page", "pages"),
            ToolRowCategory.Skill     => Count(Verb("Requested", "Requesting", "request"), calls, "a skill", "skills"),
            ToolRowCategory.Agent     => Verb("Worked", "Working", "work") + " with agents",
            ToolRowCategory.Plan      => Verb("Updated", "Updating", "update") + " the plan",
            ToolRowCategory.Question  => Count(Verb("Asked", "Asking", "ask"), calls, "a question", "questions"),
            _                         => Count(Verb("Called", "Calling", "call"), calls, "a tool", "tools"),
        };

        string Verb(string past, string present, string plain) => done.Count > 0 ? past : running.Count > 0 ? present : $"Tried to {plain}";
    }

    /// A change the result confirms was made however the call ended; an edit whose result names none was made only if it
    /// succeeded. A command or a tool that failed still ran.
    static bool IsDone(ToolView row) => IsDone(row.State, row.Category, row.Changed);

    static bool IsDone(ToolRowState state, ToolRowCategory category, IReadOnlyList<string>? changed) => state switch {
        _ when changed is { } confirmed && (confirmed.Count > 0 || category == ToolRowCategory.Edit) => confirmed.Count > 0,
        ToolRowState.Failed                          => category is ToolRowCategory.Command or ToolRowCategory.Mcp or ToolRowCategory.Other,
        ToolRowState.Denied or ToolRowState.Cancelled or ToolRowState.Pending => false,
        ToolRowState.Succeeded                       => true,
        _                                            => category != ToolRowCategory.Edit,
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
