using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Recording;

/// <summary>Where a session was recorded: this machine's <see cref="Core.MachineId"/>, the daemon that hosted
/// it, the registered account its store belongs to, and the store itself. A null
/// <see cref="ConfigDir"/> means the store is unknown.</summary>
public sealed record RecordingIdentity(string? MachineId, string? DaemonName, string? AccountId, string? ConfigDir) {
    public const string JsonName = "recording";

    /// <summary>This machine's id when it is on disk, else null: only a persisted id is one a later process
    /// reproduces, and <see cref="Core.MachineId.Get"/> can return one its write lost.</summary>
    public static string? PersistedMachineId(ConfigRoot config) {
        try {
            var machine = new MachineId(config);
            var id      = machine.Get();

            return machine.ReadPersisted() == id ? id : null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>The SessionStart body's <c>recording</c> object; an unknown field is left out.</summary>
    public JsonObject ToJson() {
        var json = new JsonObject();
        if (MachineId is not null) json["machine_id"] = Str(MachineId);
        if (DaemonName is not null) json["daemon_name"] = Str(DaemonName);
        if (AccountId is not null) json["account_id"] = Str(AccountId);
        if (ConfigDir is not null) json["config_dir"] = Str(ConfigDir);

        return json;
    }

    // Under NativeAOT a string assigned straight into a JsonObject throws for want of type metadata;
    // a parsed string node avoids the lookup.
    static JsonNode Str(string value) => JsonNode.Parse($"\"{JsonEncodedText.Encode(value)}\"")!;
}
