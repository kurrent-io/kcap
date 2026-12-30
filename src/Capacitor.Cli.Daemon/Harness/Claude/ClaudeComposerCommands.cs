using System.Text.RegularExpressions;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// The slash commands a hosted Claude agent takes from a composer. Every pasted message waits in the input log for the
/// transcript row that answers it, so a command that writes no row, or opens a panel that swallows the next message,
/// leaves an entry the person's next message can answer, and that message takes a stamp that is not its own. A
/// built-in is pasted only once it is seen to write its row and open nothing; a skill, plugin or custom command is
/// pasted; a name Claude does not list, which covers the built-ins a headless Claude leaves out, is refused, and so is
/// every command while Claude has not answered a listing, which is then asked for again.
/// </summary>
internal sealed partial class ClaudeComposerCommands(ClaudeComposerCommands.Lister list, TimeProvider time) : ITerminalOnlyCommands {
    /// <summary>Null when Claude could not be asked.</summary>
    internal delegate Task<IReadOnlyList<ClaudeCommand>?> Lister(CancellationToken ct);

    /// <summary>Server input runs on the daemon's one sequential dispatch, so one judgement, listing again included, must
    /// not hold it longer.</summary>
    internal static readonly TimeSpan ListWait = TimeSpan.FromSeconds(10);

    readonly Lock                               _lock     = new();
    readonly HashSet<string>                    _relisted = new(StringComparer.Ordinal);
    Task<IReadOnlyList<ClaudeCommand>?>         _listing  = Task.FromResult<IReadOnlyList<ClaudeCommand>?>(null);

    /// <summary>Lists the commands again. A listing that fails or comes back empty keeps the one before it.</summary>
    public Task<IReadOnlyList<ClaudeCommand>?> Refresh(CancellationToken ct) {
        var later = ListAsync(ct);
        lock (_lock) return _listing = KeepAsync(_listing, later);
    }

    public async Task<string?> RefusalAsync(string text, CancellationToken ct) {
        if (CommandName(text) is not { } name || AgentOrchestrator.IsQuitCommand(text)) return null;

        var                                 started = time.GetTimestamp();
        Task<IReadOnlyList<ClaudeCommand>?> listing;
        lock (_lock) listing = _listing;

        var verdict = await JudgeAsync(listing, name, ListWait, ct).ConfigureAwait(false);
        if (verdict is Verdict.Pasted or Verdict.TerminalOnly) return Refused(verdict);

        // Refused at once rather than waiting on a listing that just failed, which would hold the dispatch; the listing
        // is tried again behind the refusal, which asks for a retry.
        if (verdict == Verdict.Failed) {
            ListAgainAfter(listing, ct);
            return Refused(verdict);
        }

        // A name Claude's list lacks gets one more listing, for a skill added since; after that it is refused at once.
        lock (_lock) {
            if (!_relisted.Add(name)) return Refused(verdict);
        }

        var left = ListWait - time.GetElapsedTime(started);

        return Refused(await JudgeAsync(Refresh(ct), name, left > TimeSpan.Zero ? left : TimeSpan.Zero, ct).ConfigureAwait(false));
    }

    /// <summary>Lists again unless a listing has started since <paramref name="failed"/>, so commands sent together start
    /// one probe between them.</summary>
    void ListAgainAfter(Task<IReadOnlyList<ClaudeCommand>?> failed, CancellationToken ct) {
        lock (_lock) {
            if (_listing != failed || !failed.IsCompleted) return;
            _listing = KeepAsync(failed, Task.Run(() => ListAsync(ct), CancellationToken.None));
        }
    }

    static string? Refused(Verdict verdict) => verdict switch {
        Verdict.Pasted => null,
        Verdict.Failed => ITerminalOnlyCommands.Unlisted,
        _              => ITerminalOnlyCommands.Refusal,
    };

    internal static string? CommandName(string text) => Command().Match(text) is { Success: true } match ? match.Groups[1].Value : null;

    async Task<Verdict> JudgeAsync(Task<IReadOnlyList<ClaudeCommand>?> listing, string name, TimeSpan wait, CancellationToken ct) {
        IReadOnlyList<ClaudeCommand>? listed;
        try {
            listed = await listing.WaitAsync(wait, time, ct).ConfigureAwait(false);
        } catch (TimeoutException) {
            return Verdict.Failed;
        }

        if (listed is null) return Verdict.Failed;

        // Nothing listed, or a Claude that marks nothing as built in: there is no list to tell the commands apart by.
        if (!listed.Any(c => c.BuiltIn)) return Verdict.Pasted;

        var matches = listed.Where(c => c.Answers(name)).ToList();
        if (matches.Count == 0) return Verdict.Unlisted;

        return matches.Any(c => c.TerminalOnly) ? Verdict.TerminalOnly : Verdict.Pasted;
    }

    async Task<IReadOnlyList<ClaudeCommand>?> ListAsync(CancellationToken ct) {
        try {
            return await list(ct).ConfigureAwait(false);
        } catch (Exception) {
            return null;
        }
    }

    static async Task<IReadOnlyList<ClaudeCommand>?> KeepAsync(Task<IReadOnlyList<ClaudeCommand>?> earlier, Task<IReadOnlyList<ClaudeCommand>?> later) {
        var listed = await later.ConfigureAwait(false);
        if (listed is { Count: > 0 }) return listed;

        var before = await earlier.ConfigureAwait(false);
        return before is { Count: > 0 } ? before : listed ?? before;
    }

    enum Verdict { Pasted, TerminalOnly, Unlisted, Failed }

    // The first word decides whatever follows it: refusing what Claude would read as prose costs a resend, pasting a
    // command it runs can cost a stamp. A leading absolute path is not a command.
    [GeneratedRegex(@"\A\s*/([A-Za-z0-9][A-Za-z0-9_.:-]*)(?=\s|\z)")]
    private static partial Regex Command();
}
