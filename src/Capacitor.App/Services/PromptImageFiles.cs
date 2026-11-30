using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// Fetches a remote prompt image's bytes from the server stream that holds them; null when they cannot be read.
public delegate Task<byte[]?> PromptImageDownload(string blobStream, CancellationToken ct);

/// Keeps the images prompts carried as files, so the chat previews and opens them like any other image.
/// A file is named by the image's id, so each image is written once however often its turn is read.
/// Without a directory, files go to a temp directory created fresh for this instance: one that already exists
/// may be another local user's, readable by them whatever mode is asked for.
public sealed class PromptImageFiles(PromptImageDownload? download = null, string? directory = null) {
    /// For chats with no server to fetch from: one directory for the process, not one per chat.
    public static PromptImageFiles Local { get; } = new();

    readonly Lazy<string?> _root = new(() => CreateRoot(directory));

    /// The image's file, written from its own bytes or fetched first; null when it cannot be had, or is not a
    /// type the chat previews. Runs off the caller's thread, since it touches the disk.
    public Task<string?> FetchAsync(PromptImage image, CancellationToken ct) => Task.Run(async () => {
        if (Extension(image.ContentType) is not { } extension || _root.Value is not { } root) return null;
        var path = Path.Combine(root, image.Id.ToString("N") + extension);
        if (File.Exists(path)) return path;
        var data = image.Data;
        if (data is null && download is not null && image.BlobStream is { } stream) data = await download(stream, ct).ConfigureAwait(false);
        return data is null ? null : Write(path, data);
    }, ct);

    // The file is handed to the system opener, so its extension comes from this list and never from the
    // name the transcript gave it.
    static string? Extension(string contentType) => contentType.ToLowerInvariant() switch {
        "image/png"                 => ".png",
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/gif"                 => ".gif",
        "image/webp"                => ".webp",
        _                           => null,
    };

    static string? CreateRoot(string? directory) {
        try {
            return directory is null ? Directory.CreateTempSubdirectory("kcap-prompt-images-").FullName : Directory.CreateDirectory(directory).FullName;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: prompt images have no directory: {ex.GetType().Name}");
            return null;
        }
    }

    static string? Write(string path, byte[] data) {
        try {
            var partial = $"{path}.{Guid.NewGuid():N}.partial";
            File.WriteAllBytes(partial, data);
            File.Move(partial, path, overwrite: true);
            return path;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.Error.WriteLine($"kcap: prompt image not saved: {ex.GetType().Name}");
            return null;
        }
    }
}
