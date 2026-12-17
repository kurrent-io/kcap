using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed class AgentSlashCommandsJsonConverter : JsonConverter<AgentSlashCommands> {
    public override AgentSlashCommands Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(JsonSerializer.Deserialize(ref reader, RemoteModelsJsonContext.Default.AgentSlashCommandDtoArray) ?? []);

    public override void Write(Utf8JsonWriter writer, AgentSlashCommands value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.Items.ToArray(), RemoteModelsJsonContext.Default.AgentSlashCommandDtoArray);
}
