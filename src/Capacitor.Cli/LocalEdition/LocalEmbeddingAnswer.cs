namespace Capacitor.Cli.LocalEdition;

/// <summary>What setup does about semantic search.</summary>
abstract record LocalEmbeddingAnswer {
    LocalEmbeddingAnswer() { }

    /// <summary>Embed with Ollama when it runs here. A null <paramref name="Model"/> keeps the configured model, or
    /// takes <see cref="OllamaClient.DefaultModel"/> when there is none.</summary>
    public sealed record Ollama(string? Model) : LocalEmbeddingAnswer;

    /// <summary>No embeddings: search works by keyword, and a configured model is removed.</summary>
    public sealed record Skip : LocalEmbeddingAnswer;

    /// <summary>Embed with the built-in model, downloading it when it is not in place.</summary>
    public sealed record Builtin : LocalEmbeddingAnswer;

    /// <summary>Embed with Cohere through the server's Cohere connection. Nothing is probed: while the connection cannot
    /// embed, the server searches by keyword.</summary>
    public sealed record Cohere : LocalEmbeddingAnswer;

    /// <summary>Nobody chose: a recorded choice stands, and with none recorded Ollama is used when it answers and the
    /// built-in model otherwise.</summary>
    public sealed record Default : LocalEmbeddingAnswer;
}
