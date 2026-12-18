using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Capacitor.Models.Transcripts;

/// Reads the values of a saved TranscriptContext, failing the one way its callers handle.
static class ContinuationText {
    public static Guid Id(string value) =>
        Guid.TryParseExact(value, "N", out var id) ? id : throw new FormatException("A saved id is not one");

    public static T Value<T>(string json, JsonTypeInfo<T> type) where T : class {
        try {
            return JsonSerializer.Deserialize(json, type) ?? throw new FormatException("A saved value is empty");
        } catch (JsonException e) {
            throw new FormatException("A saved value is not readable", e);
        }
    }

    public static FormatException Unknown(string key) => new($"Nothing is saved as '{key}'");
}
