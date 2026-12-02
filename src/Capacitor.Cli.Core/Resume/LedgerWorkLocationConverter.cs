using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Core.Resume;

/// <summary>
/// Writes a location every released reader knows by name, and a later one by number: hooks and watchers can run a kcap
/// older than the daemon, and a reader that cannot bind a name drops the whole entry, while it binds any number. Reads
/// either form.
/// </summary>
public sealed class LedgerWorkLocationConverter : JsonConverter<WorkLocation> {
    /// <summary>The last location the oldest supported reader knows by name.</summary>
    const WorkLocation LastNamedLocation = WorkLocation.InPlace;

    public override WorkLocation Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetByte(out var number)) return (WorkLocation) number;

        var name = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;

        return name is not null && !char.IsAsciiDigit(name.FirstOrDefault()) && Enum.TryParse<WorkLocation>(name, ignoreCase: true, out var named)
            ? named
            : throw new JsonException($"Unknown work location: {name ?? reader.TokenType.ToString()}");
    }

    public override void Write(Utf8JsonWriter writer, WorkLocation value, JsonSerializerOptions options) {
        if (value <= LastNamedLocation) writer.WriteStringValue(value.ToString());
        else writer.WriteNumberValue((byte) value);
    }
}
