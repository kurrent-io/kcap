using System.Globalization;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Models.Transcripts.ContextLog;
using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// What a group's chat shows: the host's history up to the group's cutoff, then the group's own
/// prompts and notes merged by time with every linked session's runs.
public static class GroupTimeline {
    const int NoteRank = 0;
    const int PromptRank = 1;
    const int RunRank = 2;
    /// How far apart the server's and an agent's clocks may be for a run to be linked to the message it answers.
    static readonly TimeSpan MaxSkew = TimeSpan.FromMinutes(2);

    public static IReadOnlyList<GroupSegment> Segments(GroupChatDetailDto detail, IReadOnlyList<GroupChatEntryDto> entries) {
        var segments = new List<GroupSegment>();
        if (detail.Participants.FirstOrDefault(p => p.IsHost) is { } host)
            segments.Add(new(host.ParticipantId, detail.HostSessionId, host.Vendor, null));
        foreach (var entry in entries) {
            if (entry.Kind != GroupChatEntryKinds.MainChanged || Find(detail, entry.ParticipantId) is not { } main) continue;
            segments.Add(new(main.ParticipantId, SessionOf(detail, main), main.Vendor, entry.At));
        }
        return segments;
    }

    /// <param name="agentLabel">A vendor token's display name.</param>
    /// <param name="shown">Keys the chat already shows: a header among them stays, though an older page may since have put
    /// the same agent's run right before it.</param>
    /// <param name="enforcesReadOnly">Whether a vendor enforces a read-only answer to a question; unknown reads as false.</param>
    public static IReadOnlyList<TimelineLine> Build(GroupTimelineInput input, Func<string, string> agentLabel, IReadOnlySet<string>? shown = null,
            Func<string, bool>? enforcesReadOnly = null) {
        var detail = input.Detail;
        var segments = Segments(detail, input.Entries);
        var name = Names(input.Entries, agentLabel);
        var owners = Owners(detail);
        var introduced = Introductions(detail);
        var cutoff = detail.HostCutoffEventNumber ?? -1;
        var opening = new List<TimelineLine>();
        // Author is the participant whose run a block is, null for the group's own entries. A fresh block carries its
        // header even straight after the same author's run.
        var blocks = new List<(DateTimeOffset At, int Rank, string? Author, (string Key, ProjectedLine Line)? Header,
            List<(string Key, ProjectedLine Line, DateTimeOffset At)> Lines, bool Fresh)>();

        // The group's detail lists only turns still open or in trouble, so an ask is known by its own entry once it settles.
        var asks = input.Entries.Where(e => e is { Kind: GroupChatEntryKinds.Message, RecipientParticipantId: not null, MessageId: not null }).ToList();
        DateTimeOffset? AskedAt(Guid turnId) => asks.FirstOrDefault(e => e.TurnId == turnId)?.At
            ?? (detail.Turns.FirstOrDefault(t => t.TurnId == turnId) is { } turn ? asks.FirstOrDefault(e => e.MessageId == turn.MessageId)?.At : null);
        // The main as of each entry: a later switch must not rename who continued an earlier host's work.
        string? mainSoFar = null;
        foreach (var entry in input.Entries) {
            if (entry.Kind == GroupChatEntryKinds.MainChanged) mainSoFar = entry.ParticipantId;
            if (IsRecordedIntroduction(entry, introduced)
                || EntryLine(entry, detail, name, agentLabel, enforcesReadOnly, mainSoFar ?? detail.MainParticipantId) is not { } line) continue;
            var rank = entry.Kind == GroupChatEntryKinds.Message ? PromptRank : NoteRank;
            // An answer sits right under its question, whatever the main did meanwhile.
            var at = entry.AnswersTurnId is { } answered && AskedAt(answered) is { } asked ? asked : entry.At;
            blocks.Add((at, rank, null, null, [($"entry:{entry.Cursor}", line, entry.At)], false));
        }
        var entryTimes = blocks.Select(b => b.At).ToArray();
        var messages = input.Entries.Where(e => e is { Kind: GroupChatEntryKinds.Message, Text.Length: > 0, AnswersTurnId: null }).ToList();
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var runs = new List<Run>();

        foreach (var (sessionId, lines) in input.Sessions.OrderBy(s => s.Key, StringComparer.Ordinal)) {
            var isHost = sessionId == detail.HostSessionId;
            var introducedThrough = long.MinValue;
            if (introduced.TryGetValue(sessionId, out var through)) {
                if (through is null) continue;
                introducedThrough = through.Value;
            }
            var owner = owners.GetValueOrDefault(sessionId);
            Run? run = null;
            DateTimeOffset? previous = null;

            foreach (var line in lines) {
                // Dropped before runs form, so an introduction made before the switch never reads as a late answer.
                if (line.Offset <= introducedThrough) continue;
                var at = TimeOf(line) ?? previous ?? detail.CreatedAt;
                previous = at;
                if (isHost && line.Offset <= cutoff) {
                    opening.Add(new($"{sessionId}:{line.Offset}", line));
                    continue;
                }
                var isPrompt = line.Projection.Envelopes.Any(e => e.Kind == AcpEventKind.UserMessage);
                if (isPrompt || (run is null && isHost)) {
                    var message = isPrompt ? Answered(line, at, sessionId, owner) : null;
                    if (message is not null) {
                        claimed.Add(message.Cursor);
                        if (message.At > at) at = message.At;
                    }
                    run = new(sessionId, owner, at, line.Offset, isPrompt && IsAsk(message, at, owner));
                    runs.Add(run);
                } else if (run is not null && IsWake(line)) {
                    // The agent woke on its own after its turn, a background task finishing: no message prompted what
                    // follows, so it is the reply of whoever was main there, after the settled turn. A guest woken after
                    // an ask is still on that ask.
                    run = new(sessionId, owner, at, line.Offset, owner is not null && MainAt(at) != owner.ParticipantId) { Unprompted = true };
                    runs.Add(run);
                }
                // Before its first prompt a participant's session holds only launch output and injected history.
                if (run is null) continue;
                if ((isPrompt ? WithoutPrompt(line) : line) is { } kept) run.Lines.Add(($"{sessionId}:{line.Offset}", kept, at));
            }
        }

        // The message a run's prompt carries: the agent's clock can run behind the server's, so a run is ordered after it.
        // A settled turn leaves the detail, so a message to the main is known by who was main when it was posted.
        GroupChatEntryDto? Answered(ProjectedLine prompt, DateTimeOffset at, string sessionId, GroupChatParticipantDto? owner) {
            var text = string.Concat(prompt.Projection.Envelopes.Where(e => e.Kind == AcpEventKind.UserMessage).Select(e => e.Text));
            return messages
                .Where(e => !claimed.Contains(e.Cursor) && (e.At - at).Duration() <= MaxSkew && text.Contains(e.Text!, StringComparison.Ordinal)
                    && (e.SourceSessionId == sessionId
                        || owner is not null && (e.RecipientParticipantId == owner.ParticipantId
                            || e.RecipientParticipantId is null && MainAt(e.At) == owner.ParticipantId
                            || detail.Turns.Any(t => t.MessageId == e.MessageId && t.ParticipantId == owner.ParticipantId))))
                .MinBy(e => (e.At - at).Duration());
        }

        string? MainAt(DateTimeOffset at) => segments.LastOrDefault(s => s.StartsAt is not { } starts || starts <= at)?.ParticipantId;

        // A guest's work on a question stays in its session: its answer speaks for it. Without the question's text in the
        // prompt, the participant's listed turn or ask requested nearest the run's start says what the run is.
        bool IsAsk(GroupChatEntryDto? message, DateTimeOffset at, GroupChatParticipantDto? owner) {
            if (message is not null) return message.RecipientParticipantId is not null;
            if (owner is null) return false;
            return detail.Turns.Where(t => t.ParticipantId == owner.ParticipantId && t.Kind != GroupChatTurnKinds.Introduce)
                .Select(t => (At: t.RequestedAt, Ask: t.Kind == GroupChatTurnKinds.Ask))
                .Concat(asks.Where(e => e.RecipientParticipantId == owner.ParticipantId).Select(e => (e.At, Ask: true)))
                .Where(c => (c.At - at).Duration() <= MaxSkew)
                .OrderBy(c => (c.At - at).Duration())
                .Select(c => (bool?)c.Ask).FirstOrDefault() == true;
        }

        // A run continues as a new part below each entry, and each other session's line, that falls while it streams, so
        // two sessions streaming at once only ever append.
        var shownTimes = runs.Where(r => !r.IsAsk).SelectMany(r => r.Lines.Select(l => (r.SessionId, l.At))).ToList();
        foreach (var run in runs.Where(r => !r.IsAsk)) {
            var foreign = entryTimes.Concat(shownTimes.Where(t => t.SessionId != run.SessionId).Select(t => t.At)).Order().ToArray();
            var part = new List<(string Key, ProjectedLine Line, DateTimeOffset At)>();
            var partAt = run.At;
            var partStart = run.Start;
            var first = true;

            void Close() {
                if (part.Count == 0) return;
                var fresh = first && run.Unprompted;
                if (first) {
                    var main = segments.LastOrDefault(s => s.StartsAt is not { } starts || starts <= run.At);
                    // A turn queued for the old main can run after the switch; its rows must not read as the new main's.
                    if (run.Owner is { } owner && main is not null && main.ParticipantId != owner.ParticipantId)
                        part.Insert(0, ($"late:{run.SessionId}:{run.Start}", Note(GroupChatCopy.LateAnswer(name(owner)), run.At), run.At));
                    first = false;
                }
                var header = run.Owner is not { } author ? default((string, ProjectedLine)?)
                    : ($"author:{run.SessionId}:{partStart}", Author(author.Vendor, name(author), partAt));
                blocks.Add((partAt, RunRank, run.Owner?.ParticipantId, header, part, fresh));
                part = [];
            }

            foreach (var line in run.Lines) {
                if (Between(foreign, partAt, line.At)) {
                    Close();
                    partAt = line.At;
                    partStart = OffsetOf(line.Key);
                }
                part.Add(line);
            }
            Close();
        }

        var built = new List<TimelineLine>(opening);
        var offset = opening.Count > 0 ? opening.Max(l => l.Line.Offset) : long.MinValue;
        string? previousAuthor = null;
        foreach (var block in blocks.OrderBy(b => b.At).ThenBy(b => b.Rank)) {
            // A run straight after the same agent's run continues its reply, so only the first carries the header.
            if (block.Header is var (headerKey, header) && (block.Author != previousAuthor || block.Fresh || shown?.Contains(headerKey) == true)) {
                offset = GroupFeedOffsets.After(offset, block.At);
                built.Add(new(headerKey, header with { Offset = offset }));
            }
            previousAuthor = block.Author;
            foreach (var (key, line, at) in block.Lines) {
                offset = GroupFeedOffsets.After(offset, at);
                built.Add(new(key, line with { Offset = offset }));
            }
        }
        return built;
    }

