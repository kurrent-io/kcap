using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Sqlite.History;
using Capacitor.Cli.Recording.History;

namespace Capacitor.Cli.Commands;

/// <summary><c>kcap disable</c>: a person is told recording has stopped and their data is gone, so the order matters and
/// every line says only what this run knows. The marker goes down first, because whatever would start a recorder reads
/// it. The deletion comes last, because a send that lands behind it can bring rows back. Exits 1 when something stays
/// unconfirmed, and 0 with the server's data untouched when the server can't be reached: the local steps are done, and
/// the line says what wasn't.</summary>
class DisableCommand(ConfigRoot config, WatcherManager watchers, HostedAgent hosted, HistoryWhereabouts whereabouts, TimeProvider time) {
    const string AgentGoesOn = "This agent is still running, and its live output keeps reaching the server until it ends. Stop the agent to end it.";

    const string EarlierDeletion =
        "An earlier kcap disable deleted this session before it could confirm recording had stopped. Anything that landed after "
      + "that deletion may still be on the server, and kcap can't tell or remove it from here; the server's administrator can check.";

    /// <summary>Where the session this runs inside is read from.</summary>
    internal Func<string, string?> GetEnv { get; init; } = Environment.GetEnvironmentVariable;

    /// <param name="sessions">Resolved only once recording has stopped: a profile with no usable server still gets that far.</param>
    public async Task<int> Handle(string sessionId, Func<ISessionsApi> sessions, TextWriter stdout, TextWriter stderr) {
        var earlier    = DisabledSessions.WasDeletedUnconfirmed(sessionId, config);
        var elsewhere  = DisabledSessions.OtherServers(sessionId, config);
        var markFailed = Failure(() => DisabledSessions.Mark(sessionId, config));
        var marked     = markFailed is null;

        LocalHistory.NoteDeletion(config, sessionId);

        // Before anything stops, as here: a daemon starting there meanwhile reads the marker.
        FenceElsewhere(sessionId);

        var stopped   = await watchers.StopRecordingAsync(sessionId, stderr);
        var live      = stopped.AgentLive || RunsHostedAgent(sessionId);

        var (fenced, left) = await DeleteElsewhereAsync(sessionId);
        var confirmed      = marked && fenced && stopped.Confirmed;

        // "Recording stopped" is earned: everything that could record answered, nothing's output goes on, and no other
        // server holds what this deletion can't reach.
        var sure    = confirmed && !live && stopped.OtherServers.Count == 0;
        var caveats = Caveats(stopped, markFailed);
        caveats.AddRange(left);
        var exit    = 0;

        // The local copy needs no server, so it goes whatever the server answers.
        if (await DeleteHistoryAsync(sessionId, config, marked) is { } reason)
            caveats.Add($"This machine may still hold history of this session ({reason}). Run kcap disable again to delete it.");

        foreach (var other in stopped.OtherServers) {
            if (Failure(() => DisabledSessions.MarkOnOtherServer(sessionId, other, config)) is { } unkept)
                caveats.Add($"kcap could not record that a daemon sends this session to {other} ({unkept}), so a later kcap disable won't name that server.");
        }

        // After the deletion, which a send still on its way can land behind, one that found nothing included, and ahead of a
        // line that may not print. Unanswered posts' records are the only trace of that doubt until it is kept, so they go
        // only once it is.
        void KeepDoubt() {
            if (Failure(() => DisabledSessions.MarkDeletedUnconfirmed(sessionId, config)) is { } unrecorded) {
                if (!stopped.PostsUnanswered)
                    caveats.Add($"kcap could not record that this deletion ran before recording was confirmed stopped ({unrecorded}), so a later kcap disable won't say so.");
            } else if (stopped.PostsUnanswered) {
                watchers.ForgetUnansweredPosts(sessionId);
            }
        }

        try {
            switch (await sessions().DeleteSessionAsync(sessionId)) {
                case DeleteSessionResponse.Deleted:
                    if (!confirmed) KeepDoubt();

                    await stdout.WriteLineAsync(!marked ? $"Server data for session {sessionId} deleted."
                        : sure ? $"Session {sessionId} disabled. Recording stopped and server data deleted."
                        : $"Session {sessionId} disabled. Server data deleted.");

                    break;
                case DeleteSessionResponse.NotFound:
                    if (!confirmed) KeepDoubt();

                    await stdout.WriteLineAsync(marked
                        ? $"Session {sessionId} disabled. No server data found (may have already been deleted)."
                        : $"No server data found for session {sessionId} (may have already been deleted).");

                    break;
            }
        } catch (CapacitorApiException ex) {
            await stderr.WriteLineAsync(ex.Message);

            // A server that was never reached does not undo a local disable.
            if (ex.Status is not null) exit = 1;
            await stdout.WriteLineAsync(Local(marked, sure));
        } catch (UnusableServerUrlException ex) {
            await stderr.WriteLineAsync(ex.Message);
            await stdout.WriteLineAsync(Local(marked, sure));

            exit = 2;
        }

        if (earlier) caveats.Add(EarlierDeletion);

        // This run's own lines already name the servers it found.
        foreach (var server in elsewhere.Where(server => !stopped.OtherServers.Any(found => DisabledSessions.SameServer(server, found))))
            caveats.Add($"An earlier kcap disable found a daemon sending this session to {server}. This command can't delete data there; run kcap disable under the profile for that server.");

        foreach (var caveat in caveats) await stdout.WriteLineAsync(caveat);

        if (live) await stdout.WriteLineAsync(AgentGoesOn);

        return exit != 0 ? exit : caveats.Count == 0 ? 0 : 1;
    }

