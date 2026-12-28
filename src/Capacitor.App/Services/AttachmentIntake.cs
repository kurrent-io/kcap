using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.App.Services;

/// Turns clipboard, drop and picker payloads into staged chips. Pure over Avalonia's data-transfer and
/// storage types so it needs no clipboard to test.
public static class AttachmentIntake {
    public static IntakeKind Classify(IReadOnlyList<DataFormat> formats, bool hasNonBlankText) {
        if (formats.Contains(DataFormat.File)) return IntakeKind.Files;
        if (formats.Contains(DataFormat.Text) && hasNonBlankText) return IntakeKind.Text;
        if (formats.Contains(DataFormat.Bitmap)) return IntakeKind.Bitmap;
        return IntakeKind.Nothing;
    }

    /// <paramref name="capacity"/> is the prompt's free slots: nothing past it is opened, since bytes
    /// the tray would refuse anyway are bytes held for nothing.
    public static async Task<IntakeResult> ReadFilesAsync(IEnumerable<IStorageItem> items, int capacity, CancellationToken ct) {
        var accepted = new List<StagedAttachment>();
        var refused = new List<IntakeRefusal>();
        foreach (var item in items) {
            ct.ThrowIfCancellationRequested();
            if (item is not IStorageFile file) { refused.Add(new(item.Name, "is a folder")); continue; }
            if (accepted.Count >= capacity) { refused.Add(new(file.Name, AttachmentTray.CapReason)); continue; }
            try {
                var props = await file.GetBasicPropertiesAsync().ConfigureAwait(false);
                if (props.Size is > InputWire.MaxAttachmentBytes) { refused.Add(new(file.Name, AttachmentTray.SizeReason)); continue; }
                await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
                var bytes = await AttachmentFiles.ReadCappedAsync(stream, ct).ConfigureAwait(false);
                if (bytes is null) { refused.Add(new(file.Name, AttachmentTray.SizeReason)); continue; }
                accepted.Add(new StagedAttachment(file.Name, AttachmentFiles.ContentTypeFor(file.Name), bytes));
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (Exception) {
                refused.Add(new(item.Name, "could not be read"));
            }
        }
        return new IntakeResult(accepted, refused);
    }

    public static IntakeResult FromBitmap(Bitmap bitmap, TimeProvider time) {
        using var ms = new MemoryStream();
        bitmap.Save(ms, PngBitmapEncoderOptions.Default);
        return FromPngBytes(ms.ToArray(), time);
    }

    internal static IntakeResult FromPngBytes(byte[] png, TimeProvider time) {
        var name = $"pasted-image-{time.GetUtcNow():yyyyMMdd-HHmmss}.png";
        return png.LongLength > InputWire.MaxAttachmentBytes
            ? new IntakeResult([], [new(name, AttachmentTray.SizeReason)])
            : new IntakeResult([new StagedAttachment(name, "image/png", png)], []);
    }
}
