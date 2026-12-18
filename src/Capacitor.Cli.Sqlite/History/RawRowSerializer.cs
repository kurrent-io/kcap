using System.Text;
using Eventuous;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>Hands rows through unchanged, so no type map or reflection stands between an event and its stored bytes.</summary>
sealed class RawRowSerializer : IEventSerializer, IMetadataSerializer {
    const string Json = "application/json";

    /// <summary>The metadata entry that holds a row's whole envelope.</summary>
    const string EnvelopeKey = "envelope";

    /// <summary>Called as each row is written, inside the transaction that writes it.</summary>
    public Action<RawRow>? Writing { get; init; }

    public static Metadata Envelope(string json) => new() { [EnvelopeKey] = json };

    public static string? Envelope(Metadata metadata) => metadata.TryGetValue(EnvelopeKey, out var json) ? json as string : null;

    public SerializationResult SerializeEvent(object evt) {
        var row = (RawRow)evt;
        Writing?.Invoke(row);

        return new(row.Type, Json, Encoding.UTF8.GetBytes(row.Json));
    }

    public DeserializationResult DeserializeEvent(ReadOnlySpan<byte> data, string eventType, string contentType) =>
        new DeserializationResult.SuccessfullyDeserialized(new RawRow(eventType, Encoding.UTF8.GetString(data)));

    public byte[] Serialize(Metadata evt) => Encoding.UTF8.GetBytes(Envelope(evt) ?? "{}");

    public Metadata Deserialize(ReadOnlySpan<byte> bytes) => Envelope(Encoding.UTF8.GetString(bytes));
}
