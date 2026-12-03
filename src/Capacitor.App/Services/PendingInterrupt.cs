using System.Text.Json;
using Capacitor.Remote.Models;

namespace Capacitor.App.Services;

/// TranscriptQuestion is a Claude AskUserQuestion the transcript pipeline recorded under its own
/// id: it counts for attention, but the permission-response route knows nothing of that id.
public enum PendingInterruptKind { ClaudePermission, AcpPermission, AcpQuestion, TranscriptQuestion }

/// <param name="Answerable">A permission a hook or an ACP agent waits on kcap to answer. A Claude permission is marked
/// so by the server; an older server marks none, and one a terminal session only recorded is not.</param>
public sealed record PendingInterrupt(
        string RequestId, PendingInterruptKind Kind, string ToolName, JsonElement? ToolInput, string Prompt,
        IReadOnlyList<AcpInteractionOption> Options, bool IsMultiSelect, int? MinSelections, int? MaxSelections,
        DateTimeOffset RequestedAt, bool Answerable = false) {
    public bool IsAnswerableOverHttp => Kind != PendingInterruptKind.TranscriptQuestion;
}
