using System.Collections.Frozen;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// The slash commands a hosted Claude agent takes from a composer. Every pasted message waits in the input log for the
/// transcript row that answers it, so a command that writes no row, or opens a panel that swallows the next message,
/// leaves an entry the person's next message can answer, and that message takes a stamp that is not its own. A
/// built-in is pasted only once it is seen to write its row and open nothing; a skill, plugin or custom command is
/// pasted; a name Claude does not list, which covers the built-ins a headless Claude leaves out, is refused.
/// </summary>
internal sealed partial class ClaudeComposerCommands(ClaudeComposerCommands.Lister list, TimeProvider time) : ITerminalOnlyCommands {
    internal delegate Task<IReadOnlyList<ClaudeCommand>> Lister(CancellationToken ct);

    static readonly FrozenSet<string> PastedBuiltIns = FrozenSet.Create(StringComparer.Ordinal, "compact", "context");

    /// <summary>Server input runs on the daemon's one sequential dispatch, so one judgement, listing again included, must
    /// not hold it longer.</summary>
    internal static readonly TimeSpan ListWait = TimeSpan.FromSeconds(10);

    readonly Lock                               _lock     = new();
    readonly HashSet<string>                    _relisted = new(StringComparer.Ordinal);
    Task<IReadOnlyList<ClaudeCommand>>          _listing  = Task.FromResult<IReadOnlyList<ClaudeCommand>>([]);

    /// <summary>Lists the commands again. A listing that comes back empty keeps the one before it.</summary>
    public Task<IReadOnlyList<ClaudeCommand>> Refresh(CancellationToken ct) {
        var later = ListAsync(ct);
        lock (_lock) return _listing = KeepAsync(_listing, later);
    }

    public async Task<bool> IsTerminalOnlyAsync(string text, CancellationToken ct) {
        if (CommandName(text) is not { } name || AgentOrchestrator.IsQuitCommand(text)) return false;

        var                                started = time.GetTimestamp();
        Task<IReadOnlyList<ClaudeCommand>> listing;
        lock (_lock) listing = _listing;

        var verdict = await JudgeAsync(listing, name, ListWait, ct).ConfigureAwait(false);
        if (verdict != Verdict.Unlisted) return verdict == Verdict.TerminalOnly;

        // One more listing per name, for a skill added since the last; a name that is still unlisted is refused at once.
        lock (_lock) {
            if (!_relisted.Add(name)) return true;
        }

        var left = ListWait - time.GetElapsedTime(started);

        return await JudgeAsync(Refresh(ct), name, left > TimeSpan.Zero ? left : TimeSpan.Zero, ct).ConfigureAwait(false) != Verdict.Pasted;
    }

    internal static string? CommandName(string text) => Command().Match(text) is { Success: true } match ? match.Groups[1].Value : null;

    async Task<Verdict> JudgeAsync(Task<IReadOnlyList<ClaudeCommand>> listing, string name, TimeSpan wait, CancellationToken ct) {
        IReadOnlyList<ClaudeCommand> listed;
        try {
            listed = await listing.WaitAsync(wait, time, ct).ConfigureAwait(false);
        } catch (TimeoutException) {
            return Verdict.TerminalOnly;
        }

        // Nothing listed, or a Claude that marks nothing as built in: there is no list to tell the commands apart by.
        if (!listed.Any(c => c.BuiltIn)) return Verdict.Pasted;

        var matches = listed.Where(c => c.Answers(name)).ToList();
        if (matches.Count == 0) return Verdict.Unlisted;

        return matches.Any(c => c.BuiltIn && !PastedBuiltIns.Contains(c.Listed.Name)) ? Verdict.TerminalOnly : Verdict.Pasted;
    }

    async Task<IReadOnlyList<ClaudeCommand>> ListAsync(CancellationToken ct) {
        try {
            return await list(ct).ConfigureAwait(false);
        } catch (Exception) {
            return [];
        }
    }

    static async Task<IReadOnlyList<ClaudeCommand>> KeepAsync(Task<IReadOnlyList<ClaudeCommand>> earlier, Task<IReadOnlyList<ClaudeCommand>> later) {
        var listed = await later.ConfigureAwait(false);

        return listed.Count > 0 ? listed : await earlier.ConfigureAwait(false);
    }

    enum Verdict { Pasted, TerminalOnly, Unlisted }

    // The first word decides whatever follows it: refusing what Claude would read as prose costs a resend, pasting a
    // command it runs can cost a stamp. A leading absolute path is not a command.
    [GeneratedRegex(@"\A\s*/([A-Za-z0-9][A-Za-z0-9_.:-]*)(?=\s|\z)")]
    private static partial Regex Command();
}
