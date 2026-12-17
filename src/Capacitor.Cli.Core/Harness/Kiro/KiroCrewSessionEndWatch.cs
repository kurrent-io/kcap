using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// Tells a Kiro session's watcher when Kiro Crew is done with it. Crew keeps one <c>kiro-cli</c>
/// process running for a whole chat and, by default, runs its sub-agents inside that same process,
/// so the process exiting — the only end signal a plain Kiro session has — can be hours away for a
/// sub-agent that finished long ago, or a chat Crew has already moved to a new session.
/// </summary>
/// <remarks>
/// A sub-agent is finished once Crew writes its <c>tombstone.json</c>; its <c>state.json</c> status is
/// not updated at the end and cannot be used. A chat's session is finished once the session map no
/// longer names it as that chat's current session, or once the user closes the chat: Crew keeps a closed
/// chat in the map so it can be reopened, and reopening it runs the spawn hook again. One instance watches
/// one session and remembers what it has seen between checks.
/// </remarks>
public sealed class KiroCrewSessionEndWatch(KiroCrewPaths crew, string sessionsDir, string sessionId, TimeProvider time) {
    /// <summary>Crew creates a sub-agent's directory as it spawns the sub-agent, just before its session
    /// starts, so only directories touched since shortly before the session was created are searched,
    /// however many other sub-agents a busy Crew has and however late this watch began.</summary>
    static readonly TimeSpan SubagentRecency = TimeSpan.FromMinutes(10);

    DateTime? _searchFrom;

    /// <summary>Crew records a sub-agent within seconds of spawning it, so a session not found as one
    /// within this many checks is not one and stops being searched for.</summary>
    const int SubagentSearchChecks = 12;

    /// <summary>A chat entry that is missing or has no readable session, rather than naming another one,
    /// has to stay that way this many readable checks running before it counts: Crew rewrites the map
    /// in place.</summary>
    const int AbsentChatChecks = 3;

    /// <summary>A reopened chat can read as closed until Crew saves it, so it has to stay closed this many
    /// checks running.</summary>
    const int ClosedChatChecks = 3;

    /// <summary>Crew stamps a close, then waits up to 2 s for the turn still running to stop, so its last lines
    /// come after the stamp.</summary>
    static readonly TimeSpan TurnStopsWithin = TimeSpan.FromSeconds(10);

    readonly Guid? _session = KiroSessionId.Parse(sessionId);

    string? _subagentDir;
    int     _subagentSearches;
    string? _chatKey;
    int     _absentChat;
    int     _closedChat;
    DateTime? _closedLogWrite;

    /// <summary>Whether Crew has finished with the session. False whenever Crew's files say nothing
    /// about it, so a plain Kiro session is never ended here.</summary>
    public bool IsFinished() {
        if (_session is not { } session || !crew.IsPresent()) return false;

        return ChatMovedOn(session) || SubagentFinished(session);
    }

    bool SubagentFinished(Guid session) {
        if (_chatKey is not null) return false;

        if (_subagentDir is null && _subagentSearches < SubagentSearchChecks) {
            _subagentSearches++;
            _subagentDir = FindSubagentDir(session);
        }

        return _subagentDir is { } dir
            && KiroCrewRecords.Read(Path.Combine(dir, "tombstone.json")) is { } tombstone
            && KiroCrewRecords.GuidOf(tombstone, "session_id") == session;
    }

    string? FindSubagentDir(Guid session) {
        List<DirectoryInfo> dirs;

        try {
            // Cached only once read: a metadata file caught mid-write must not pin the bound to now.
            _searchFrom ??= (KiroCrewRecords.SessionCreatedAt(sessionsDir, session) - SubagentRecency)?.UtcDateTime;
            var from = _searchFrom ?? (time.GetUtcNow() - SubagentRecency).UtcDateTime;

            dirs = new DirectoryInfo(crew.SubagentsDir).EnumerateDirectories()
                .Where(d => d.LastWriteTimeUtc >= from)
                .ToList();
        } catch {
            return null;
        }

        foreach (var dir in dirs) {
            foreach (var file in new[] { "state.json", "tombstone.json" }) {
                if (KiroCrewRecords.Read(Path.Combine(dir.FullName, file)) is { } record
                 && KiroCrewRecords.GuidOf(record, "session_id") == session)
                    return dir.FullName;
            }
        }

        return null;
    }

    /// <summary>Whether the user closed the chat and its session went quiet with it: a chat also
    /// reached from Slack goes on after its tab is closed.</summary>
    bool ChatClosed(string chatKey, Guid session) {
        if (KiroCrewRecords.ReadFirstLine(crew.ChatTranscript(chatKey)) is not { } chat
         || chat["closed"] is not JsonValue flag || !flag.TryGetValue<bool>(out var closed) || !closed
         || KiroCrewRecords.EpochOf(chat, "closed_at") is not { } closedAt) return false;

        var log = Path.GetDirectoryName(sessionsDir) is { } root && KiroKasSessions.Find(root, session) is { } kas
            ? KiroKasSessions.MessagesPath(kas)
            : Path.Combine(sessionsDir, $"{session:D}.jsonl");

        if (!File.Exists(log)) return false;

        var written = File.GetLastWriteTimeUtc(log);
        if (written != _closedLogWrite) _closedChat = 0;
        _closedLogWrite = written;

        return written <= (closedAt + TurnStopsWithin).UtcDateTime;
    }

    bool ChatMovedOn(Guid session) {
        if (KiroCrewRecords.Read(crew.SessionMapJson) is not { } map) {
            _absentChat = 0;
            _closedChat = 0;

            return false;
        }

        var discarded = false;

        foreach (var (key, node) in map) {
            if (node is not JsonObject entry) continue;

            // Current in any chat means live, even if the chat it was first seen in moved on.
            if (KiroCrewRecords.GuidOf(entry, "sid") == session) {
                _chatKey    = key;
                _absentChat = 0;
                _closedChat = ChatClosed(key, session) ? _closedChat + 1 : 0;

                return _closedChat >= ClosedChatChecks;
            }

            discarded |= KiroCrewRecords.GuidOf(entry, "discarded_sid") == session;
        }

        _closedChat = 0;

        // Never seen as current: replaced before this watcher first looked.
        if (_chatKey is null) return discarded;

        if (map[_chatKey] is JsonObject current && KiroCrewRecords.GuidOf(current, "sid") is not null) {
            _absentChat = 0;

            return true;
        }

        return ++_absentChat >= AbsentChatChecks;
    }
}
