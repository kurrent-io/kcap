using System.Reactive.Subjects;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// The message a hosted agent is writing shows below the journal's rows, and the journal's finished
/// message takes its place.
public partial class ChatTabViewModelTests {
    static string Line(AcpEventEnvelope envelope) => EnvelopeJournalFormat.Write(envelope);

    static AgentStatusDto JournalAgent(string path) =>
        Agent("a1", "codex", hasTerminal: false) with { TranscriptPath = path, TranscriptFormat = TranscriptFormats.Envelopes };

    static string[] Replies(ChatTabViewModel chat) =>
        [.. chat.Items.OfType<AssistantTextItem>().Select(static item => item.IsLive ? $"live: {item.Text}" : item.Text)];

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_reply_grows_and_its_finished_message_replaces_it_once() {
        await RunOnUiAsync(async () => {
            var path = Tmp.CreateFile("j.jsonl", [Line(new(Kind: AcpEventKind.UserMessage, Text: "Explain this repository"))]);
            var pieces = new Subject<LiveReply?>();
            var h = new Harness(TranscriptChat.Journal, liveReply: pieces);
            await h.PushAsync(JournalAgent(path));

            pieces.OnNext(new("m1", "It has"));
            pieces.OnNext(new("m1", "It has three parts"));
            await Assert.That(Replies(h.Chat)).IsEquivalentTo(["live: It has three parts"]);

            File.AppendAllText(path, Line(new(Kind: AcpEventKind.AssistantText, Text: "It has three parts: the CLI and the daemon.", ItemId: "m1")) + "\n");
            await h.TickAsync();
            await Assert.That(Replies(h.Chat)).IsEquivalentTo(["It has three parts: the CLI and the daemon."]);

            pieces.OnNext(new("m1", "It has three parts: the"));
            await Assert.That(Replies(h.Chat)).IsEquivalentTo(["It has three parts: the CLI and the daemon."]);
            await h.TeardownAsync();
        });
    }
}
