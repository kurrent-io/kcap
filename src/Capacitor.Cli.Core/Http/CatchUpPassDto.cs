using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Http;

/// <summary>A pass the caller received. <see cref="SenderId"/> and <see cref="SenderName"/> are null from a server that
/// predates them.</summary>
public record CatchUpPassDto(
    [property: JsonPropertyName("pass_id")]        string            PassId,
    [property: JsonPropertyName("kind")]           string            Kind,
    [property: JsonPropertyName("item_kind")]      string?           ItemKind,
    [property: JsonPropertyName("item_id")]        string?           ItemId,
    [property: JsonPropertyName("sent_at")]        DateTimeOffset    SentAt,
    [property: JsonPropertyName("sender_id")]      string?           SenderId,
    [property: JsonPropertyName("sender_name")]    string?           SenderName,
    [property: JsonPropertyName("colleague_text")] ColleagueTextDto? ColleagueText);
