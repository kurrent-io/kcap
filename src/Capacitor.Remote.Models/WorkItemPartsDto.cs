using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// The body of <c>GET /api/work-items/{id}/parts</c>. Statuses are the same for every viewer. The sessions are every one
/// on it or its parts the viewer can see, newest first; loose ends are the viewer's own.
public sealed record WorkItemPartsDto {
    [JsonPropertyName("work_item")]  public required WorkItemRefDto WorkItem { get; init; }
    [JsonPropertyName("goal")]       public string? Goal { get; init; }
    [JsonPropertyName("status")]     public string Status { get; init; } = "";
    [JsonPropertyName("links")]      public List<WorkItemLinkDto> Links { get; init; } = [];
    [JsonPropertyName("parts")]      public List<WorkItemPartDetailDto> Parts { get; init; } = [];
    [JsonPropertyName("sessions")]   public List<WorkItemSessionDto> Sessions { get; init; } = [];
    [JsonPropertyName("loose_ends")] public List<WorkItemLooseEndDto> LooseEnds { get; init; } = [];
    [JsonPropertyName("pages")]      public List<WorkItemPageDto> Pages { get; init; } = [];
}
