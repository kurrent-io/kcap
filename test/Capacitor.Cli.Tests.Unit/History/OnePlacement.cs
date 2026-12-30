using Capacitor.Cli.Core;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>Places one line against a dispatch, and no other.</summary>
sealed class OnePlacement(int line, Guid dispatch) : IRowStamper {
    public LineStamp? StampFor(int lineNumber, string rawLine) => lineNumber == line ? new(lineNumber, dispatch, "agent-1", IsLocal: false) : null;

    public void Acknowledged(int throughLine) { }
}