    /// Whether a sorted time list holds one after <paramref name="from"/> and at or before <paramref name="to"/>.
    static bool Between(DateTimeOffset[] sorted, DateTimeOffset from, DateTimeOffset to) {
        var index = Array.BinarySearch(sorted, from);
        index = index < 0 ? ~index : index + 1;
        while (index < sorted.Length && sorted[index] == from) index++;
        return index < sorted.Length && sorted[index] <= to;
    }

    /// The offset a run line's key "{session}:{offset}" names.
    static long OffsetOf(string key) => long.Parse(key.AsSpan(key.LastIndexOf(':') + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    /// One prompt's run in one session; an ask's run is never shown.
    sealed record Run(string SessionId, GroupChatParticipantDto? Owner, DateTimeOffset At, long Start, bool IsAsk) {
        public List<(string Key, ProjectedLine Line, DateTimeOffset At)> Lines { get; } = [];
        /// Started by the agent waking on its own, not by a message.
        public bool Unprompted { get; init; }
    }

    /// A row that wakes the agent with no one's message: a background task's or a scheduled loop's notice.
    static bool IsWake(ProjectedLine line) =>
        line.Projection.Envelopes.Any(e => e is { Kind: AcpEventKind.SystemNote, ToolKind: ChatDisplayKind.Trigger });

    static ProjectedLine Author(string vendor, string label, DateTimeOffset at) =>
        new(new ChatProjectionResult([new AcpEventEnvelope(
            Kind: AcpEventKind.SystemNote, Text: label, ToolKind: ChatDisplayKind.ReplyAuthor, ToolName: vendor, TimestampIso: Iso(at))], [], []), 0);

    /// The name each participant goes by ("Claude 2" for a second Claude): the detail's display, else the display on its
    /// messages, else its vendor's label. The server numbers by join order, which the detail does not carry, so it is never
    /// re-derived here. An author display equal to its id is the server's fallback for an unknown vendor, never a name.
    public static Func<GroupChatParticipantDto, string> Names(IReadOnlyList<GroupChatEntryDto> entries, Func<string, string> agentLabel) {
        var displays = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
            if (entry.Author is { Kind: LogAuthorKinds.Agent, Id.Length: > 0, Display.Length: > 0 } author && author.Display != author.Id)
                displays[author.Id] = author.Display;
        return participant => participant.Display is { Length: > 0 } listed ? listed
            : displays.GetValueOrDefault(participant.ParticipantId) ?? agentLabel(participant.Vendor);
    }

    static ProjectedLine? EntryLine(GroupChatEntryDto entry, GroupChatDetailDto detail, Func<GroupChatParticipantDto, string> name,
            Func<string, string> agentLabel, Func<string, bool>? enforcesReadOnly, string? mainAtEntry) {
        switch (entry.Kind) {
            case GroupChatEntryKinds.Message when entry is { AnswersTurnId: { } turnId, Text: { } answer }:
                var guest = Find(detail, entry.ParticipantId)
                    ?? Find(detail, detail.Turns.FirstOrDefault(t => t.TurnId == turnId)?.ParticipantId);
                var vendor = guest?.Vendor ?? entry.Author?.Vendor ?? "";
                var answerer = guest is not null ? name(guest)
                    : entry.Author is { Display.Length: > 0 } author && author.Display != author.Id ? author.Display : agentLabel(vendor);
                return new(new ChatProjectionResult([new AcpEventEnvelope(
                    Kind: AcpEventKind.AssistantText, Text: answer, ToolKind: ChatDisplayKind.GuestAnswer, ToolName: vendor,
                    ToolResult: answerer, ToolCallId: turnId.ToString(),
                    SessionMode: enforcesReadOnly?.Invoke(vendor) == true ? AgentPostures.ReadOnly : null, TimestampIso: Iso(entry.At))], [], []), 0);
            case GroupChatEntryKinds.Message when entry is { RecipientParticipantId: { } recipientId, Text: { } question }:
                var asked = Find(detail, recipientId);
                var recipient = asked?.Vendor ?? "";
                return new(new ChatProjectionResult([new AcpEventEnvelope(
                    Kind: AcpEventKind.UserMessage, Text: question, ToolKind: ChatDisplayKind.GuestAsk, ToolName: recipient,
                    ToolResult: asked is null ? agentLabel(recipient) : name(asked), TimestampIso: Iso(entry.At))], [question], []), 0);
            case GroupChatEntryKinds.Message when entry.Text is { } text:
                return new(new ChatProjectionResult(
                    [new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: text, TimestampIso: Iso(entry.At))], [text], []), 0);
            case GroupChatEntryKinds.MainChanged when Find(detail, entry.ParticipantId) is { } main:
                return new(new ChatProjectionResult([new AcpEventEnvelope(
                    Kind: AcpEventKind.SystemNote, Text: GroupChatCopy.Divider(name(main)),
                    ToolKind: ChatDisplayKind.MainSwitch, ToolName: main.Vendor, TimestampIso: Iso(entry.At))], [], []), 0);
            case GroupChatEntryKinds.ParticipantJoined when Find(detail, entry.ParticipantId) is { IsHost: false } joined:
                return Note(GroupChatCopy.Joined(name(joined)), entry.At);
            case GroupChatEntryKinds.ParticipantLeft when Find(detail, entry.ParticipantId) is { IsHost: false } left:
                return Note(GroupChatCopy.Left(name(left)), entry.At);
            // The host leaves only once another agent is main: that agent continued its work.
            case GroupChatEntryKinds.ParticipantLeft when Find(detail, entry.ParticipantId) is { IsHost: true } host
                && Find(detail, mainAtEntry) is { IsHost: false } main:
                return Note(GroupChatCopy.ContinuedTheWork(name(main), name(host)), entry.At);
            case GroupChatEntryKinds.TurnFailed when entry.Text is { Length: > 0 } reason:
                var turn = detail.Turns.FirstOrDefault(t => t.TurnId == entry.TurnId);
                var failed = Find(detail, turn?.ParticipantId ?? entry.ParticipantId);
                var label = failed is null ? UnknownAgent : name(failed);
                if (entry.Code is { } code)
                    return Note(code == GroupChatTurnFailureCodes.LaunchFailed
                        ? GroupChatCopy.LaunchFailed(label, reason) : GroupChatCopy.TurnFailed(label, reason, code), entry.At);
                return Note(turn?.Reason switch {
                    GroupChatTurnFailureCodes.HostNotResumable => GroupChatCopy.NotResumable(label),
                    GroupChatTurnFailureCodes.RecipientBecameMain => GroupChatCopy.AskRecipientBecameMain(label),
                    GroupChatTurnFailureCodes.LaunchFailed => GroupChatCopy.LaunchFailed(label, reason),
                    // Of the entries the detail no longer explains, only a launch failure comes without a session to quote.
                    null when entry.SourceSessionId is null => GroupChatCopy.LaunchFailed(label, reason),
                    _ => GroupChatCopy.TurnFailed(label, reason),
                }, entry.At);
            default:
                return null;
        }
    }

    /// A failed turn the detail no longer lists names no participant.
    const string UnknownAgent = "An agent";

    static ProjectedLine Note(string text, DateTimeOffset at) =>
        new(new ChatProjectionResult([new AcpEventEnvelope(Kind: AcpEventKind.SystemNote, Text: text, TimestampIso: Iso(at))], [], []), 0);

    /// The group shows the posted text instead. A fresh result, because Parts and OriginalInput would restore the prompt.
    static ProjectedLine? WithoutPrompt(ProjectedLine line) {
        var rest = line.Projection.Envelopes.Where(e => e.Kind != AcpEventKind.UserMessage).ToArray();
        return rest.Length == 0 ? null : new(new ChatProjectionResult(rest, [], line.Projection.Runs), line.Offset);
    }

    static DateTimeOffset? TimeOf(ProjectedLine line) =>
        line.Projection.Envelopes is [{ TimestampIso: { } iso }, ..]
        && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    static string Iso(DateTimeOffset at) => at.ToString("O", CultureInfo.InvariantCulture);

    static GroupChatParticipantDto? Find(GroupChatDetailDto detail, string? participantId) =>
        detail.Participants.FirstOrDefault(p => p.ParticipantId == participantId);

    static string? SessionOf(GroupChatDetailDto detail, GroupChatParticipantDto participant) =>
        participant.IsHost ? detail.HostSessionId : participant.SessionId;

    /// The server's boundary of each guest's introduction, by the session it names: rows through the event number are
    /// the introduction and its acknowledgement; a null end hides the whole session until the server bounds it.
    static Dictionary<string, long?> Introductions(GroupChatDetailDto detail) {
        var introduced = new Dictionary<string, long?>(StringComparer.Ordinal);
        foreach (var participant in detail.Participants)
            if (participant.IntroducedSessionId is { } session) introduced[session] = participant.IntroducedThrough;
        return introduced;
    }

    /// A message recorded from an introduced session carries no event number, so it waits for the boundary like the
    /// session's rows; once bounded, the server records nothing of the introduction.
    static bool IsRecordedIntroduction(GroupChatEntryDto entry, Dictionary<string, long?> introduced) =>
        entry is { Kind: GroupChatEntryKinds.Message, SourceSessionId: { } source }
        && introduced.TryGetValue(source, out var through) && through is null;

    /// Waiting, running or held: not yet settled, unclear, failed, refused or cancelled.
    public static bool IsOpen(string turnState) =>
        turnState is GroupChatStates.Waiting or GroupChatStates.Running or GroupChatStates.Held;

    static Dictionary<string, GroupChatParticipantDto> Owners(GroupChatDetailDto detail) {
        var owners = new Dictionary<string, GroupChatParticipantDto>(StringComparer.Ordinal);
        foreach (var participant in detail.Participants) {
            foreach (var earlier in participant.EarlierSessionIds) owners[earlier] = participant;
            if (SessionOf(detail, participant) is { } current) owners[current] = participant;
        }
        return owners;
    }
}
