using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Transcripts;

/// <summary>A usage a record reported and its projection left out, because it repeats the record before it.</summary>
/// <param name="Usage">In the JSON form of <see cref="CanonicalBatchEvent.Usage"/>.</param>
public sealed record RepeatedUsage(
        [property: JsonPropertyName("usage")] JsonElement Usage,
        [property: JsonPropertyName("cache_creation_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? CacheCreationTokens
    );
