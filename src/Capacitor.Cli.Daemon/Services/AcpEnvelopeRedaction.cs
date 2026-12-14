using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Redacts the free text an <see cref="AcpEventEnvelope"/> carries before the forwarder sends it, so a
/// hosted agent's tool output reaches the server under the same rules as a transcript line: a JSON value
/// is redacted decoded, never the serialized envelope.
/// </summary>
/// <remarks>
/// No wall-clock budget applies. A field the redactor cannot finish, whether it is over the size limit or
/// a regex hit its match timeout, is replaced by a placeholder rather than held: a retry would meet the
/// same input, and the forwarder must keep sending the envelopes behind it.
/// </remarks>
internal static class AcpEnvelopeRedaction {
    internal static AcpEventEnvelope Redact(AcpEventEnvelope envelope) =>
        envelope with {
            Text          = Plain(envelope.Text),
            ToolResult    = Plain(envelope.ToolResult),
            RepoRemoteUrl = Plain(envelope.RepoRemoteUrl),
            ToolInputJson = Json(envelope.ToolInputJson),
        };

    // A plain string is redacted as the value of a JSON string, so the patterns see the decoded text.
    static string? Plain(string? value) {
        if (value is null) return null;

        var outcome = SecretRedactor.RedactLineWithOutcome($"\"{JsonEncodedText.Encode(value)}\"", RedactionBudget.Unlimited);
        if (outcome.Loss is not null) return SecretRedactor.RedactedMarker;

        using var decoded = JsonDocument.Parse(outcome.Line);
        return decoded.RootElement.GetString();
    }

    // A JSON object carried as a string: its values are redacted, and a refused line becomes a placeholder object.
    static string? Json(string? value) =>
        value is null ? null : SecretRedactor.RedactLineWithOutcome(value, RedactionBudget.Unlimited).Line;
}
