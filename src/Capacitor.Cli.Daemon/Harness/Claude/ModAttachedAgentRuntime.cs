using System.Globalization;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// A Claude Code session steered through the kcap-steering mod. The daemon started no process and holds no
/// terminal, so this offers no output, keys, raw input or resize, and stopping it touches nothing in the process: no
/// signal, no write. What it carries is the dispatches the server pushed for it, held in memory until the server
/// confirms a handover to the mod, each with the connection it came on, since nothing pushed on another connection may
/// be handed over, and an interrupt waiting for the mod's next poll.
/// </summary>
/// <param name="connectionId">The server connection now open, read as each dispatch arrives.</param>
internal sealed class ModAttachedAgentRuntime(ModAttachmentRecord attachment, Func<string?> connectionId, TimeProvider time) : IHostedAgentRuntime {
    readonly Lock _gate = new();
    readonly List<(Guid DispatchId, string Text, string? ConnectionId)> _held = [];
    ModAttachmentRecord _attachment = attachment;
    long _lastBeat = time.GetTimestamp();
    int _handingOver;
    int _idle = Unpolled;
    string? _turn;
    long? _interruptedAt;
    string? _interruptedTurn;
    bool _handedOut;
    string? _handedOutTurn;

    const int Unpolled = -1, Busy = 0, Idle = 1;

    public ModAttachmentRecord Attachment { get { lock (_gate) return _attachment; } }

    /// <summary>Whether the server, on its latest registration, let the owner answer the prompts held for this agent.</summary>
    public bool RemoteApprovals { get; set; }

    /// <summary>What the latest registration answered of <see cref="RemoteApprovals"/>, kept across a lost connection:
    /// the prompts held under it wait to learn whether the next registration says the same.</summary>
    public bool Granted { get; set; }

    public string AgentId => Attachment.AgentId;

    public string ProcessKey => Attachment.ProcessKey;

    public string Vendor => "claude";

    public string RuntimeTransport => ServerConnection.ModTransport;

    /// <summary>The pid the mod's process key starts with; never signalled.</summary>
    public int Pid => PidOf(Attachment.ProcessKey);

    public bool HasExited => false;

    public int? ExitCode => null;

    public bool EmitsTerminalOutput => false;

    public IAsyncEnumerable<byte[]> ReadOutputAsync(CancellationToken ct = default) => AsyncEnumerable.Empty<byte[]>();

    /// <summary>Refused: only a dispatch the server can confirm handing over may reach the mod.</summary>
    public Task SendUserInputAsync(string text) =>
        throw new InputNotAdmittedException("an attached session takes only server dispatches, through its mod");

    /// <summary>Holds the dispatch for the mod and returns at once: it moves only when the mod asks and the server
    /// confirms, never from the server's push.</summary>
    public Task SendDispatchedInputAsync(string text, Guid dispatchId, bool waitForWrite) {
        var arrivedOn = connectionId();

        lock (_gate) {
            if (_held.All(h => h.DispatchId != dispatchId)) _held.Add((dispatchId, text, arrivedOn));
        }

        return Task.CompletedTask;
    }

    public Task SendSpecialKeyAsync(string key) =>
        Task.FromException(new NotSupportedException("an attached session takes no keys: it is steered through its mod"));

    public Task SendRawInputAsync(byte[] data) =>
        Task.FromException(new NotSupportedException("an attached session takes no raw input: it is steered through its mod"));

    public void Resize(ushort cols, ushort rows) { }

    public Task RequestGracefulStopAsync() => Task.CompletedTask;

    public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;

    public Task TerminateAsync(TimeSpan? timeout = null) => Task.CompletedTask;

    public ValueTask DisposeAsync() {
        DropHeld();

        return ValueTask.CompletedTask;
    }

    /// <summary>The same process attached again: what it holds stays, since the server keeps what was pushed on this
    /// connection.</summary>
    public void Reattach(ModAttachmentRecord again) {
        lock (_gate) _attachment = again;
        Beat();
    }

    public void Beat() => Volatile.Write(ref _lastBeat, time.GetTimestamp());

    /// <summary>Which turn the mod's poll runs; a mod too old to say names none. With none running, a queued interrupt
    /// has nothing left to stop.</summary>
    public void Polled(bool idle, string? turnId = null) {
        lock (_gate) {
            _turn = idle ? null : turnId;
            if (idle) _interruptedAt = null;
        }
    }

    /// <summary>Queues an interrupt for the turn the mod's last poll ran; dropped, and false, when that poll ran none.</summary>
    public bool QueueInterrupt() {
        lock (_gate) {
            if (AwaitingInput == true) return false;

            _interruptedAt   = time.GetTimestamp();
            _interruptedTurn = _turn;

            return true;
        }
    }

    /// <summary>Takes the queued interrupt, if it is younger than <paramref name="lifetime"/> and the poll runs the turn it
    /// was queued for: one queued for a turn that has since ended must not stop the next.</summary>
    public bool TakeInterrupt(TimeSpan lifetime, string? turnId = null) {
        lock (_gate) {
            if (_interruptedAt is not { } at) return false;

            _interruptedAt = null;

            return time.GetElapsedTime(at) < lifetime && _interruptedTurn == turnId;
        }
    }

    /// <summary>The interrupt went out to the mod for <paramref name="turnId"/>.</summary>
    public void HandedInterrupt(string? turnId) {
        lock (_gate) (_handedOut, _handedOutTurn) = (true, turnId);
    }

    /// <summary>Takes the interrupt handed out, when the mod's report names its turn: true once per interrupt.</summary>
    public bool TakeHandedInterrupt(string? turnId) {
        lock (_gate) {
            if (!_handedOut || _handedOutTurn != turnId) return false;

            (_handedOut, _handedOutTurn) = (false, null);

            return true;
        }
    }

    public TimeSpan SilentFor => time.GetElapsedTime(Volatile.Read(ref _lastBeat));

    /// <summary>Whether the session is between turns, as its mod last polled; null before its first poll.</summary>
    public bool? AwaitingInput => Volatile.Read(ref _idle) switch { Idle => true, Busy => false, _ => null };

    /// <returns>Whether the poll changed it.</returns>
    public bool NotePolled(bool idle) {
        var now = idle ? Idle : Busy;

        return Interlocked.Exchange(ref _idle, now) != now;
    }

    /// <summary>The oldest dispatch held on <paramref name="current"/>; any held from another connection is dropped
    /// first, since the server rejected it with that connection.</summary>
    public (Guid DispatchId, string Text)? OldestHeld(string? current) {
        lock (_gate) {
            _held.RemoveAll(h => h.ConnectionId is null || h.ConnectionId != current);

            return _held.Count == 0 ? null : (_held[0].DispatchId, _held[0].Text);
        }
    }

    public void RemoveHeld(Guid dispatchId) {
        lock (_gate) _held.RemoveAll(h => h.DispatchId == dispatchId);
    }

    public int HeldCount { get { lock (_gate) return _held.Count; } }

    public void DropHeld() {
        lock (_gate) _held.Clear();
    }

    /// <summary>One handover at a time: two polls racing would ask the server twice for one dispatch and could hand it
    /// to the mod twice.</summary>
    public bool TryBeginHandover() => Interlocked.CompareExchange(ref _handingOver, 1, 0) == 0;

    public void EndHandover() => Volatile.Write(ref _handingOver, 0);

    /// <summary>The pid a process key built as <c>pid:start time</c> starts with; 0 for any other shape.</summary>
    internal static int PidOf(string processKey) {
        var colon = processKey.IndexOf(':');

        return colon > 0 && int.TryParse(processKey.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0;
    }
}
