using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Client;

/// What a file attached to a prompt is sent as, and its bytes read no further than the size the server takes.
public static class AttachmentFiles {
    static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase) {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp",
        [".pdf"] = "application/pdf", [".txt"] = "text/plain", [".md"] = "text/plain", [".json"] = "application/json",
        [".csv"] = "text/csv", [".log"] = "text/plain", [".xml"] = "application/xml", [".yaml"] = "text/plain", [".yml"] = "text/plain",
        [".cs"] = "text/plain", [".ts"] = "text/plain", [".js"] = "text/plain", [".py"] = "text/plain", [".go"] = "text/plain",
        [".rs"] = "text/plain", [".java"] = "text/plain", [".rb"] = "text/plain", [".sh"] = "text/plain", [".sql"] = "text/plain",
        [".html"] = "text/plain", [".css"] = "text/plain", [".toml"] = "text/plain", [".ini"] = "text/plain",
    };

    public static string ContentTypeFor(string fileName) =>
        ContentTypes.TryGetValue(Path.GetExtension(fileName), out var type) ? type : "application/octet-stream";

    /// Null when the stream runs past the cap; reading stops at cap + 1 bytes.
    public static async Task<byte[]?> ReadCappedAsync(Stream stream, CancellationToken ct) {
        const long limit = InputWire.MaxAttachmentBytes + 1;
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (ms.Length < limit) {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - ms.Length)), ct).ConfigureAwait(false);
            if (read == 0) return ms.ToArray();
            ms.Write(buffer, 0, read);
        }
        return null;
    }
}
