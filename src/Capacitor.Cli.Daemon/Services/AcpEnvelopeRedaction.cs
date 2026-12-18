using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Redacts the free text an <see cref="AcpEventEnvelope"/> carries under the same rules as a transcript line:
/// a JSON value is redacted decoded, never the serialized envelope, and a field the redactor refuses is
/// replaced by a placeholder rather than kept raw.
/// </summary>
internal static class AcpEnvelopeRedaction {
    /// <summary>Null when a field ran out of time under <paramref name="budget"/>: a longer budget may finish it.</summary>
    internal static AcpEventEnvelope? TryRedact(AcpEventEnvelope envelope, RedactionBudget budget) {
        if (!Field(envelope.Text, budget, plain: true, out var text)
         || !Field(envelope.ToolResult, budget, plain: true, out var toolResult)
         || !Field(envelope.ToolInputJson, budget, plain: false, out var toolInput))
            return null;

        return envelope with { Text = text, ToolResult = toolResult, ToolInputJson = toolInput };
    }

    /// <summary>The envelope with every free-text field replaced by the placeholder.</summary>
    internal static AcpEventEnvelope Withheld(AcpEventEnvelope envelope) =>
        envelope with {
            Text          = Marked(envelope.Text, SecretRedactor.RedactedMarker),
            ToolResult    = Marked(envelope.ToolResult, SecretRedactor.RedactedMarker),
            ToolInputJson = Marked(envelope.ToolInputJson, WithheldJson),
        };

    const string WithheldJson = "{\"redacted\":\"" + SecretRedactor.RedactedMarker + "\"}";

    static string? Marked(string? value, string marker) => value is null ? null : marker;

    // A plain string is redacted as the value of a JSON string, so the patterns see the decoded text; a JSON
    // object carried as a string has its values redacted, and a refused one becomes the redactor's placeholder.
    static bool Field(string? value, RedactionBudget budget, bool plain, out string? redacted) {
        redacted = value;
        if (value is null) return true;

        var line    = plain ? $"\"{JsonEncodedText.Encode(value)}\"" : value;
        var outcome = SecretRedactor.RedactLineWithOutcome(line, budget);

        if (outcome.Loss is { } loss) {
            if (loss.IsTransient()) return false;
            redacted = plain ? SecretRedactor.RedactedMarker : outcome.Line;
            return true;
        }

        // The redactor hands back its input when nothing matched.
        if (ReferenceEquals(outcome.Line, line)) return true;

        if (plain) {
            using var decoded = JsonDocument.Parse(outcome.Line);
            redacted = decoded.RootElement.GetString();
        } else {
            redacted = outcome.Line;
        }

        return true;
    }
}
