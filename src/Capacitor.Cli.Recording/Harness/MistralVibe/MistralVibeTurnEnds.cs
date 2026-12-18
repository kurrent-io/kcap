namespace Capacitor.Cli.Recording.Harness.MistralVibe;

/// <summary>Yields each finished turn of one session once, however often its store is read.</summary>
internal sealed class MistralVibeTurnEnds {
    string? _finished;
    string? _posted;

    public void Saw(string? finishedTurn) => _finished = finishedTurn;

    /// <param name="delivered">Whether the server has taken everything the turn wrote; until it has, the turn stays unposted.</param>
    public bool TakeUnposted(Func<bool> delivered) {
        if (_finished is null || _finished == _posted || !delivered()) return false;

        _posted = _finished;
        return true;
    }
}
