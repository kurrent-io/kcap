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
    public static IReadOnlyList<TimelineLine> Build(GroupTimelineInput input, Func<string, string> agentLabel) {
        var detail = input.Detail;
        var segments = Segments(detail, input.Entries);
        var owners = Owners(detail);
        var introduced = Introductions(detail);
        var introducing = Introducing(detail);
        var cutoff = detail.HostCutoffEventNumber ?? -1;
        var opening = new List<TimelineLine>();
        var blocks = new List<(DateTimeOffset At, int Rank, List<(string Key, ProjectedLine Line, DateTimeOffset At)> Lines)>();

        foreach (var entry in input.Entries) {
            if (EntryLine(entry, detail, agentLabel) is not { } line) continue;
            var rank = entry.Kind == GroupChatEntryKinds.Message ? PromptRank : NoteRank;
            blocks.Add((entry.At, rank, [($"entry:{entry.Cursor}", line, entry.At)]));
        }

        foreach (var (sessionId, lines) in input.Sessions.OrderBy(s => s.Key, StringComparer.Ordinal)) {
            if (introducing.Contains(sessionId)) continue;
            var isHost = sessionId == detail.HostSessionId;
            var introducedThrough = introduced.GetValueOrDefault(sessionId, long.MinValue);
            var owner = owners.GetValueOrDefault(sessionId);
            List<(string Key, ProjectedLine Line, DateTimeOffset At)>? run = null;
            var runAt = default(DateTimeOffset);
            var runStart = 0L;
            DateTimeOffset? previous = null;

            void Close() {
                if (run is not { Count: > 0 }) return;
                var main = segments.LastOrDefault(s => s.StartsAt is not { } starts || starts <= runAt);
                // A turn queued for the old main can run after the switch; its rows must not read as the new main's.
                if (owner is not null && main is not null && main.ParticipantId != owner.ParticipantId)
                    run.Insert(0, ($"late:{sessionId}:{runStart}", Note(GroupChatCopy.LateAnswer(agentLabel(owner.Vendor)), runAt), runAt));
                blocks.Add((runAt, RunRank, run));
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
                    runAt = at;
                    runStart = line.Offset;
                }
                // Before its first prompt a participant's session holds only launch output and injected history.
                if (run is null) continue;
                if ((isPrompt ? WithoutPrompt(line) : line) is { } kept) run.Add(($"{sessionId}:{line.Offset}", kept, at));
            }
            Close();
        }

        var built = new List<TimelineLine>(opening);
        var offset = opening.Count > 0 ? opening.Max(l => l.Line.Offset) : long.MinValue;
        foreach (var block in blocks.OrderBy(b => b.At).ThenBy(b => b.Rank)) {
            foreach (var (key, line, at) in block.Lines) {
                offset = GroupFeedOffsets.After(offset, at);
                built.Add(new(key, line with { Offset = offset }));
            }
        }
        return built;
    }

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
                var failed = Find(detail, detail.Turns.FirstOrDefault(t => t.TurnId == entry.TurnId)?.ParticipantId ?? entry.ParticipantId);
                return Note(GroupChatCopy.TurnFailed(agentLabel(failed?.Vendor ?? ""), reason), entry.At);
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

    /// A guest's introduction and its acknowledgement are hidden: the named session's lines through the named event.
    static Dictionary<string, long> Introductions(GroupChatDetailDto detail) {
        var introduced = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var participant in detail.Participants)
            if (participant is { IntroducedSessionId: { } session, IntroducedThrough: { } through }) introduced[session] = through;
        return introduced;
    }

    /// The sessions of guests whose introduction is still open. Its end is named only once it settles, so until then
    /// the whole session is hidden; otherwise the introduction would show and then vanish with a reset.
    static HashSet<string> Introducing(GroupChatDetailDto detail) {
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in detail.Turns) {
            if (turn.Kind != GroupChatTurnKinds.Introduce || !IsOpen(turn.State)) continue;
            if (Find(detail, turn.ParticipantId) is { IsHost: false, SessionId: { } session }) sessions.Add(session);
        }
        return sessions;
    }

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
