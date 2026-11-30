using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// Fetches a remote prompt image's bytes from the server stream that holds them; null when they cannot be read.
public delegate Task<byte[]?> PromptImageDownload(string blobStream, CancellationToken ct);

/// Keeps the images prompts carried as files, so the chat previews and opens them like any other image.
/// A file is named by the image's id, so each image is written once however often its turn is read.
public sealed class PromptImageFiles(string directory, PromptImageDownload? download = null) {
    public static string DefaultDirectory => Path.Combine(Path.GetTempPath(), $"kcap-prompt-images-{Environment.UserName}");

    /// The image's file when it is already written or its bytes are at hand; null when it must be fetched first,
    /// or is not a type the chat previews.
    public string? Existing(PromptImage image) {
        if (PathOf(image) is not { } path) return null;
        if (File.Exists(path)) return path;
        return image.Data is { } data ? Write(path, data) : null;
    }

    public async Task<string?> FetchAsync(PromptImage image, CancellationToken ct) {
        if (Existing(image) is { } existing) return existing;
        if (download is null || image.BlobStream is not { } stream || PathOf(image) is not { } path) return null;
        return await download(stream, ct).ConfigureAwait(false) is { } data ? Write(path, data) : null;
    }

    // The file is handed to the system opener, so its extension comes from this list and never from the
    // name the transcript gave it.
    string? PathOf(PromptImage image) => image.ContentType.ToLowerInvariant() switch {
        "image/png"               => Path.Combine(directory, image.Id.ToString("N") + ".png"),
        "image/jpeg" or "image/jpg" => Path.Combine(directory, image.Id.ToString("N") + ".jpg"),
        "image/gif"               => Path.Combine(directory, image.Id.ToString("N") + ".gif"),
        "image/webp"              => Path.Combine(directory, image.Id.ToString("N") + ".webp"),
        _                         => null,
    };

    string? Write(string path, byte[] data) {
        try {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
