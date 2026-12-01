using Capacitor.Cli.Core.GroupChats;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>A hosted agent's current <see cref="AgentPostures"/> token.</summary>
internal sealed class AgentPostureState {
    string _current;

    public AgentPostureState(string posture = AgentPostures.Write) {
        if (!IsKnown(posture)) throw new ArgumentOutOfRangeException(nameof(posture), posture, "not an agent posture");

        _current = posture;
    }

    public string Current => Volatile.Read(ref _current);

    public static bool IsKnown(string? posture) => posture is AgentPostures.ReadOnly or AgentPostures.Write;

    /// <returns>False, changing nothing, for a token that is not a posture.</returns>
    public bool TrySet(string posture) {
        if (!IsKnown(posture)) return false;

        Volatile.Write(ref _current, posture);

        return true;
    }
}
