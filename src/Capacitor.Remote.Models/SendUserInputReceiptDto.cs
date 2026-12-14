using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// What SendUserInputWithReceipt answers.
public sealed record SendUserInputReceiptDto {
    /// <c>sent</c>; <c>held</c> for the owner's approval; or <c>dropped</c> for a flow participant, which takes input only
    /// from its flow.
    [JsonPropertyName("outcome")]     public string Outcome { get; init; } = "";
    /// The held message's id, which withdrawing it names.
    [JsonPropertyName("dispatch_id")] public Guid? DispatchId { get; init; }
}
