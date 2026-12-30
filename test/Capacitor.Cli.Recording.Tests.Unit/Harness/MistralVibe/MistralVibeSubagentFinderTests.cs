using Capacitor.Cli.Recording.Harness.MistralVibe;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Recording.Tests.Unit.Harness.MistralVibe;

public class MistralVibeSubagentFinderTests {
    const string Parent = "43556837-5370-f44a-5a5d-c290406ac0da";
    const string Child  = "child-e4bf9f086b0cc6f56cb7f9ad";

    [TempDir] public required TempDir Tmp { get; init; }

    readonly FakeTimeProvider _time = new();
    readonly List<string>     _log  = [];

    MistralVibeSubagentFinder Finder() => new(_time, _log.Add);

    string ParentDir => Tmp.PathTo(Parent);

    void LayOutChild(string child, string parent, string? root = null, string kind = "subagent") =>
        Tmp.CreateFile($"{child}/listing-summary.json",
            $$"""{"entry":{"session_id":"{{child}}","identity":{"kind":"{{kind}}","session_id":"{{child}}","root_session_id":"{{root ?? parent}}","parent_session_id":"{{parent}}","depth":1} } }""");

    string[] Ready(MistralVibeSubagentFinder finder) => [.. finder.Ready(ParentDir).Select(s => $"{s.ChildSessionId}:{s.AgentType}")];

    [Test]
    public async Task A_child_its_parent_named_is_ready_at_once_under_its_type() {
        LayOutChild(Child, Parent);
        var finder = Finder();
        finder.Name([new(Child, "explore")]);

        await Assert.That(Ready(finder)).IsEquivalentTo([$"{Child}:explore"]);
        await Assert.That(_log).IsEmpty();
    }

    /// <summary>The spawn line is one Vibe release away from a new name, so a child's own word for its parent is enough.</summary>
    [Test]
    public async Task A_child_its_parent_never_names_is_found_and_said_aloud_once() {
        LayOutChild(Child, Parent);
        var finder = Finder();

        await Assert.That(Ready(finder)).IsEmpty().Because("the parent's spawn may still be on its way with the type");

        _time.Advance(TimeSpan.FromSeconds(6));
        await Assert.That(Ready(finder)).IsEquivalentTo([$"{Child}:"]);

        _time.Advance(TimeSpan.FromSeconds(6));
        Ready(finder);
        await Assert.That(_log.Count(l => l.Contains(Child))).IsEqualTo(1);
    }

    [Test]
    public async Task A_child_of_a_child_belongs_to_the_session_they_share() {
        LayOutChild(Child, "child-aaaa", root: Parent);

        await Assert.That(MistralVibeSubagentFinder.BySession(Tmp.Path)[Parent].Select(s => s.ChildSessionId)).IsEquivalentTo([Child]);
    }

    [Test]
    public async Task Another_sessions_child_is_left_alone() {
        LayOutChild(Child, "7d13382e-cc2b-d3da-d47d-c7f3637e5bb8");
        LayOutChild("child-bbbb", Parent, kind: "primary");
        var finder = Finder();
        Ready(finder);
        _time.Advance(TimeSpan.FromMinutes(1));

        await Assert.That(Ready(finder)).IsEmpty();
        await Assert.That(MistralVibeSubagentFinder.BySession(Tmp.Path)[Parent]).IsEmpty();
    }

    /// <summary>Vibe is still writing the file when a child first shows up, so one that cannot be read yet is tried again.</summary>
    [Test]
    public async Task A_half_written_child_is_found_once_it_can_be_read() {
        Tmp.CreateFile($"{Child}/listing-summary.json", """{"entry":{"iden""");
        var finder = Finder();
        Ready(finder);

        LayOutChild(Child, Parent);
        _time.Advance(TimeSpan.FromSeconds(6));
        Ready(finder);
        _time.Advance(TimeSpan.FromSeconds(6));

        await Assert.That(Ready(finder)).IsEquivalentTo([$"{Child}:"]);
    }

    [Test]
    public async Task A_named_child_with_no_store_is_said_aloud_once_and_found_if_it_appears() {
        var finder = Finder();
        finder.Name([new(Child, "explore")]);

        await Assert.That(Ready(finder)).IsEmpty();
        await Assert.That(_log).IsEmpty();

        for (var i = 0; i < 3; i++) {
            _time.Advance(TimeSpan.FromSeconds(30));
            Ready(finder);
        }

        await Assert.That(_log.Count(l => l.Contains(Child))).IsEqualTo(1);

        LayOutChild(Child, Parent);
        await Assert.That(Ready(finder)).IsEquivalentTo([$"{Child}:explore"]);
    }
}
