using System.Globalization;
using Capacitor.Cli.Core;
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
    public static IReadOnlyList<TimelineLine> Build(GroupTimelineInput input, Func<string, string> agentLabel, IReadOnlySet<string>? shown = null) {
        var detail = input.Detail;
        var segments = Segments(detail, input.Entries);
        var owners = Owners(detail);
        var introduced = Introductions(detail);
        var cutoff = detail.HostCutoffEventNumber ?? -1;
        var opening = new List<TimelineLine>();
        // Author is the participant whose run a block is, null for the group's own entries.
        var blocks = new List<(DateTimeOffset At, int Rank, string? Author, (string Key, ProjectedLine Line)? Header,
            List<(string Key, ProjectedLine Line, DateTimeOffset At)> Lines)>();

        foreach (var entry in input.Entries) {
            if (IsRecordedIntroduction(entry, introduced) || EntryLine(entry, detail, agentLabel) is not { } line) continue;
            var rank = entry.Kind == GroupChatEntryKinds.Message ? PromptRank : NoteRank;
            blocks.Add((entry.At, rank, null, null, [($"entry:{entry.Cursor}", line, entry.At)]));
        }
        var entryTimes = blocks.Select(b => b.At).ToArray();
        var asked = input.Entries.Where(e => e is { Kind: GroupChatEntryKinds.Message, Text.Length: > 0 }).ToList();
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (sessionId, lines) in input.Sessions.OrderBy(s => s.Key, StringComparer.Ordinal)) {
            var isHost = sessionId == detail.HostSessionId;
            var introducedThrough = long.MinValue;
            if (introduced.TryGetValue(sessionId, out var through)) {
                if (through is null) continue;
                introducedThrough = through.Value;
            }
            var owner = owners.GetValueOrDefault(sessionId);
            List<(string Key, ProjectedLine Line, DateTimeOffset At)>? run = null;
            var runAt = default(DateTimeOffset);
            var runStart = 0L;
            // A run continues as a new part below each entry recorded while it streams, so its later lines append.
            var partAt = default(DateTimeOffset);
            var partStart = 0L;
            var continued = false;
            DateTimeOffset? previous = null;

            void Close() {
                if (run is not { Count: > 0 }) return;
                if (!continued) {
                    var main = segments.LastOrDefault(s => s.StartsAt is not { } starts || starts <= runAt);
                    // A turn queued for the old main can run after the switch; its rows must not read as the new main's.
                    if (owner is not null && main is not null && main.ParticipantId != owner.ParticipantId)
                        run.Insert(0, ($"late:{sessionId}:{runStart}", Note(GroupChatCopy.LateAnswer(agentLabel(owner.Vendor)), runAt), runAt));
                }
                var header = owner is null ? default((string, ProjectedLine)?)
                    : ($"author:{sessionId}:{partStart}", Author(owner.Vendor, agentLabel(owner.Vendor), partAt));
                blocks.Add((partAt, RunRank, owner?.ParticipantId, header, run));
                continued = true;
            }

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
                    Close();
                    run = [];
                    if (isPrompt && Answered(line, at, sessionId, owner) is { } message) {
                        claimed.Add(message.Cursor);
                        if (message.At > at) at = message.At;
                    }
                    runAt = partAt = at;
                    runStart = partStart = line.Offset;
                    continued = false;
                } else if (run is not null && entryTimes.Any(e => e > partAt && e <= at)) {
                    Close();
                    run = [];
                    partAt = at;
                    partStart = line.Offset;
                }
                // Before its first prompt a participant's session holds only launch output and injected history.
                if (run is null) continue;
                if ((isPrompt ? WithoutPrompt(line) : line) is { } kept) run.Add(($"{sessionId}:{line.Offset}", kept, at));
            }
            Close();
        }

        // The message a run's prompt carries: the agent's clock can run behind the server's, so a run is ordered after it.
        GroupChatEntryDto? Answered(ProjectedLine prompt, DateTimeOffset at, string sessionId, GroupChatParticipantDto? owner) {
            var text = string.Concat(prompt.Projection.Envelopes.Where(e => e.Kind == AcpEventKind.UserMessage).Select(e => e.Text));
            return asked
                .Where(e => !claimed.Contains(e.Cursor) && (e.At - at).Duration() <= MaxSkew && text.Contains(e.Text!, StringComparison.Ordinal)
                    && (e.SourceSessionId == sessionId
                        || owner is not null && detail.Turns.Any(t => t.MessageId == e.MessageId && t.ParticipantId == owner.ParticipantId)))
                .MinBy(e => (e.At - at).Duration());
        }

        var built = new List<TimelineLine>(opening);
        var offset = opening.Count > 0 ? opening.Max(l => l.Line.Offset) : long.MinValue;
        string? previousAuthor = null;
        foreach (var block in blocks.OrderBy(b => b.At).ThenBy(b => b.Rank)) {
            // A run straight after the same agent's run continues its reply, so only the first carries the header.
            if (block.Header is var (headerKey, header) && (block.Author != previousAuthor || shown?.Contains(headerKey) == true)) {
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

    static ProjectedLine Author(string vendor, string label, DateTimeOffset at) =>
        new(new ChatProjectionResult([new AcpEventEnvelope(
            Kind: AcpEventKind.SystemNote, Text: label, ToolKind: ChatDisplayKind.ReplyAuthor, ToolName: vendor, TimestampIso: Iso(at))], [], []), 0);

    static ProjectedLine? EntryLine(GroupChatEntryDto entry, GroupChatDetailDto detail, Func<string, string> agentLabel) {
        switch (entry.Kind) {
            case GroupChatEntryKinds.Message when entry.Text is { } text:
                return new(new ChatProjectionResult(
                    [new AcpEventEnvelope(Kind: AcpEventKind.UserMessage, Text: text, TimestampIso: Iso(entry.At))], [text], []), 0);
            case GroupChatEntryKinds.MainChanged when Find(detail, entry.ParticipantId) is { } main:
                return new(new ChatProjectionResult([new AcpEventEnvelope(
                    Kind: AcpEventKind.SystemNote, Text: GroupChatCopy.Divider(agentLabel(main.Vendor)),
                    ToolKind: ChatDisplayKind.MainSwitch, ToolName: main.Vendor, TimestampIso: Iso(entry.At))], [], []), 0);
            case GroupChatEntryKinds.ParticipantJoined when Find(detail, entry.ParticipantId) is { IsHost: false } joined:
                return Note(GroupChatCopy.Joined(agentLabel(joined.Vendor)), entry.At);
            case GroupChatEntryKinds.TurnFailed when entry.Text is { Length: > 0 } reason:
                var turn = detail.Turns.FirstOrDefault(t => t.TurnId == entry.TurnId);
                var failed = Find(detail, turn?.ParticipantId ?? entry.ParticipantId);
                var label = agentLabel(failed?.Vendor ?? "");
                return Note(turn?.Reason == GroupChatTurnFailureCodes.HostNotResumable ? GroupChatCopy.NotResumable(label) : GroupChatCopy.TurnFailed(label, reason), entry.At);
            default:
                return null;
        }
    }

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
