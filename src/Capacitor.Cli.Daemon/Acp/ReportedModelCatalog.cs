using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Skills;

namespace Capacitor.Cli.Daemon.Acp;

/// <summary>The model list each ACP vendor published at its last session start, one file per vendor,
/// so the daemon can advertise it before that vendor's next launch. The ids are exactly what the
/// vendor's model selector accepts.</summary>
internal sealed class ReportedModelCatalog(string directory) {
    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static string DirectoryFor(string stateDir) => Path.Combine(stateDir, "reported-models");

    public string PathFor(string vendor) => Path.Combine(directory, $"{vendor}.json");

    /// <summary>Null when nothing usable is stored, never an empty list: an empty one would hide the
    /// launcher's other sources.</summary>
    public IReadOnlyList<VendorModelOption>? Read(string vendor) {
        string json;
        try {
            json = File.ReadAllText(PathFor(vendor));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }

        try {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.Arr("models") is not { } models) return null;

            var options = new List<VendorModelOption>();
            foreach (var model in models.EnumerateArray()) {
                if (model.Str("value") is not { Length: > 0 } value) continue;
                options.Add(new(value, model.Str("label") is { Length: > 0 } label ? label : value));
            }
            return options.Count == 0 ? null : options;
        } catch (JsonException) {
            return null;
        }
    }

    /// <summary>Stores <paramref name="models"/> for <paramref name="vendor"/> and answers whether the
    /// file changed. An empty report keeps the stored list, and an unchanged one leaves the file alone:
    /// the daemon's watcher reads every write as a catalog change.</summary>
    public bool Record(string vendor, IReadOnlyList<AvailableModelDto> models) {
        var seen    = new HashSet<string>(StringComparer.Ordinal);
        var options = models
            .Where(m => !string.IsNullOrWhiteSpace(m.ModelId) && seen.Add(m.ModelId))
            .Select(m => new VendorModelOption(m.ModelId, string.IsNullOrWhiteSpace(m.Name) ? m.ModelId : m.Name))
            .ToArray();
        if (options.Length == 0) return false;
        if (Read(vendor) is { } stored && stored.SequenceEqual(options)) return false;

        Directory.CreateDirectory(directory);
        AtomicFile.Replace(PathFor(vendor), Serialize(options), OperatingSystem.IsWindows() ? null : OwnerOnly);
        return true;
    }

    static byte[] Serialize(IEnumerable<VendorModelOption> options) {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true })) {
            writer.WriteStartObject();
            writer.WriteStartArray("models");
            foreach (var option in options) {
                writer.WriteStartObject();
                writer.WriteString("value", option.Value);
                writer.WriteString("label", option.Label);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }
}
