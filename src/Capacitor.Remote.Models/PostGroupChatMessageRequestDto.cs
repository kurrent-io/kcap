using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record PostGroupChatMessageRequestDto {
    [JsonPropertyName("message_id")]     public Guid? MessageId { get; init; }
    [JsonPropertyName("text")]           public string? Text { get; init; }
    [JsonPropertyName("attachment_ids")] public string[]? AttachmentIds { get; init; }

    /// Null asks the main agent; a participant id makes the post an ask to that guest.
    [JsonPropertyName("recipient_participant_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientParticipantId { get; init; }

    /// The message an ask is about; null means the latest.
    [JsonPropertyName("pointed_message_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PointedMessageId { get; init; }
}