    /// <summary>Marks the session disabled under every other configuration directory that holds its history, whose processes
    /// read their own markers alone. What fails here <see cref="DeleteElsewhereAsync"/> tries again, and says.</summary>
    void FenceElsewhere(string sessionId) {
        foreach (var directory in Elsewhere(sessionId, out _)) Fence(sessionId, directory);
    }

    /// <returns>Why the session is not marked in <paramref name="directory"/>, or null. One that is gone has nothing to mark.</returns>
    string? Fence(string sessionId, string directory) => Failure(() => {
        if (!HistoryLocation.IsThere(directory)) return;

        var there = new ConfigRoot(directory, config.Managed);
        DisabledSessions.Mark(sessionId, there);
        LocalHistory.NoteDeletion(there, sessionId);
    });

    /// <summary>Deletes the history kept under other configuration directories, whose daemons may not be running to do it.
    /// Each is marked first: a recorder that noted its directory only now has yet to open its store, and asks before it
    /// writes.</summary>
    /// <returns>Whether every one is marked, and a line for each that isn't or may still hold some.</returns>
    async Task<(bool Fenced, List<string> Left)> DeleteElsewhereAsync(string sessionId) {
        var left   = new List<string>();
        var fenced = true;
        var kept   = Elsewhere(sessionId, out var unread);

        foreach (var directory in kept) {
            var there = true;

            if (Failure(() => there = HistoryLocation.IsThere(directory)) is null && !there) {
                left.Add($"History of this session was kept in {directory}, which isn't there now. If it comes back, run kcap disable again to delete it.");

                continue;
            }

            var unmarked = Fence(sessionId, directory);

            if (unmarked is not null) {
                fenced = false;
                left.Add($"kcap could not mark this session disabled in {directory} ({unmarked}), so it can be recorded there again.");
            }

            if (await DeleteHistoryAsync(sessionId, new ConfigRoot(directory, config.Managed), unmarked is null) is { } reason)
                left.Add($"{directory} may still hold history of this session ({reason}). Run kcap disable again to delete it.");
        }

        if (unread is not null) left.Add($"kcap could not read where else history of this session is kept ({unread}), so this machine may still hold some.");

        return (fenced, left);
    }

    /// <param name="marked">Whether nothing records the session there again. Until then its note stays, for a later run to
    /// find.</param>
    /// <returns>Why some of it may still be there, or null.</returns>
    async Task<string?> DeleteHistoryAsync(string sessionId, ConfigRoot root, bool marked) {
        var left = await LocalHistory.DeleteAsync(root, sessionId, path => new SqliteSessionHistory(path, time), CancellationToken.None);

        // A note left behind only has the next run look again.
        if (left is null && marked) _ = Failure(() => whereabouts.Forget(sessionId, root));

        return left;
    }

    IReadOnlyList<string> Elsewhere(string sessionId, out string? unread) {
        IReadOnlyList<string> found = [];
        unread = Failure(() => found = [.. whereabouts.Of(sessionId).Where(directory => !HistoryWhereabouts.IsSame(directory, config))]);

        return found;
    }

    static string Local(bool marked, bool sure) =>
        !marked ? "Server data not deleted."
      : sure ? "Session disabled locally (recording stopped, hooks silenced). Server data not deleted."
      : "Session disabled locally (hooks silenced). Server data not deleted.";

    // The daemon can't see an agent that moved to this session when no hand-over reached it, or answer at all; a hook
    // wrote the move into the agent's claim. Inside the agent, the environment names its own session.
    bool RunsHostedAgent(string sessionId) =>
        SessionId.Parse(sessionId) is { } session && AgentSessions.OnThisMachine(config).RunsHostedAgent(session)
     || hosted.AgentId is not null && ArgParsing.ResolveSessionIdFromEnv(GetEnv) == sessionId;

    static List<string> Caveats(RecordingStopReport stopped, string? markFailed) {
        var caveats = new List<string>();

        if (markFailed is not null) caveats.Add($"kcap could not mark this session disabled ({markFailed}), so a hook or a restart can record it again.");

        if (stopped.Unreadable) caveats.Add("kcap could not read what records this session, so it may still be recording.");

        if (stopped.WatcherLeft) caveats.Add("A watcher recording this session could not be stopped, so it may still be sending.");

        if (stopped.DaemonUnmarked)
            caveats.Add("A kcap daemon could not mark this session disabled where its agents' hooks read it, so they can record it again.");

        if (stopped.DaemonHistoryLeft)
            caveats.Add("A kcap daemon could not delete the history of this session it keeps on this machine. Run kcap disable again to delete it.");

        if (stopped.DrainLeft)
            caveats.Add("A pass sending what hooks had spooled was still running when kcap stopped waiting, so a send of this session may still land.");

        if (stopped.PostsUnanswered)
            caveats.Add("A send of this session that hooks had spooled has had no answer from the server, so it may still land.");

        caveats.AddRange(stopped.Outcome switch {
            RecordingStopOutcome.HolderUnconfirmed => ["The daemon recording this session did not confirm it stopped, so more may have reached the server."],
            RecordingStopOutcome.DaemonSilent      => ["A kcap daemon on this machine did not answer, so if it hosts this session, more may have reached the server."],
            RecordingStopOutcome.StillStopping     => ["The daemon was still stopping this session's recording when kcap stopped waiting, so more may reach the server."],
            RecordingStopOutcome.SendInFlight      => ["A batch already on its way when recording stopped had no answer from the server, so it may still have landed."],
            _                                      => [],
        });

        foreach (var other in stopped.OtherServers)
            caveats.Add($"A daemon that recorded this session or hosts its agent sends to {other}, and nothing was deleted there. Run kcap disable under the profile for that server.");

        return caveats;
    }

    // Null when it worked. A marker that can't be written is no reason to leave recording running.
    static string? Failure(Action write) {
        try {
            write();

            return null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return ex.Message;
        }
    }
}
