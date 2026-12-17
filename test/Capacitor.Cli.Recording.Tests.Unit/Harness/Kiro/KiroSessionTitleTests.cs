using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Recording.Harness.Kiro;

namespace Capacitor.Cli.Recording.Tests.Unit.Harness.Kiro;

public class KiroSessionTitleTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task Title_reads_as_auto() {
        var path = Tmp.CreateFile("session.json", """{"title":"t"}""");

        var title = new KiroSessionTitle(path).Read();

        await Assert.That(title!.Title).IsEqualTo("t");
        await Assert.That(title.Kind).IsEqualTo(HarnessTitleKind.Auto);
    }

    [Test]
    public async Task Blank_title_reads_null() {
        await Assert.That(new KiroSessionTitle(Tmp.CreateFile("session.json", """{"title":""}""")).Read()).IsNull();
    }

    [Test]
    public async Task Missing_file_reads_null() {
        await Assert.That(new KiroSessionTitle(Tmp.PathTo("absent.json")).Read()).IsNull();
    }

    [Test]
    public async Task Does_not_record_change_time() {
        await Assert.That(new KiroSessionTitle(Tmp.PathTo("absent.json")).RecordsChangeTime).IsFalse();
    }

    [Test]
    public async Task Reads_while_a_writer_holds_the_file() {
        var path = Tmp.CreateFile("session.json", """{"title":"live"}""");

        await using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        await Assert.That(new KiroSessionTitle(path).Read()!.Title).IsEqualTo("live");
    }

    /// <summary>Kiro titles a Kiro Crew session with its prompt's first line, which is Crew's envelope, not the
    /// person's words; with no title the session is named from its first request instead.</summary>
    [Test]
    [Arguments("[SESSION CONTEXT -- background reference only, NOT a task to act on")]
    [Arguments("[AGENT SYSTEM PROMPT]")]
    [Arguments("[Hook context]")]
    public async Task A_crew_envelope_title_reads_null(string title) {
        var path = Tmp.CreateFile("session.json", $$"""{"title":"{{title}}"}""");

        await Assert.That(new KiroSessionTitle(path).Read()).IsNull();
    }

    /// <summary>KAS writes this before the first prompt; read as a title, it would name every Crew chat.</summary>
    [Test]
    public async Task The_engines_placeholder_title_reads_null() {
        var path = Tmp.CreateFile("session.json", """{"title":"New Session"}""");

        await Assert.That(new KiroSessionTitle(path).Read()).IsNull();
    }
}
