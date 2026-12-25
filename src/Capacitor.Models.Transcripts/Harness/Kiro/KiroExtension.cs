using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// The `kiro` extension slug, shaped as the server's records serialize: every field present, null when
/// Kiro gave none. The server's read side unpacks these blocks into those records.
public static class KiroExtension {
    public const string Slug = "kiro";

    /// On a tool result. `tool_name` stays null: the server's record declares it and nothing fills it.
    public static Struct ToolResult(string status) {
        return new Struct {
            Fields = {
                ["success"]   = status switch {
                    "success" => Value.ForBool(true),
                    "error"   => Value.ForBool(false),
                    _         => Value.ForNull(),
                },
                ["tool_name"] = Value.ForNull(),
                ["status"]    = Value.ForString(status),
            },
        };
    }

    /// On a turn's first event: the credits it billed and its end-of-turn context fill, in percent.
    public static Struct Usage(double? credits, double? contextUsagePercentage) {
        return new Struct {
            Fields = {
                ["credits"]                  = credits is { } c ? Value.ForNumber(c) : Value.ForNull(),
                ["context_usage_percentage"] = contextUsagePercentage is { } p ? Value.ForNumber(p) : Value.ForNull(),
            },
        };
    }
}
