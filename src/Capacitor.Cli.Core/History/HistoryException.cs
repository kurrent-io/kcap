namespace Capacitor.Cli.Core.History;

/// <summary>The store could not do what was asked, and nothing it was asked to commit can be assumed stored or lost: the
/// caller reads the checkpoint again.</summary>
public sealed class HistoryException(HistoryBlockReason reason, string message, Exception? inner = null) : Exception(message, inner) {
    public HistoryBlockReason Reason { get; } = reason;
}
