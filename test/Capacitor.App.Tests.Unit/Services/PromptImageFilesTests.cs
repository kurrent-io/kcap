using Capacitor.App.Services;
using Capacitor.Cli.Core;

namespace Capacitor.App.Tests.Unit.Services;

public class PromptImageFilesTests {
    [TempDir] public required TempDir Tmp { get; init; }

    /// The file goes to the system opener, so a type the chat does not preview never becomes one, whatever its name.
    [Test]
    [Arguments("image/svg+xml")]
    [Arguments("application/x-sh")]
    public async Task An_image_of_a_type_the_chat_does_not_preview_is_never_written(string contentType) {
        var files = new PromptImageFiles(Tmp.PathTo("images"), (_, _) => Task.FromResult<byte[]?>([1, 2, 3]));
        var image = new PromptImage(Guid.NewGuid(), "run.png", contentType, Data: [1, 2, 3], BlobStream: "Attachment-x");

        await Assert.That(files.Existing(image)).IsNull();
        await Assert.That(await files.FetchAsync(image, CancellationToken.None)).IsNull();
        await Assert.That(Directory.Exists(Tmp.PathTo("images"))).IsFalse();
    }

    [Test]
    public async Task An_image_already_fetched_is_not_fetched_again() {
        var fetches = 0;
        var files = new PromptImageFiles(Tmp.PathTo("images"), (_, _) => { fetches++; return Task.FromResult<byte[]?>([7]); });
        var image = new PromptImage(Guid.NewGuid(), "a.png", "image/png", BlobStream: "Attachment-x");

        var first = await files.FetchAsync(image, CancellationToken.None);
        var second = await files.FetchAsync(image, CancellationToken.None);

        await Assert.That(second).IsEqualTo(first);
        await Assert.That(File.ReadAllBytes(first!)).IsEquivalentTo(new byte[] { 7 });
        await Assert.That(fetches).IsEqualTo(1);
    }
}
