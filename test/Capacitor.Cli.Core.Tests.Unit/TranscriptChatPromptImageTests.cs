using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Models.Transcripts.Harness.Claude;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Cli.Core.Tests.Unit;

public class TranscriptChatPromptImageTests {
    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    static string ImageBlock => $$$"""{"type":"image","source":{"type":"base64","media_type":"image/png","data":"{{{Convert.ToBase64String(Png)}}}"}}""";

    static string UserLine(string blocks, bool meta = false) =>
        $$$"""{"type":"user","uuid":"{{{Guid.NewGuid()}}}","sessionId":"s1","timestamp":"2026-11-20T14:27:06.821Z"{{{(meta ? ",\"isMeta\":true" : "")}}},"message":{"role":"user","content":[{{{blocks}}}]}}""";

    static ChatProjectionResult ProjectLocal(string line) {
        var chat = TranscriptChat.For("claude")!;
        return chat.ProjectWithInputs(line, 1, DateTimeOffset.UtcNow, chat.CreateContext("s1", null));
    }

    [Test]
    public async Task A_transcript_prompt_keeps_its_text_and_carries_its_images() {
        var result = ProjectLocal(UserLine($$"""{"type":"text","text":"[Image #1] match this"},{{ImageBlock}}"""));

        var row = result.Envelopes.Single();
        await Assert.That(row.Text).IsEqualTo("[Image #1] match this");
        var image = row.Images!.Single();
        await Assert.That(image.ContentType).IsEqualTo("image/png");
        await Assert.That(image.Data).IsEquivalentTo(Png);
        await Assert.That(image.BlobStream).IsNull();
    }

    [Test]
    public async Task A_prompt_of_only_an_image_is_still_the_persons_row() {
        var result = ProjectLocal(UserLine(ImageBlock));

        var row = result.Envelopes.Single();
        await Assert.That(row.Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(row.Text).IsEqualTo("");
        await Assert.That(row.Images!.Count).IsEqualTo(1);
        await Assert.That(result.SubmittedInputs).IsEmpty();
    }

    /// A reminder Claude Code adds is not the person's text, so it does not make their image someone else's.
    [Test]
    public async Task An_image_whose_only_text_is_a_reminder_is_still_the_persons_row() {
        var result = ProjectLocal(UserLine($$$"""{"type":"text","text":"<system-reminder>\nhook context\n</system-reminder>"},{{{ImageBlock}}}"""));

        var row = result.Envelopes.Single();
        await Assert.That(row.Kind).IsEqualTo(AcpEventKind.UserMessage);
        await Assert.That(row.Text).IsEqualTo("");
        await Assert.That(row.Images!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Images_the_harness_injected_show_no_row() =>
        await Assert.That(ProjectLocal(UserLine(ImageBlock, meta: true)).Envelopes).IsEmpty();

    static Value Stored(string stream, string contentType = "image/png") =>
        Value.ForStruct(new Struct {
            Fields = {
                ["stream_name"]  = Value.ForString(stream),
                ["file_name"]    = Value.ForString("attachment-1.png"),
                ["content_type"] = Value.ForString(contentType),
                ["size"]         = Value.ForNumber(7),
            },
        });

    [Test]
    public async Task A_server_read_prompt_names_the_streams_holding_its_images() {
        var id = Guid.NewGuid();
        var slug = new Struct { Fields = { ["attachments"] = Value.ForList(Stored($"Attachment-{id}"), Stored("not-an-attachment-stream")) } };
        var message = new UserMessageReceived { Content = "[Image #1] match this", Extensions = { [ClaudeCodeExtension.Slug] = slug } };

        var result = TranscriptChat.Project(
            new CanonicalEvent(CanonicalEventTypes.UserMessageReceived, message, Guid.NewGuid(), DateTimeOffset.UtcNow), ClaudeChatRules.Instance);

        var image = result.Envelopes.Single().Images!.Single();
        await Assert.That(image.Id).IsEqualTo(id);
        await Assert.That(image.BlobStream).IsEqualTo($"Attachment-{id}");
        await Assert.That(image.FileName).IsEqualTo("attachment-1.png");
        await Assert.That(image.Data).IsNull();
    }
}
