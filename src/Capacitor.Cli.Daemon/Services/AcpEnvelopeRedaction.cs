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
        if (!Plain(envelope.Text, budget, out var text)
         || !Plain(envelope.ToolResult, budget, out var toolResult)
         || !Plain(envelope.RepoRemoteUrl, budget, out var remote)
         || !Json(envelope.ToolInputJson, budget, out var toolInput))
            return null;

        return envelope with { Text = text, ToolResult = toolResult, RepoRemoteUrl = remote, ToolInputJson = toolInput };
    }

    /// <summary>For an envelope nothing can hold back: a field that runs out of time is withheld.</summary>
    internal static AcpEventEnvelope Redact(AcpEventEnvelope envelope) => TryRedact(envelope, RedactionBudget.Unlimited) ?? Withheld(envelope);

    /// <summary>The envelope with every free-text field replaced by the placeholder.</summary>
    internal static AcpEventEnvelope Withheld(AcpEventEnvelope envelope) =>
        envelope with {
            Text          = envelope.Text is null ? null : SecretRedactor.RedactedMarker,
            ToolResult    = envelope.ToolResult is null ? null : SecretRedactor.RedactedMarker,
            RepoRemoteUrl = envelope.RepoRemoteUrl is null ? null : SecretRedactor.RedactedMarker,
            ToolInputJson = envelope.ToolInputJson is null ? null : WithheldJson,
        };

    const string WithheldJson = "{\"redacted\":\"" + SecretRedactor.RedactedMarker + "\"}";

    // A plain string is redacted as the value of a JSON string, so the patterns see the decoded text.
    static bool Plain(string? value, RedactionBudget budget, out string? redacted) {
        redacted = null;
        if (value is null) return true;

        var outcome = SecretRedactor.RedactLineWithOutcome($"\"{JsonEncodedText.Encode(value)}\"", budget);
        if (outcome.Loss is { } loss) {
            if (loss.IsTransient()) return false;
            redacted = SecretRedactor.RedactedMarker;
            return true;
        }

        using var decoded = JsonDocument.Parse(outcome.Line);
        redacted = decoded.RootElement.GetString();
        return true;
    }

    // A JSON object carried as a string: its values are redacted, and a refused line becomes the redactor's placeholder.
    static bool Json(string? value, RedactionBudget budget, out string? redacted) {
        redacted = null;
        if (value is null) return true;

        var outcome = SecretRedactor.RedactLineWithOutcome(value, budget);
        if (outcome.Loss is { } loss && loss.IsTransient()) return false;

        redacted = outcome.Line;
        return true;
    }
}
