namespace Capacitor.Client.Tests.Unit;

public class AttachmentFilesTests {
    [Test]
    public async Task Content_types_come_from_the_extension_table() {
        await Assert.That(AttachmentFiles.ContentTypeFor("x.PNG")).IsEqualTo("image/png");
        await Assert.That(AttachmentFiles.ContentTypeFor("x.jpg")).IsEqualTo("image/jpeg");
        await Assert.That(AttachmentFiles.ContentTypeFor("x.pdf")).IsEqualTo("application/pdf");
        await Assert.That(AttachmentFiles.ContentTypeFor("x.cs")).IsEqualTo("text/plain");
        await Assert.That(AttachmentFiles.ContentTypeFor("x.unknownext")).IsEqualTo("application/octet-stream");
    }
}
