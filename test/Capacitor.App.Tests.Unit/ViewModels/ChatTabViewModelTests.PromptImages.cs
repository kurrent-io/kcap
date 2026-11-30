using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

public partial class ChatTabViewModelTests {
    static readonly byte[] PastedPng = [0x89, 0x50, 0x4E, 0x47, 4, 5, 6];

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task An_image_pasted_into_a_local_prompt_previews_and_opens() {
        await RunOnUiAsync(async () => {
            var image = $$$"""{"type":"image","source":{"type":"base64","media_type":"image/png","data":"{{{Convert.ToBase64String(PastedPng)}}}"}}""";
            var path = Tmp.CreateFile("pasted.jsonl", [
                $$$"""{"type":"user","uuid":"{{{Guid.NewGuid()}}}","sessionId":"s1","message":{"role":"user","content":[{"type":"text","text":"[Image #1] like this"},{{{image}}}]}}""",
            ]);
            var time = new FakeTimeProvider();
            var opener = new RecordingOpener();
            using var session = new BehaviorSubject<ChatSessionInfo>(Session("s1"));
            var chat = new ChatTabViewModel(
                "a1", AgentOrigin.Local, session, Observable.Return<string[]?>(null),
                new AcceptingChatInput(), new NoAttachmentUploader(),
                _ => new LocalTranscriptFeed(path, TranscriptChat.For("claude")!, "a1", time, _ => { }),
                opener, time, new FakePermissionService(), new SessionRuns(time), promptImages: new PromptImageFiles(directory: Tmp.PathTo("images")));
            try {
                await (chat.PendingReadForTesting ?? throw new InvalidOperationException("The session did not start its transcript read."));
                var turn = (UserTurnItem)chat.Items.Single();
                await Assert.That(turn.Text).IsEqualTo("[Image #1] like this");
                var attachment = turn.Attachments.Single();
                await WaitUntilAsync(() => attachment.PreviewPath is not null, what: "the written image");
                var preview = attachment.PreviewPath;
                await Assert.That(File.ReadAllBytes(preview!)).IsEquivalentTo(PastedPng);

                chat.OpenAttachmentCommand.Execute(turn.Attachments[0]).Subscribe();
                await Assert.That(opener.Opened).IsEquivalentTo(new[] { preview });
            } finally {
                await chat.TeardownAsync();
            }
        });
    }

    /// The server keeps a prompt's images apart from the message, so the row shows first and the image
    /// joins it once fetched; one that cannot be fetched stays its file name.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_server_read_prompt_fetches_its_images_into_the_row() {
        await RunOnUiAsync(async () => {
            var fetched = Guid.NewGuid();
            var missing = Guid.NewGuid();
            var requested = new List<string>();
            var gate = new TaskCompletionSource();
            var images = new PromptImageFiles(async (stream, _) => {
                lock (requested) requested.Add(stream);
                await gate.Task;
                return stream == $"Attachment-{fetched}" ? PastedPng : null;
            }, Tmp.PathTo("images"));
            static string Stored(Guid id) => $$"""{"stream_name":"Attachment-{{id}}","file_name":"attachment-{{id.ToString()[..8]}}.png","content_type":"image/png","size":7}""";
            var payload = """{"content":"[Image #1] [Image #2] like this","extensions":{"claude_code":{"attachments":["""
                + Stored(fetched) + "," + Stored(missing) + "]}}}";
            using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
            var time = new FakeTimeProvider();
            var server = new FakeSessionEvents(RemoteFixtures.Event(0, CanonicalEventTypes.UserMessageReceived, payload));
            var chat = new ChatTabViewModel("a1", AgentOrigin.Remote, Observable.Return(Ended("s1")), Observable.Return<string[]?>(null),
                new AcceptingChatInput(), new NoAttachmentUploader(),
                key => new RemoteTranscriptFeed(key, "claude", access, server.Reader, new FakeServerLane(), time, _ => { }, prefetch: 0),
                new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time), promptImages: images);
            try {
                await WaitUntilAsync(() => chat.Items.Count > 0, what: "the prompt");
                var turn = (UserTurnItem)chat.Items.Single();
                await Assert.That(turn.Attachments.Select(a => a.PreviewPath)).IsEquivalentTo(new string?[] { null, null });

                string[] Requested() { lock (requested) return [.. requested]; }
                await WaitUntilAsync(() => Requested().Length == 2, what: "both images requested");
                await Assert.That(Requested()).IsEquivalentTo(new[] { $"Attachment-{fetched}", $"Attachment-{missing}" });

                gate.SetResult();
                await WaitUntilAsync(() => turn.Attachments[0].PreviewPath is not null, what: "the fetched image");
                await Assert.That(File.ReadAllBytes(turn.Attachments[0].PreviewPath!)).IsEquivalentTo(PastedPng);
                await Assert.That(turn.Attachments[1].PreviewPath).IsNull();
                await Assert.That(turn.Attachments[1].FileName).IsEqualTo($"attachment-{missing.ToString()[..8]}.png");
            } finally {
                await chat.TeardownAsync();
            }
        });
    }
}
