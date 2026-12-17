using Capacitor.Cli.Core.Harness.Cursor;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Cursor;

public class CursorDesktopSessionTests {
    const string Session = "2866d254-1111-4222-8333-944455556666";

    [TempHome] public required TempHome Home { get; init; }

    CursorDesktopSession? Read() => CursorDesktopSession.Read(new CursorPaths(Home), Session);

    void Meta(string json) => Home.CreateFile([".grok", "agent-host-daemon", "sessions", Session, "meta.json"], json);

    [Test]
    public async Task The_apps_record_names_the_workspace_and_the_start() {
        Meta("""{"schemaVersion":1,"createdAtMs":1797439858006,"workspacePaths":["/Users/me/repo","/Users/me/other"]}""");

        await Assert.That(Read()).IsEqualTo(new CursorDesktopSession("/Users/me/repo", DateTimeOffset.FromUnixTimeMilliseconds(1797439858006)));
    }

    [Test]
    [Arguments("""{"schemaVersion":1}""")]
    [Arguments("""{"createdAtMs":"soon","workspacePaths":[7]}""")]
    [Arguments("""{"createdAtMs":99999999999999999,"workspacePaths":[]}""")]
    public async Task A_record_missing_either_leaves_it_unknown(string json) {
        Meta(json);

        await Assert.That(Read()).IsEqualTo(new CursorDesktopSession(null, null));
    }

    [Test]
    public async Task No_readable_record_is_no_session() {
        await Assert.That(Read()).IsNull();

        Meta("{");

        await Assert.That(Read()).IsNull();
    }
}
