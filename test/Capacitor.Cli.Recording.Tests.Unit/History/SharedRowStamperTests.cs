using Capacitor.Cli.Recording.History;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Recording.Tests.Unit.History;

public class SharedRowStamperTests {
    readonly Acknowledgements _inner = new();

    /// <summary>A placement is forgotten once it is acknowledged, and the reader that is behind still needs it.</summary>
    [Test]
    public async Task A_line_is_acknowledged_once_both_have_it() {
        var shared = new SharedRowStamper(_inner);

        shared.Sending.Acknowledged(10);
        shared.Keeping.Acknowledged(4);
        shared.Keeping.Acknowledged(4);
        shared.Keeping.Acknowledged(12);

        await Assert.That(_inner.Through).IsEquivalentTo([4, 10], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Sending_stops_waiting_once_nothing_is_kept() {
        var shared = new SharedRowStamper(_inner);

        shared.Sending.Acknowledged(10);
        shared.StopKeeping();
        shared.Sending.Acknowledged(11);

        await Assert.That(_inner.Through).IsEquivalentTo([10, 11], CollectionOrdering.Matching);
    }

    sealed class Acknowledgements : IRowStamper {
        public List<int> Through { get; } = [];

        public Core.LineStamp? StampFor(int lineNumber, string rawLine) => null;

        public void Acknowledged(int throughLine) => Through.Add(throughLine);
    }
}
