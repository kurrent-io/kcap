using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// What SendUserInputWithReceipt answers.
public sealed record SendUserInputReceiptDto {
    /// <c>accepted</c> for delivery; <c>held</c> for the owner's approval; or <c>dropped</c> for a flow participant, which
    /// takes input only from its flow.
    [JsonPropertyName("outcome")]     public string Outcome { get; init; } = "";
    /// The message's id: its entry in the agent's queue when accepted, or the held message's, which withdrawing it names.
    [JsonPropertyName("dispatch_id")] public Guid? DispatchId { get; init; }
}
