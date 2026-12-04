using System.Reactive.Subjects;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using TUnit.Assertions.Enums;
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

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Opening_mid_reply_shows_the_finished_messages_then_the_reply_so_far() {
        await RunOnUiAsync(async () => {
            var path = Tmp.CreateFile("j.jsonl", [
                Line(new(Kind: AcpEventKind.UserMessage, Text: "Explain this repository")),
                Line(new(Kind: AcpEventKind.AssistantText, Text: "It has three parts.", ItemId: "m1")),
                Line(new(Kind: AcpEventKind.UserMessage, Text: "And the daemon?")),
            ]);
            var h = new Harness(TranscriptChat.Journal, liveReply: new BehaviorSubject<LiveReply?>(new("m2", "The daemon starts agents")));
            await h.PushAsync(JournalAgent(path));

            await Assert.That(h.Chat.Items.Select(static item => item switch {
                UserTurnItem user => user.Text,
                AssistantTextItem { IsLive: true } live => $"live: {live.Text}",
                AssistantTextItem reply => reply.Text,
                _ => item.GetType().Name,
            })).IsEquivalentTo(["Explain this repository", "It has three parts.", "And the daemon?", "live: The daemon starts agents"],
                CollectionOrdering.Matching);
            await h.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_watch_that_ends_takes_the_reply_so_far_away() {
        await RunOnUiAsync(async () => {
            var path = Tmp.CreateFile("j.jsonl", [Line(new(Kind: AcpEventKind.UserMessage, Text: "Explain this repository"))]);
            var pieces = new Subject<LiveReply?>();
            var h = new Harness(TranscriptChat.Journal, liveReply: pieces);
            await h.PushAsync(JournalAgent(path));

            pieces.OnNext(new("m1", "It has"));
            pieces.OnNext(null);

            await Assert.That(Replies(h.Chat)).IsEmpty();
            await h.TeardownAsync();
        });
    }
}
