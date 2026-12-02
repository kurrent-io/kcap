using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatEntryDto {
    /// The log cursor of the group event, a decimal string.
    [JsonPropertyName("cursor")]            public required string Cursor { get; init; }
    [JsonPropertyName("kind")]              public required string Kind { get; init; }
    [JsonPropertyName("at")]                public required DateTimeOffset At { get; init; }
    [JsonPropertyName("author")]            public GroupChatEntryAuthorDto? Author { get; init; }
    [JsonPropertyName("message_id")]        public Guid? MessageId { get; init; }
    [JsonPropertyName("text")]              public string? Text { get; init; }
    [JsonPropertyName("participant_id")]    public string? ParticipantId { get; init; }
    [JsonPropertyName("turn_id")]           public Guid? TurnId { get; init; }
    [JsonPropertyName("source_session_id")] public string? SourceSessionId { get; init; }
    /// The guest an ask was sent to.
    [JsonPropertyName("recipient_participant_id")] public string? RecipientParticipantId { get; init; }
    /// The ask turn a guest's answer settles.
    [JsonPropertyName("answers_turn_id")]   public Guid? AnswersTurnId { get; init; }
    /// A <c>turn_failed</c> entry's <see cref="GroupChatTurnFailureCodes"/> literal; null on other entries and from older servers.
    [JsonPropertyName("code")]              public string? Code { get; init; }
}
