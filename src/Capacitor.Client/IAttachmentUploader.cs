namespace Capacitor.Client;

public interface IAttachmentUploader {
    Task<UploadOutcome> UploadAsync(IReadOnlyList<StagedAttachment> files, CancellationToken ct);
}
