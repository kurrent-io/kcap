using Capacitor.Cli.Core.Harness.Cursor;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Cursor;

public class CursorDesktopTranscriptTests {
    const string Session = "2866d254-1111-4222-8333-944455556666";

    [TempHome] public required TempHome Home { get; init; }

    CursorPaths Paths => new(Home);

    string Transcript(string project) =>
        Path.Combine(Home.Path, ".grok", "agent-host-daemon", "projects", project, "agent-transcripts", Session, $"{Session}.jsonl");

    void StartSession() => Home.CreateDir(".grok", "agent-host-daemon", "sessions", Session);

    [Test]
    [Arguments(Session)]
    [Arguments("2866d254111142228333944455556666")]
    public async Task A_desktop_transcript_is_found_under_any_project(string sessionId) {
        Home.CreateDir(".grok", "agent-host-daemon", "projects", "empty");
        var path = Home.CreateFile([".grok", "agent-host-daemon", "projects", "ws", "agent-transcripts", Session, $"{Session}.jsonl"]);

        await Assert.That(CursorDesktopTranscript.Find(Paths, sessionId)).IsEqualTo(path);
    }

    [Test]
    public async Task A_session_with_no_desktop_transcript_is_not_found() {
        await Assert.That(CursorDesktopTranscript.Find(Paths, Session)).IsNull();

        Home.CreateFile([".cursor", "projects", "ws", "agent-transcripts", Session, $"{Session}.jsonl"]);

        await Assert.That(CursorDesktopTranscript.Find(Paths, Session)).IsNull();
        await Assert.That(CursorDesktopTranscript.Find(Paths, "not-an-id")).IsNull();
    }

    /// <summary>The app's own naming of a project folder, which the transcript is written under once the first turn ends.</summary>
    [Test]
    [Arguments("/Users/me/dev/repo", "Users-me-dev-repo")]
    [Arguments("/Users/me/dev/repo/", "Users-me-dev-repo")]
    [Arguments("/Users/me/.config/my_app v2", "Users-me-config-my-app-v2")]
    [Arguments(@"C:\Users\me\repo", "C-Users-me-repo")]
    public async Task A_started_desktop_session_names_where_its_transcript_will_be(string workspace, string project) {
        StartSession();

        await Assert.That(CursorDesktopTranscript.Expected(Paths, Session, workspace)).IsEqualTo(Transcript(project));
    }

    /// <summary>A resumed session's file is where it was written, whatever folder the session is in now.</summary>
    [Test]
    public async Task A_desktop_session_with_a_transcript_names_that_one() {
        StartSession();
        var path = Home.CreateFile([".grok", "agent-host-daemon", "projects", "ws", "agent-transcripts", Session, $"{Session}.jsonl"]);

        await Assert.That(CursorDesktopTranscript.Expected(Paths, Session, "/Users/me/repo")).IsEqualTo(path);
        await Assert.That(CursorDesktopTranscript.Expected(Paths, Session, null)).IsEqualTo(path);
    }

    /// <summary>Cursor's CLI runs the same hooks and writes elsewhere, so a session the app does not hold names nothing.</summary>
    [Test]
    public async Task A_session_the_app_does_not_hold_names_no_transcript() =>
        await Assert.That(CursorDesktopTranscript.Expected(Paths, Session, "/Users/me/repo")).IsNull();

    /// <summary>The app hashes these names, so where the transcript will be is left until it is there to find.</summary>
    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("/")]
    [Arguments("long")]
    public async Task A_workspace_whose_folder_name_is_hashed_names_no_transcript(string? workspace) {
        StartSession();

        await Assert.That(CursorDesktopTranscript.Expected(Paths, Session, workspace == "long" ? "/" + new string('a', 256) : workspace)).IsNull();
    }
}
