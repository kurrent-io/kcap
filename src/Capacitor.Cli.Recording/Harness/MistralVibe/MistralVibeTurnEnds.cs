namespace Capacitor.Cli.Recording.Harness.MistralVibe;

/// <summary>Yields each finished turn of one session once, however often its store is read.</summary>
internal sealed class MistralVibeTurnEnds {
    string? _finished;
    string? _posted;

    public void Saw(string? finishedTurn) => _finished = finishedTurn;

    public bool TakeUnposted() {
        if (_finished is null || _finished == _posted) return false;

        _posted = _finished;
        return true;
    }
}
