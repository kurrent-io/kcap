using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Redacts the free text an <see cref="AcpEventEnvelope"/> carries before the forwarder sends it, so a
/// hosted agent's tool output reaches the server under the same rules as a transcript line: a JSON value
/// is redacted decoded, never the serialized envelope, and a field the redactor refuses is replaced.
/// </summary>
internal static class AcpEnvelopeRedaction {
    /// <summary>
    /// The envelope with its free-text fields redacted, or <see langword="null"/> when a field ran out of
    /// time under <paramref name="budget"/>. The caller holds the envelope and retries; it is never sent raw.
    /// </summary>
    internal static AcpEventEnvelope? Redact(AcpEventEnvelope envelope, RedactionBudget budget) {
        if (!TryPlain(envelope.Text, budget, out var text)
         || !TryPlain(envelope.ToolResult, budget, out var result)
         || !TryPlain(envelope.RepoRemoteUrl, budget, out var remote)
         || !TryJson(envelope.ToolInputJson, budget, out var input))
            return null;

        return envelope with { Text = text, ToolResult = result, RepoRemoteUrl = remote, ToolInputJson = input };
    }

    // A plain string is redacted as the value of a JSON string, so the patterns see the decoded text.
    static bool TryPlain(string? value, RedactionBudget budget, out string? clean) {
        clean = value;
        if (value is null) return true;

        var outcome = SecretRedactor.RedactLineWithOutcome($"\"{JsonEncodedText.Encode(value)}\"", budget);
        if (outcome.Loss is { } reason) {
            if (reason.IsTransient()) return false;
            clean = SecretRedactor.RedactedMarker;
            return true;
        }

        using var decoded = JsonDocument.Parse(outcome.Line);
        clean = decoded.RootElement.GetString();
        return true;
    }

    // A JSON object carried as a string: its values are redacted, and the result stays a JSON object.
    static bool TryJson(string? value, RedactionBudget budget, out string? clean) {
        clean = value;
        if (value is null) return true;

        var outcome = SecretRedactor.RedactLineWithOutcome(value, budget);
        if (outcome.Loss is { } reason && reason.IsTransient()) return false;

        clean = outcome.Line;
        return true;
    }
}
