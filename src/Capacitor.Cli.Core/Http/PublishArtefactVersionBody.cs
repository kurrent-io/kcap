using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Http;

public record PublishArtefactVersionBody(
    [property: JsonPropertyName("html")]        string        Html,
    [property: JsonPropertyName("sources")]     List<string>? Sources,
    [property: JsonPropertyName("kind")]        string?       Kind        = null,
    [property: JsonPropertyName("description")] string?       Description = null);
