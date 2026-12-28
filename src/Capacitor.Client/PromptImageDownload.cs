namespace Capacitor.Client;

/// Fetches a remote prompt image's bytes from the server stream that holds them; null when they cannot be read.
public delegate Task<byte[]?> PromptImageDownload(string blobStream, CancellationToken ct);
